using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class CloudCalendarSyncService
    {
        private readonly CalendarConfigService _configService;
        private readonly CalendarEventService _eventService;
        private readonly CalendarSyncStore _syncStore;
        private readonly Dictionary<string, ICalendarCloudProvider> _providers;
        private readonly SemaphoreSlim _syncGate = new SemaphoreSlim(1, 1);

        public CloudCalendarSyncService(
            CalendarConfigService configService,
            CalendarEventService eventService,
            CalendarSyncStore syncStore)
        {
            _configService = configService;
            _eventService = eventService;
            _syncStore = syncStore;

            _providers = new Dictionary<string, ICalendarCloudProvider>(StringComparer.OrdinalIgnoreCase)
            {
                ["Google"] = new GoogleCalendarProvider(syncStore),
                ["MicrosoftGraph"] = new OutlookCalendarProvider(syncStore),
                ["CalDAV"] = new CalDavCalendarProvider()
            };
        }

        public CalendarSyncStore SyncStore => _syncStore;

        public ICalendarCloudProvider? GetProvider(string? providerName)
        {
            if (string.IsNullOrWhiteSpace(providerName)) return null;
            return _providers.TryGetValue(providerName, out var p) ? p : null;
        }

        private AccountSyncState? ResolveEffectiveSyncState(EmailAccount account)
        {
            var state = _syncStore.GetAccountState(account.Id);
            if (state != null && state.IsLinked)
            {
                return state;
            }

            if (CalendarSyncStore.IsOutlookAccount(account) &&
                !string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
            {
                return new AccountSyncState
                {
                    AccountId = account.Id,
                    Provider = "MicrosoftGraph",
                    LinkedEmail = account.Email,
                    Calendars = state?.Calendars ?? new List<RemoteCalendarEntry>(),
                    PendingDeletes = state?.PendingDeletes ?? new List<PendingRemoteDelete>(),
                    LastSyncUtc = state?.LastSyncUtc,
                    LastSyncStatus = state?.LastSyncStatus,
                    LastSyncError = state?.LastSyncError
                };
            }

            return null;
        }

        public async Task<SyncRunSummary> SyncAllAccountsAsync(CancellationToken ct = default)
        {
            var summary = new SyncRunSummary();
            if (!await _syncGate.WaitAsync(0, ct))
            {
                summary.AlreadyRunning = true;
                return summary;
            }

            try
            {
                _syncStore.Reload();
                _eventService.LoadEvents();
                var accounts = _configService.GetAccounts().Where(a => a.IsEnabled).ToList();

                int linkedCount = 0;
                foreach (var acc in accounts)
                {
                    if (ResolveEffectiveSyncState(acc) != null)
                    {
                        linkedCount++;
                    }
                }

                if (linkedCount == 0)
                {
                    CalendarLogBus.Log("[*] Sync requested: no cloud calendar accounts are linked yet.");
                    return summary;
                }

                CalendarLogBus.Log($"[*] Starting cloud calendar sync for {linkedCount} linked account(s)...");

                foreach (var acc in accounts)
                {
                    ct.ThrowIfCancellationRequested();
                    var report = await SyncSingleAccountInternalAsync(acc, ct);
                    summary.Reports.Add(report);
                    if (!report.Skipped)
                    {
                        summary.TotalPulled += report.PulledCount;
                        summary.TotalPushed += report.CreatedRemoteCount + report.UpdatedRemoteCount;
                        summary.TotalDeleted += report.DeletedRemoteCount + report.DeletedLocalCount;
                        if (report.PulledCount > 0 || report.CreatedRemoteCount > 0 || report.UpdatedRemoteCount > 0 || report.DeletedLocalCount > 0)
                        {
                            summary.DataChanged = true;
                        }
                    }
                }

                CalendarLogBus.Log(
                    $"[✓] Cloud sync complete: {summary.SyncedAccounts} succeeded, {summary.FailedAccounts} failed • pulled {summary.TotalPulled}, pushed {summary.TotalPushed}, deleted {summary.TotalDeleted}");
            }
            catch (OperationCanceledException)
            {
                CalendarLogBus.Log("[!] Cloud calendar sync cancelled.");
            }
            catch (Exception ex)
            {
                CalendarLogBus.Log($"[!] Cloud calendar sync error: {ex.Message}");
            }
            finally
            {
                _syncGate.Release();
            }

            return summary;
        }

        public async Task<AccountSyncReport> SyncAccountAsync(EmailAccount account, CancellationToken ct = default)
        {
            await _syncGate.WaitAsync(ct);
            try
            {
                _syncStore.Reload();
                _eventService.LoadEvents();
                return await SyncSingleAccountInternalAsync(account, ct);
            }
            finally
            {
                _syncGate.Release();
            }
        }

        private async Task<AccountSyncReport> SyncSingleAccountInternalAsync(EmailAccount account, CancellationToken ct)
        {
            var report = new AccountSyncReport
            {
                AccountId = account.Id,
                AccountName = account.Name,
                Email = account.Email
            };

            var state = ResolveEffectiveSyncState(account);
            if (state == null)
            {
                report.Skipped = true;
                report.Success = true;
                report.Provider = CalendarSyncStore.GetExpectedProvider(account);
                report.Message = "Not linked for calendar sync.";
                return report;
            }

            report.Provider = state.Provider;
            var provider = GetProvider(state.Provider);
            if (provider == null)
            {
                report.Success = false;
                report.ErrorMessage = $"Unsupported calendar provider: {state.Provider}";
                return report;
            }

            try
            {
                CalendarLogBus.Log($"[*] Syncing {state.Provider} calendar for {account.Email}...");

                // 1. Flush queued remote delete tombstones (explicit user-initiated deletes)
                if (state.PendingDeletes != null && state.PendingDeletes.Count > 0)
                {
                    var remaining = new List<PendingRemoteDelete>();
                    foreach (var del in state.PendingDeletes)
                    {
                        var (ok, err) = await provider.PushDeleteAsync(account, state, del.RemoteCalendarId, del.RemoteEventId, del.RemoteHref, ct);
                        if (ok)
                        {
                            report.DeletedRemoteCount++;
                        }
                        else
                        {
                            remaining.Add(del);
                            CalendarLogBus.Log($"[!] Pending delete failed for {account.Email} ({del.RemoteEventId}): {err}");
                        }
                    }
                    state.PendingDeletes = remaining;
                }

                // 2. Refresh calendar list
                var calendars = await provider.ListCalendarsAsync(account, state, ct);
                state.Calendars = calendars;

                // 3. Push local pending creates & updates (non-read-only)
                var accountEvents = _eventService.GetEventsForAccount(account.Id)
                    .Where(e => !e.IsVirtualOccurrence && !e.IsReadOnly)
                    .ToList();

                foreach (var localEv in accountEvents)
                {
                    bool needsCreate = string.IsNullOrWhiteSpace(localEv.RemoteEventId) ||
                                       string.Equals(localEv.SyncStatus, "PendingCreate", StringComparison.OrdinalIgnoreCase);
                    bool needsUpdate = !needsCreate &&
                                       string.Equals(localEv.SyncStatus, "PendingUpdate", StringComparison.OrdinalIgnoreCase);

                    if (!needsCreate && !needsUpdate) continue;

                    if (needsCreate)
                    {
                        var push = await provider.PushCreateAsync(account, state, localEv, ct);
                        if (push.Success && !string.IsNullOrWhiteSpace(push.RemoteEventId))
                        {
                            report.CreatedRemoteCount++;
                            _eventService.ApplySyncMutations(list =>
                            {
                                var target = list.FirstOrDefault(e => e.Id == localEv.Id);
                                if (target == null) return false;
                                target.Provider = state.Provider;
                                target.RemoteEventId = push.RemoteEventId;
                                target.RemoteCalendarId = push.RemoteCalendarId;
                                target.RemoteHref = push.RemoteHref;
                                target.RemoteETag = push.RemoteETag;
                                target.LastSyncedUtc = DateTime.UtcNow;
                                target.SyncStatus = "Synced";
                                target.SyncError = null;
                                return true;
                            });
                        }
                        else
                        {
                            MarkLocalEventSyncError(localEv.Id, push.ErrorMessage);
                            CalendarLogBus.Log($"[!] Failed to push new event '{localEv.Title}' to {state.Provider}: {push.ErrorMessage}");
                        }
                    }
                    else
                    {
                        var push = await provider.PushUpdateAsync(account, state, localEv, ct);
                        if (push.Success)
                        {
                            report.UpdatedRemoteCount++;
                            _eventService.ApplySyncMutations(list =>
                            {
                                var target = list.FirstOrDefault(e => e.Id == localEv.Id);
                                if (target == null) return false;
                                target.Provider = state.Provider;
                                target.RemoteEventId = push.RemoteEventId ?? target.RemoteEventId;
                                target.RemoteCalendarId = push.RemoteCalendarId ?? target.RemoteCalendarId;
                                target.RemoteHref = push.RemoteHref ?? target.RemoteHref;
                                target.RemoteETag = push.RemoteETag ?? target.RemoteETag;
                                target.LastSyncedUtc = DateTime.UtcNow;
                                target.SyncStatus = "Synced";
                                target.SyncError = null;
                                return true;
                            });
                        }
                        else if (push.NotFoundRemotely)
                        {
                            // Remote copy was deleted externally; re-create it to preserve user's edit
                            var recreate = await provider.PushCreateAsync(account, state, localEv, ct);
                            if (recreate.Success)
                            {
                                report.CreatedRemoteCount++;
                                _eventService.ApplySyncMutations(list =>
                                {
                                    var target = list.FirstOrDefault(e => e.Id == localEv.Id);
                                    if (target == null) return false;
                                    target.Provider = state.Provider;
                                    target.RemoteEventId = recreate.RemoteEventId;
                                    target.RemoteCalendarId = recreate.RemoteCalendarId;
                                    target.RemoteHref = recreate.RemoteHref;
                                    target.RemoteETag = recreate.RemoteETag;
                                    target.LastSyncedUtc = DateTime.UtcNow;
                                    target.SyncStatus = "Synced";
                                    target.SyncError = null;
                                    return true;
                                });
                            }
                            else
                            {
                                MarkLocalEventSyncError(localEv.Id, recreate.ErrorMessage);
                            }
                        }
                        else
                        {
                            MarkLocalEventSyncError(localEv.Id, push.ErrorMessage);
                            CalendarLogBus.Log($"[!] Failed to update event '{localEv.Title}' on {state.Provider}: {push.ErrorMessage}");
                        }
                    }
                }

                // 4. Pull events from each enabled calendar
                foreach (var cal in state.Calendars.Where(c => c.SyncEnabled))
                {
                    var pull = await provider.PullEventsAsync(account, state, cal, ct);
                    if (!pull.Success)
                    {
                        CalendarLogBus.Log($"[!] {state.Provider} ({account.Email}) calendar '{cal.Name}' pull error: {pull.ErrorMessage}");
                        report.ErrorMessage = pull.ErrorMessage;
                        continue;
                    }

                    int localDeleted = 0;
                    _eventService.ApplySyncMutations(list =>
                    {
                        var stats = MergePulledEvents(list, account.Id, cal.Id, state.Provider, pull);
                        localDeleted += stats.DeletedLocal;
                        return stats.Changed;
                    });

                    report.PulledCount += pull.Events.Count;
                    report.DeletedLocalCount += localDeleted;
                    cal.SyncToken = pull.NextSyncToken;
                    cal.CTag = pull.NextCTag ?? cal.CTag;
                }

                state.LastSyncUtc = DateTime.UtcNow;
                if (string.IsNullOrEmpty(report.ErrorMessage))
                {
                    state.LastSyncStatus = $"Synced ({report.PulledCount} pulled, {report.CreatedRemoteCount + report.UpdatedRemoteCount} pushed)";
                    state.LastSyncError = null;
                    report.Success = true;
                    report.Message = state.LastSyncStatus;
                    CalendarLogBus.Log(
                        $"[✓] {state.Provider} ({account.Email}): pulled {report.PulledCount}, created {report.CreatedRemoteCount}, updated {report.UpdatedRemoteCount}, deleted {report.DeletedRemoteCount + report.DeletedLocalCount}");
                }
                else
                {
                    state.LastSyncStatus = "Partial / Error";
                    state.LastSyncError = report.ErrorMessage;
                    report.Success = false;
                }

                _syncStore.SaveAccountState(state);
            }
            catch (Exception ex)
            {
                report.Success = false;
                report.ErrorMessage = ex.Message;
                state.LastSyncUtc = DateTime.UtcNow;
                state.LastSyncStatus = "Failed";
                state.LastSyncError = ex.Message;
                _syncStore.SaveAccountState(state);
                CalendarLogBus.Log($"[!] {state.Provider} ({account.Email}) sync failed: {ex.Message}");
            }

            return report;
        }

        public async Task<CloudTestResult> TestAccountCalendarAsync(EmailAccount account, CancellationToken ct = default)
        {
            var state = ResolveEffectiveSyncState(account);
            if (state == null)
            {
                if (CalendarSyncStore.IsOutlookAccount(account))
                {
                    return new CloudTestResult
                    {
                        Success = false,
                        Message = "Outlook OAuth sign-in required. Edit the account to sign in with Microsoft."
                    };
                }
                return new CloudTestResult
                {
                    Success = false,
                    Message = CalendarSyncStore.IsGmailAccount(account)
                        ? "Google Calendar is not linked yet. Click 'Link Calendar' to sign in via browser."
                        : "CalDAV is not configured yet. Click 'CalDAV' to configure and test the server URL."
                };
            }

            var provider = GetProvider(state.Provider);
            if (provider == null)
            {
                return new CloudTestResult { Success = false, Message = $"Unknown provider: {state.Provider}" };
            }

            var result = await provider.TestConnectionAsync(account, state, ct);
            _syncStore.SaveAccountState(state);
            return result;
        }

        public async Task<(bool Success, string Message)> PushEventCreatedAsync(CalendarEvent ev, CancellationToken ct = default)
        {
            if (ev == null || string.IsNullOrWhiteSpace(ev.AccountId))
                return (true, "Local event saved.");

            var account = _configService.GetAccounts().FirstOrDefault(a => a.Id == ev.AccountId);
            var state = account != null ? ResolveEffectiveSyncState(account) : null;
            if (account == null || state == null)
            {
                CalendarLogBus.Log($"[*] Event '{ev.Title}' saved locally (account calendar not linked yet).");
                return (false, "Saved locally (account calendar not linked).");
            }

            var provider = GetProvider(state.Provider);
            if (provider == null) return (false, "Unsupported provider.");

            var push = await provider.PushCreateAsync(account, state, ev, ct);
            if (push.Success && !string.IsNullOrWhiteSpace(push.RemoteEventId))
            {
                _eventService.ApplySyncMutations(list =>
                {
                    var target = list.FirstOrDefault(e => e.Id == ev.Id);
                    if (target == null) return false;
                    target.Provider = state.Provider;
                    target.RemoteEventId = push.RemoteEventId;
                    target.RemoteCalendarId = push.RemoteCalendarId;
                    target.RemoteHref = push.RemoteHref;
                    target.RemoteETag = push.RemoteETag;
                    target.LastSyncedUtc = DateTime.UtcNow;
                    target.SyncStatus = "Synced";
                    target.SyncError = null;
                    return true;
                });
                ev.Provider = state.Provider;
                ev.RemoteEventId = push.RemoteEventId;
                ev.RemoteCalendarId = push.RemoteCalendarId;
                ev.RemoteHref = push.RemoteHref;
                ev.RemoteETag = push.RemoteETag;
                ev.LastSyncedUtc = DateTime.UtcNow;
                ev.SyncStatus = "Synced";
                ev.SyncError = null;

                CalendarLogBus.Log($"[✓] Created '{ev.Title}' on {state.Provider} ({account.Email})");
                return (true, $"Synced to {state.Provider} ({account.Email}).");
            }

            MarkLocalEventSyncError(ev.Id, push.ErrorMessage);
            CalendarLogBus.Log($"[!] Failed to push '{ev.Title}' to {state.Provider}: {push.ErrorMessage}");
            return (false, $"Saved locally; sync failed: {push.ErrorMessage}");
        }

        public async Task<(bool Success, string Message)> PushEventUpdatedAsync(
            CalendarEvent ev,
            string? previousAccountId,
            string? previousRemoteCalendarId,
            string? previousRemoteEventId,
            string? previousRemoteHref,
            string? previousProvider,
            CancellationToken ct = default)
        {
            if (ev == null) return (false, "No event.");

            bool accountChanged = !string.Equals(previousAccountId, ev.AccountId, StringComparison.OrdinalIgnoreCase);

            // If user moved event off a cloud account to another account or Local Calendar, delete old remote copy explicitly
            if (accountChanged && !string.IsNullOrWhiteSpace(previousAccountId) && !string.IsNullOrWhiteSpace(previousRemoteEventId))
            {
                await DeleteRemoteOrQueueAsync(previousAccountId!, previousProvider, previousRemoteCalendarId ?? "", previousRemoteEventId!, previousRemoteHref, ev.Title, ct);

                // Clear old remote pointers on current event before creating on new destination
                ev.RemoteEventId = null;
                ev.RemoteCalendarId = null;
                ev.RemoteHref = null;
                ev.RemoteETag = null;
                ev.Provider = null;
                ev.SyncStatus = string.IsNullOrWhiteSpace(ev.AccountId) ? "Local" : "PendingCreate";
                _eventService.ApplySyncMutations(list =>
                {
                    var target = list.FirstOrDefault(e => e.Id == ev.Id);
                    if (target == null) return false;
                    target.RemoteEventId = null;
                    target.RemoteCalendarId = null;
                    target.RemoteHref = null;
                    target.RemoteETag = null;
                    target.Provider = null;
                    target.SyncStatus = ev.SyncStatus;
                    return true;
                });
            }

            if (string.IsNullOrWhiteSpace(ev.AccountId))
            {
                return (true, "Saved as local event.");
            }

            if (string.IsNullOrWhiteSpace(ev.RemoteEventId))
            {
                return await PushEventCreatedAsync(ev, ct);
            }

            var account = _configService.GetAccounts().FirstOrDefault(a => a.Id == ev.AccountId);
            var state = account != null ? ResolveEffectiveSyncState(account) : null;
            if (account == null || state == null)
            {
                return (false, "Saved locally (account calendar not linked).");
            }

            var provider = GetProvider(state.Provider);
            if (provider == null) return (false, "Unsupported provider.");

            var push = await provider.PushUpdateAsync(account, state, ev, ct);
            if (push.Success)
            {
                _eventService.ApplySyncMutations(list =>
                {
                    var target = list.FirstOrDefault(e => e.Id == ev.Id);
                    if (target == null) return false;
                    target.Provider = state.Provider;
                    target.RemoteEventId = push.RemoteEventId ?? target.RemoteEventId;
                    target.RemoteCalendarId = push.RemoteCalendarId ?? target.RemoteCalendarId;
                    target.RemoteHref = push.RemoteHref ?? target.RemoteHref;
                    target.RemoteETag = push.RemoteETag ?? target.RemoteETag;
                    target.LastSyncedUtc = DateTime.UtcNow;
                    target.SyncStatus = "Synced";
                    target.SyncError = null;
                    return true;
                });
                ev.LastSyncedUtc = DateTime.UtcNow;
                ev.SyncStatus = "Synced";
                ev.SyncError = null;
                CalendarLogBus.Log($"[✓] Updated '{ev.Title}' on {state.Provider} ({account.Email})");
                return (true, $"Updated on {state.Provider} ({account.Email}).");
            }

            if (push.NotFoundRemotely)
            {
                ev.RemoteEventId = null;
                return await PushEventCreatedAsync(ev, ct);
            }

            MarkLocalEventSyncError(ev.Id, push.ErrorMessage);
            CalendarLogBus.Log($"[!] Failed to update '{ev.Title}' on {state.Provider}: {push.ErrorMessage}");
            return (false, $"Saved locally; update sync failed: {push.ErrorMessage}");
        }

        public async Task<(bool Success, string Message)> PushEventDeletedAsync(CalendarEvent ev, CancellationToken ct = default)
        {
            if (ev == null || string.IsNullOrWhiteSpace(ev.AccountId) || string.IsNullOrWhiteSpace(ev.RemoteEventId))
                return (true, "Deleted locally.");

            return await DeleteRemoteOrQueueAsync(
                ev.AccountId!,
                ev.Provider,
                ev.RemoteCalendarId ?? "",
                ev.RemoteEventId!,
                ev.RemoteHref,
                ev.Title,
                ct);
        }

        private async Task<(bool Success, string Message)> DeleteRemoteOrQueueAsync(
            string accountId,
            string? providerHint,
            string remoteCalendarId,
            string remoteEventId,
            string? remoteHref,
            string eventTitle,
            CancellationToken ct)
        {
            var account = _configService.GetAccounts().FirstOrDefault(a => a.Id == accountId);
            var state = account != null ? ResolveEffectiveSyncState(account) : _syncStore.GetAccountState(accountId);
            if (state == null || (!state.IsLinked && account == null))
            {
                return (true, "Deleted locally (account not linked).");
            }

            string provName = !string.IsNullOrWhiteSpace(providerHint) ? providerHint! : state.Provider;
            var provider = GetProvider(provName);
            if (account != null && provider != null)
            {
                var (ok, err) = await provider.PushDeleteAsync(account, state, remoteCalendarId, remoteEventId, remoteHref, ct);
                if (ok)
                {
                    CalendarLogBus.Log($"[✓] Deleted '{eventTitle}' on {provName} ({account.Email})");
                    return (true, $"Deleted from {provName}.");
                }

                QueuePendingDelete(accountId, provName, remoteCalendarId, remoteEventId, remoteHref);
                CalendarLogBus.Log($"[!] Remote delete queued for retry ('{eventTitle}'): {err}");
                return (false, $"Deleted locally; remote delete queued ({err}).");
            }

            QueuePendingDelete(accountId, provName, remoteCalendarId, remoteEventId, remoteHref);
            return (false, "Deleted locally; remote delete queued.");
        }

        private void QueuePendingDelete(string accountId, string provider, string remoteCalendarId, string remoteEventId, string? remoteHref)
        {
            _syncStore.UpdateAccountState(accountId, existing =>
            {
                existing.PendingDeletes ??= new List<PendingRemoteDelete>();
                bool alreadyQueued = existing.PendingDeletes.Any(d =>
                    string.Equals(d.RemoteEventId, remoteEventId, StringComparison.Ordinal) &&
                    string.Equals(d.RemoteCalendarId, remoteCalendarId, StringComparison.Ordinal));
                if (!alreadyQueued)
                {
                    existing.PendingDeletes.Add(new PendingRemoteDelete
                    {
                        Provider = provider,
                        RemoteCalendarId = remoteCalendarId,
                        RemoteEventId = remoteEventId,
                        RemoteHref = remoteHref,
                        QueuedAtUtc = DateTime.UtcNow
                    });
                }
                return existing;
            });
        }

        private void MarkLocalEventSyncError(string localEventId, string? error)
        {
            _eventService.ApplySyncMutations(list =>
            {
                var target = list.FirstOrDefault(e => e.Id == localEventId);
                if (target == null) return false;
                target.SyncError = error;
                // Keep PendingCreate/PendingUpdate status so next sync retries automatically
                if (string.Equals(target.SyncStatus, "Synced", StringComparison.OrdinalIgnoreCase))
                {
                    target.SyncStatus = "Error";
                }
                return true;
            });
        }

        /// <summary>
        /// Pure deterministic merge engine for pulled remote events into the local event list.
        /// Preserves local-only events, preserves local Id on updates, skips overwriting PendingUpdate events,
        /// handles explicit cancellations, and prunes stale synced events on full resync.
        /// </summary>
        public static (bool Changed, int Added, int Updated, int DeletedLocal) MergePulledEvents(
            List<CalendarEvent> localEvents,
            string accountId,
            string remoteCalendarId,
            string provider,
            CloudPullResult pull)
        {
            bool changed = false;
            int added = 0;
            int updated = 0;
            int deleted = 0;

            var deletedSet = new HashSet<string>(pull.DeletedRemoteIds ?? new List<string>(), StringComparer.Ordinal);
            var seenRemoteIds = new HashSet<string>(StringComparer.Ordinal);

            // 1. Remove explicitly cancelled events (unless user has unsynced local edit)
            if (deletedSet.Count > 0)
            {
                int removed = localEvents.RemoveAll(e =>
                    string.Equals(e.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(e.RemoteEventId) &&
                    deletedSet.Contains(e.RemoteEventId!) &&
                    !string.Equals(e.SyncStatus, "PendingUpdate", StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    deleted += removed;
                    changed = true;
                }
            }

            // 2. Upsert pulled events
            foreach (var rec in pull.Events ?? new List<CloudEventRecord>())
            {
                if (string.IsNullOrWhiteSpace(rec.RemoteEventId)) continue;
                seenRemoteIds.Add(rec.RemoteEventId);

                var existing = localEvents.FirstOrDefault(e =>
                    string.Equals(e.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.RemoteEventId, rec.RemoteEventId, StringComparison.Ordinal) &&
                    (string.IsNullOrEmpty(e.RemoteCalendarId) || string.Equals(e.RemoteCalendarId, remoteCalendarId, StringComparison.Ordinal)));

                if (existing != null)
                {
                    // Do not clobber unsynced local edits
                    if (string.Equals(existing.SyncStatus, "PendingUpdate", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool eventModified =
                        existing.Title != rec.Title ||
                        existing.Description != rec.Description ||
                        existing.Location != rec.Location ||
                        existing.StartDate != rec.StartDate ||
                        existing.EndDate != rec.EndDate ||
                        existing.IsAllDay != rec.IsAllDay ||
                        existing.ReminderMinutesBefore != rec.ReminderMinutesBefore ||
                        existing.Recurrence != rec.Recurrence ||
                        existing.RecurrenceRule != rec.RecurrenceRule ||
                        existing.RecurrenceEnd != rec.RecurrenceEnd ||
                        existing.RemoteETag != rec.RemoteETag ||
                        existing.IsReadOnly != rec.IsReadOnly;

                    existing.Title = rec.Title;
                    existing.Description = rec.Description;
                    existing.Location = rec.Location;
                    existing.StartDate = rec.StartDate;
                    existing.EndDate = rec.EndDate;
                    existing.IsAllDay = rec.IsAllDay;
                    existing.ReminderMinutesBefore = rec.ReminderMinutesBefore;
                    existing.Recurrence = rec.Recurrence;
                    existing.RecurrenceRule = rec.RecurrenceRule;
                    existing.RecurrenceEnd = rec.RecurrenceEnd;
                    existing.Provider = provider;
                    existing.RemoteCalendarId = remoteCalendarId;
                    existing.RemoteHref = rec.RemoteHref ?? existing.RemoteHref;
                    existing.RemoteETag = rec.RemoteETag;
                    existing.IsReadOnly = rec.IsReadOnly;
                    existing.LastSyncedUtc = DateTime.UtcNow;
                    existing.SyncStatus = "Synced";
                    existing.SyncError = null;
                    if (!string.IsNullOrWhiteSpace(rec.ColorHex))
                    {
                        existing.ColorTag = rec.ColorHex!;
                    }
                    if (existing.IsRecurring)
                    {
                        RecurrenceHelper.UpdateNextOccurrence(existing, DateTime.Now);
                    }

                    if (eventModified)
                    {
                        updated++;
                        changed = true;
                    }
                }
                else
                {
                    var newEv = new CalendarEvent
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Title = rec.Title,
                        Description = rec.Description,
                        Location = rec.Location,
                        StartDate = rec.StartDate,
                        EndDate = rec.EndDate,
                        IsAllDay = rec.IsAllDay,
                        ReminderMinutesBefore = rec.ReminderMinutesBefore,
                        AccountId = accountId,
                        Category = "General",
                        ColorTag = !string.IsNullOrWhiteSpace(rec.ColorHex) ? rec.ColorHex! : "#0078D7",
                        Recurrence = rec.Recurrence,
                        RecurrenceRule = rec.RecurrenceRule,
                        RecurrenceEnd = rec.RecurrenceEnd,
                        Provider = provider,
                        RemoteCalendarId = remoteCalendarId,
                        RemoteEventId = rec.RemoteEventId,
                        RemoteHref = rec.RemoteHref,
                        RemoteETag = rec.RemoteETag,
                        LastSyncedUtc = DateTime.UtcNow,
                        UpdatedAtUtc = rec.UpdatedAtUtc ?? DateTime.UtcNow,
                        SyncStatus = "Synced",
                        IsReadOnly = rec.IsReadOnly
                    };
                    if (newEv.IsRecurring)
                    {
                        RecurrenceHelper.UpdateNextOccurrence(newEv, DateTime.Now);
                    }

                    localEvents.Add(newEv);
                    added++;
                    changed = true;
                }
            }

            // 3. On full resync, prune stale synced events belonging to this calendar that are no longer on server
            if (pull.FullResyncPerformed)
            {
                int pruned = localEvents.RemoveAll(e =>
                    string.Equals(e.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(e.RemoteCalendarId, remoteCalendarId, StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(e.RemoteEventId) &&
                    !seenRemoteIds.Contains(e.RemoteEventId!) &&
                    !string.Equals(e.SyncStatus, "PendingCreate", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(e.SyncStatus, "PendingUpdate", StringComparison.OrdinalIgnoreCase));

                if (pruned > 0)
                {
                    deleted += pruned;
                    changed = true;
                }
            }

            return (changed, added, updated, deleted);
        }
    }
}
