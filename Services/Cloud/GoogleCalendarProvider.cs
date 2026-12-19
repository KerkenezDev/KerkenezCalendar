using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class GoogleCalendarProvider : ICalendarCloudProvider
    {
        private const string BaseUrl = "https://www.googleapis.com/calendar/v3";
        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly CalendarSyncStore _syncStore;

        public string ProviderName => "Google";

        public GoogleCalendarProvider(CalendarSyncStore syncStore)
        {
            _syncStore = syncStore;
        }

        public async Task<CloudTestResult> TestConnectionAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default)
        {
            try
            {
                var calendars = await ListCalendarsAsync(account, state, ct);
                int totalEvents = 0;

                var primary = calendars.FirstOrDefault(c => c.IsPrimary) ?? calendars.FirstOrDefault();
                if (primary != null)
                {
                    string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        return new CloudTestResult
                        {
                            Success = false,
                            Message = "Failed to acquire valid Google OAuth token. Please re-link Google Calendar."
                        };
                    }

                    string url = $"{BaseUrl}/calendars/{Uri.EscapeDataString(primary.Id)}/events?singleEvents=false&maxResults=100&timeMin={Uri.EscapeDataString(DateTime.UtcNow.AddMonths(-6).ToString("O"))}";
                    using var req = CreateRequest(HttpMethod.Get, url, token);
                    using var res = await HttpClient.SendAsync(req, ct);
                    if (res.IsSuccessStatusCode)
                    {
                        string json = await res.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                        {
                            totalEvents = items.GetArrayLength();
                        }
                    }
                }

                return new CloudTestResult
                {
                    Success = true,
                    CalendarCount = calendars.Count,
                    EventCount = totalEvents,
                    Message = $"Connected to Google Calendar ({calendars.Count} calendar(s), {totalEvents} recent event(s) on primary)."
                };
            }
            catch (Exception ex)
            {
                return new CloudTestResult
                {
                    Success = false,
                    Message = $"Google Calendar test failed: {ex.Message}"
                };
            }
        }

        public async Task<List<RemoteCalendarEntry>> ListCalendarsAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default)
        {
            string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("Google Calendar access token unavailable. Please re-link Google Calendar.");
            }

            var existingById = (state.Calendars ?? new List<RemoteCalendarEntry>())
                .ToDictionary(c => c.Id, StringComparer.Ordinal);

            var results = new List<RemoteCalendarEntry>();
            string? pageToken = null;

            do
            {
                string url = $"{BaseUrl}/users/me/calendarList?maxResults=100";
                if (!string.IsNullOrEmpty(pageToken))
                {
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";
                }

                using var req = CreateRequest(HttpMethod.Get, url, token);
                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"Google calendarList failed ({(int)res.StatusCode}): {json}");
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        string id = item.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(id)) continue;

                        string summary = item.TryGetProperty("summaryOverride", out var so) && !string.IsNullOrWhiteSpace(so.GetString())
                            ? so.GetString()!
                            : (item.TryGetProperty("summary", out var sm) ? (sm.GetString() ?? id) : id);

                        string color = item.TryGetProperty("backgroundColor", out var bg) ? (bg.GetString() ?? "#0078D7") : "#0078D7";
                        bool isPrimary = item.TryGetProperty("primary", out var pr) && pr.GetBoolean();
                        bool selected = !item.TryGetProperty("selected", out var sel) || sel.GetBoolean();
                        string accessRole = item.TryGetProperty("accessRole", out var ar) ? (ar.GetString() ?? "reader") : "reader";
                        bool isReadOnly = !string.Equals(accessRole, "owner", StringComparison.OrdinalIgnoreCase) &&
                                          !string.Equals(accessRole, "writer", StringComparison.OrdinalIgnoreCase);

                        existingById.TryGetValue(id, out var prev);

                        results.Add(new RemoteCalendarEntry
                        {
                            Id = id,
                            Name = summary,
                            ColorHex = color,
                            IsPrimary = isPrimary,
                            IsReadOnly = isReadOnly,
                            SyncEnabled = prev?.SyncEnabled ?? (isPrimary || selected),
                            SyncToken = prev?.SyncToken,
                            CTag = prev?.CTag,
                            Href = prev?.Href
                        });
                    }
                }

                pageToken = root.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            }
            while (!string.IsNullOrEmpty(pageToken));

            return results;
        }

        public async Task<CloudPullResult> PullEventsAsync(
            EmailAccount account,
            AccountSyncState state,
            RemoteCalendarEntry calendar,
            CancellationToken ct = default)
        {
            string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPullResult { Success = false, ErrorMessage = "Google Calendar access token unavailable." };
            }

            bool incremental = !string.IsNullOrWhiteSpace(calendar.SyncToken);
            var pull = await ExecutePullAsync(token, calendar, incremental, ct);

            // Handle 410 Gone (expired syncToken) by performing a full resync
            if (!pull.Success && incremental && pull.ErrorMessage == "SYNC_TOKEN_EXPIRED")
            {
                CalendarLogBus.Log($"[*] Google sync token expired for '{calendar.Name}'; performing full resync.");
                calendar.SyncToken = null;
                pull = await ExecutePullAsync(token, calendar, false, ct);
            }

            return pull;
        }

        private static async Task<CloudPullResult> ExecutePullAsync(
            string token,
            RemoteCalendarEntry calendar,
            bool useSyncToken,
            CancellationToken ct)
        {
            var result = new CloudPullResult
            {
                Success = true,
                FullResyncPerformed = !useSyncToken
            };

            string? pageToken = null;
            string? nextSyncToken = null;

            do
            {
                var sb = new StringBuilder($"{BaseUrl}/calendars/{Uri.EscapeDataString(calendar.Id)}/events?singleEvents=false&maxResults=250");
                if (useSyncToken && !string.IsNullOrWhiteSpace(calendar.SyncToken))
                {
                    sb.Append($"&showDeleted=true&syncToken={Uri.EscapeDataString(calendar.SyncToken)}");
                }
                else
                {
                    string timeMin = DateTime.UtcNow.AddMonths(-6).ToString("O");
                    sb.Append($"&showDeleted=false&timeMin={Uri.EscapeDataString(timeMin)}");
                }

                if (!string.IsNullOrEmpty(pageToken))
                {
                    sb.Append($"&pageToken={Uri.EscapeDataString(pageToken)}");
                }

                using var req = CreateRequest(HttpMethod.Get, sb.ToString(), token);
                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (res.StatusCode == HttpStatusCode.Gone && useSyncToken)
                {
                    return new CloudPullResult { Success = false, ErrorMessage = "SYNC_TOKEN_EXPIRED" };
                }

                if (!res.IsSuccessStatusCode)
                {
                    return new CloudPullResult
                    {
                        Success = false,
                        ErrorMessage = $"Google events pull failed ({(int)res.StatusCode}): {json}"
                    };
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in items.EnumerateArray())
                    {
                        var mapped = ParseGoogleEventElement(item, calendar.Id, calendar.ColorHex, calendar.IsReadOnly);
                        if (mapped == null) continue;

                        if (mapped.IsCancelled)
                        {
                            result.DeletedRemoteIds.Add(mapped.RemoteEventId);
                        }
                        else
                        {
                            result.Events.Add(mapped);
                        }
                    }
                }

                pageToken = root.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
                if (root.TryGetProperty("nextSyncToken", out var nst) && !string.IsNullOrWhiteSpace(nst.GetString()))
                {
                    nextSyncToken = nst.GetString();
                }
            }
            while (!string.IsNullOrEmpty(pageToken));

            result.NextSyncToken = nextSyncToken ?? calendar.SyncToken;
            return result;
        }

        public async Task<CloudPushResult> PushCreateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default)
        {
            string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPushResult { Success = false, ErrorMessage = "Google Calendar access token unavailable." };
            }

            string calId = string.IsNullOrWhiteSpace(ev.RemoteCalendarId)
                ? (state.Calendars.FirstOrDefault(c => c.IsPrimary)?.Id ?? "primary")
                : ev.RemoteCalendarId;

            string payload = BuildGoogleEventPayload(ev);
            string url = $"{BaseUrl}/calendars/{Uri.EscapeDataString(calId)}/events";

            using var req = CreateRequest(HttpMethod.Post, url, token);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"Google create event failed ({(int)res.StatusCode}): {json}"
                };
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = calId,
                RemoteEventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null,
                RemoteETag = root.TryGetProperty("etag", out var etagEl) ? etagEl.GetString() : null
            };
        }

        public async Task<CloudPushResult> PushUpdateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(ev.RemoteEventId))
            {
                return await PushCreateAsync(account, state, ev, ct);
            }

            string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPushResult { Success = false, ErrorMessage = "Google Calendar access token unavailable." };
            }

            string calId = string.IsNullOrWhiteSpace(ev.RemoteCalendarId) ? "primary" : ev.RemoteCalendarId;
            string payload = BuildGoogleEventPayload(ev);
            string url = $"{BaseUrl}/calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(ev.RemoteEventId)}";

            using var req = CreateRequest(HttpMethod.Patch, url, token);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (res.StatusCode == HttpStatusCode.NotFound || res.StatusCode == HttpStatusCode.Gone)
            {
                return new CloudPushResult
                {
                    Success = false,
                    NotFoundRemotely = true,
                    ErrorMessage = "Event no longer exists on Google Calendar."
                };
            }

            if (!res.IsSuccessStatusCode)
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"Google update event failed ({(int)res.StatusCode}): {json}"
                };
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = calId,
                RemoteEventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : ev.RemoteEventId,
                RemoteETag = root.TryGetProperty("etag", out var etagEl) ? etagEl.GetString() : ev.RemoteETag
            };
        }

        public async Task<(bool Success, string? ErrorMessage)> PushDeleteAsync(
            EmailAccount account,
            AccountSyncState state,
            string remoteCalendarId,
            string remoteEventId,
            string? remoteHref,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(remoteEventId)) return (true, null);

            string? token = await GoogleCalendarOAuthService.EnsureValidAccessTokenAsync(state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return (false, "Google Calendar access token unavailable.");
            }

            string calId = string.IsNullOrWhiteSpace(remoteCalendarId) ? "primary" : remoteCalendarId;
            string url = $"{BaseUrl}/calendars/{Uri.EscapeDataString(calId)}/events/{Uri.EscapeDataString(remoteEventId)}";

            using var req = CreateRequest(HttpMethod.Delete, url, token);
            using var res = await HttpClient.SendAsync(req, ct);

            if (res.IsSuccessStatusCode ||
                res.StatusCode == HttpStatusCode.NotFound ||
                res.StatusCode == HttpStatusCode.Gone)
            {
                return (true, null);
            }

            string body = await res.Content.ReadAsStringAsync(ct);
            return (false, $"Google delete event failed ({(int)res.StatusCode}): {body}");
        }

        /// <summary>
        /// Parses a Google Calendar API v3 event JSON element into a provider-neutral CloudEventRecord.
        /// </summary>
        public static CloudEventRecord? ParseGoogleEventElement(
            JsonElement item,
            string calendarId,
            string? calendarColorHex = null,
            bool isReadOnly = false)
        {
            string remoteId = item.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(remoteId)) return null;

            string status = item.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "confirmed") : "confirmed";
            if (string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return new CloudEventRecord
                {
                    Provider = "Google",
                    RemoteCalendarId = calendarId,
                    RemoteEventId = remoteId,
                    IsCancelled = true
                };
            }

            string title = item.TryGetProperty("summary", out var sumEl) && !string.IsNullOrWhiteSpace(sumEl.GetString())
                ? sumEl.GetString()!
                : "(No Title)";
            string description = item.TryGetProperty("description", out var descEl) ? (descEl.GetString() ?? "") : "";
            string location = item.TryGetProperty("location", out var locEl) ? (locEl.GetString() ?? "") : "";
            string? etag = item.TryGetProperty("etag", out var etagEl) ? etagEl.GetString() : null;

            DateTime? updatedAtUtc = null;
            if (item.TryGetProperty("updated", out var updEl) &&
                DateTimeOffset.TryParse(updEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updDto))
            {
                updatedAtUtc = updDto.UtcDateTime;
            }

            bool isAllDay = false;
            DateTime startDate = DateTime.Today.AddHours(9);
            DateTime endDate = DateTime.Today.AddHours(10);

            if (item.TryGetProperty("start", out var startEl))
            {
                if (startEl.TryGetProperty("date", out var sDateEl) && !string.IsNullOrWhiteSpace(sDateEl.GetString()))
                {
                    isAllDay = true;
                    startDate = DateTime.ParseExact(sDateEl.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture).Date;
                    if (item.TryGetProperty("end", out var endEl) &&
                        endEl.TryGetProperty("date", out var eDateEl) &&
                        !string.IsNullOrWhiteSpace(eDateEl.GetString()))
                    {
                        DateTime exclusiveEnd = DateTime.ParseExact(eDateEl.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture).Date;
                        DateTime inclusiveEnd = exclusiveEnd.AddDays(-1);
                        if (inclusiveEnd < startDate) inclusiveEnd = startDate;
                        endDate = inclusiveEnd.AddDays(1).AddSeconds(-1);
                    }
                    else
                    {
                        endDate = startDate.AddDays(1).AddSeconds(-1);
                    }
                }
                else if (startEl.TryGetProperty("dateTime", out var sDtEl) && !string.IsNullOrWhiteSpace(sDtEl.GetString()))
                {
                    startDate = DateTimeOffset.Parse(sDtEl.GetString()!, CultureInfo.InvariantCulture).LocalDateTime;
                    if (item.TryGetProperty("end", out var endEl) &&
                        endEl.TryGetProperty("dateTime", out var eDtEl) &&
                        !string.IsNullOrWhiteSpace(eDtEl.GetString()))
                    {
                        endDate = DateTimeOffset.Parse(eDtEl.GetString()!, CultureInfo.InvariantCulture).LocalDateTime;
                    }
                    else
                    {
                        endDate = startDate.AddHours(1);
                    }
                }
            }

            string recurrence = "None";
            string? rrule = null;
            DateTime? recurrenceEnd = null;
            if (item.TryGetProperty("recurrence", out var recEl) && recEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in recEl.EnumerateArray())
                {
                    string line = entry.GetString() ?? "";
                    if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                    {
                        rrule = line.Substring(6).Trim();
                        var pattern = RecurrenceHelper.ParseRRule(rrule, startDate);
                        if (pattern.IsActive)
                        {
                            recurrence = pattern.Frequency;
                            recurrenceEnd = pattern.UntilDate;
                        }
                        break;
                    }
                }
            }

            int reminderMinutes = -1;
            if (item.TryGetProperty("reminders", out var remEl) && remEl.ValueKind == JsonValueKind.Object)
            {
                if (remEl.TryGetProperty("overrides", out var overrides) &&
                    overrides.ValueKind == JsonValueKind.Array &&
                    overrides.GetArrayLength() > 0)
                {
                    var first = overrides[0];
                    if (first.TryGetProperty("minutes", out var mins))
                    {
                        reminderMinutes = mins.GetInt32();
                    }
                }
                else if (remEl.TryGetProperty("useDefault", out var ud) && ud.GetBoolean())
                {
                    reminderMinutes = 15;
                }
            }

            return new CloudEventRecord
            {
                Provider = "Google",
                RemoteCalendarId = calendarId,
                RemoteEventId = remoteId,
                RemoteETag = etag,
                Title = title,
                Description = description,
                Location = location,
                StartDate = startDate,
                EndDate = endDate,
                IsAllDay = isAllDay,
                ReminderMinutesBefore = reminderMinutes,
                Recurrence = recurrence,
                RecurrenceRule = rrule,
                RecurrenceEnd = recurrenceEnd,
                UpdatedAtUtc = updatedAtUtc,
                IsReadOnly = isReadOnly,
                ColorHex = calendarColorHex
            };
        }

        /// <summary>
        /// Serializes a local CalendarEvent to a Google Calendar API v3 JSON payload.
        /// </summary>
        public static string BuildGoogleEventPayload(CalendarEvent ev)
        {
            var obj = new JsonObject
            {
                ["summary"] = ev.Title ?? "",
                ["description"] = ev.Description ?? "",
                ["location"] = ev.Location ?? ""
            };

            if (ev.IsAllDay)
            {
                DateTime startDay = ev.StartDate.Date;
                DateTime endDayInclusive = ev.EndDate.Date < startDay ? startDay : ev.EndDate.Date;
                DateTime exclusiveEnd = endDayInclusive.AddDays(1);

                obj["start"] = new JsonObject { ["date"] = startDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
                obj["end"] = new JsonObject { ["date"] = exclusiveEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            }
            else
            {
                string ianaTz = GetLocalIanaTimeZone();
                var startLocal = DateTime.SpecifyKind(ev.StartDate, DateTimeKind.Local);
                var endLocal = DateTime.SpecifyKind(ev.EndDate <= ev.StartDate ? ev.StartDate.AddHours(1) : ev.EndDate, DateTimeKind.Local);

                var startDto = new DateTimeOffset(startLocal);
                var endDto = new DateTimeOffset(endLocal);

                obj["start"] = new JsonObject
                {
                    ["dateTime"] = startDto.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    ["timeZone"] = ianaTz
                };
                obj["end"] = new JsonObject
                {
                    ["dateTime"] = endDto.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                    ["timeZone"] = ianaTz
                };
            }

            if (ev.IsRecurring && !string.IsNullOrWhiteSpace(ev.RecurrenceRule))
            {
                string rrule = ev.RecurrenceRule.Trim();
                if (rrule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                {
                    rrule = rrule.Substring(6);
                }
                obj["recurrence"] = new JsonArray($"RRULE:{rrule}");
            }

            var overrides = new JsonArray();
            if (ev.ReminderMinutesBefore >= 0)
            {
                overrides.Add(new JsonObject
                {
                    ["method"] = "popup",
                    ["minutes"] = ev.ReminderMinutesBefore
                });
            }
            obj["reminders"] = new JsonObject
            {
                ["useDefault"] = false,
                ["overrides"] = overrides
            };

            return obj.ToJsonString();
        }

        private static string GetLocalIanaTimeZone()
        {
            try
            {
                if (TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? iana) &&
                    !string.IsNullOrWhiteSpace(iana))
                {
                    return iana;
                }
            }
            catch { }
            return "UTC";
        }

        private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string bearerToken)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return req;
        }
    }
}
