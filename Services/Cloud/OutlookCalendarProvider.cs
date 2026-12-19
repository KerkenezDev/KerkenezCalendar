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
    public class OutlookCalendarProvider : ICalendarCloudProvider
    {
        private const string GraphBase = "https://graph.microsoft.com/v1.0";
        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly CalendarSyncStore _syncStore;

        public string ProviderName => "MicrosoftGraph";

        public OutlookCalendarProvider(CalendarSyncStore syncStore)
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
                    var pull = await PullEventsAsync(account, state, primary, ct);
                    if (pull.Success) totalEvents = pull.Events.Count;
                }

                return new CloudTestResult
                {
                    Success = true,
                    CalendarCount = calendars.Count,
                    EventCount = totalEvents,
                    Message = $"Connected to Outlook Calendar ({calendars.Count} calendar(s), {totalEvents} event(s))."
                };
            }
            catch (Exception ex)
            {
                return new CloudTestResult
                {
                    Success = false,
                    Message = $"Outlook Calendar test failed: {ex.Message}"
                };
            }
        }

        public async Task<List<RemoteCalendarEntry>> ListCalendarsAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default)
        {
            string? token = await OutlookCalendarOAuthService.EnsureValidAccessTokenAsync(account, state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException("Microsoft Calendar access token unavailable. Re-authenticate your Outlook account to grant Calendars.ReadWrite consent.");
            }

            var existingById = (state.Calendars ?? new List<RemoteCalendarEntry>())
                .ToDictionary(c => c.Id, StringComparer.Ordinal);

            using var req = CreateRequest(HttpMethod.Get, $"{GraphBase}/me/calendars?$select=id,name,hexColor,isDefaultCalendar,canEdit", token);
            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Microsoft Graph calendars failed ({(int)res.StatusCode}): {json}");
            }

            var results = new List<RemoteCalendarEntry>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string id = item.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "Calendar") : "Calendar";
                    string color = item.TryGetProperty("hexColor", out var cEl) && !string.IsNullOrWhiteSpace(cEl.GetString())
                        ? cEl.GetString()!
                        : "#0078D7";
                    bool isDefault = item.TryGetProperty("isDefaultCalendar", out var dEl) && dEl.GetBoolean();
                    bool canEdit = !item.TryGetProperty("canEdit", out var eEl) || eEl.GetBoolean();

                    existingById.TryGetValue(id, out var prev);

                    results.Add(new RemoteCalendarEntry
                    {
                        Id = id,
                        Name = name,
                        ColorHex = color,
                        IsPrimary = isDefault,
                        IsReadOnly = !canEdit,
                        SyncEnabled = prev?.SyncEnabled ?? isDefault,
                        SyncToken = prev?.SyncToken,
                        CTag = prev?.CTag
                    });
                }
            }

            return results;
        }

        public async Task<CloudPullResult> PullEventsAsync(
            EmailAccount account,
            AccountSyncState state,
            RemoteCalendarEntry calendar,
            CancellationToken ct = default)
        {
            string? token = await OutlookCalendarOAuthService.EnsureValidAccessTokenAsync(account, state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPullResult
                {
                    Success = false,
                    ErrorMessage = "Microsoft Calendar access token unavailable. Re-authenticate your Outlook account to grant Calendars.ReadWrite consent."
                };
            }

            var result = new CloudPullResult
            {
                Success = true,
                FullResyncPerformed = true
            };

            string? nextUrl =
                $"{GraphBase}/me/calendars/{Uri.EscapeDataString(calendar.Id)}/events" +
                "?$top=250&$select=id,subject,bodyPreview,location,start,end,isAllDay,reminderMinutesBeforeStart,isReminderOn,isCancelled,lastModifiedDateTime,recurrence";

            while (!string.IsNullOrWhiteSpace(nextUrl))
            {
                using var req = CreateRequest(HttpMethod.Get, nextUrl, token);
                req.Headers.TryAddWithoutValidation("Prefer", "outlook.timezone=\"UTC\"");

                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                {
                    return new CloudPullResult
                    {
                        Success = false,
                        ErrorMessage = $"Microsoft Graph events pull failed ({(int)res.StatusCode}): {json}"
                    };
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var mapped = ParseGraphEventElement(item, calendar.Id, calendar.ColorHex, calendar.IsReadOnly);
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

                nextUrl = root.TryGetProperty("@odata.nextLink", out var nextEl) ? nextEl.GetString() : null;
            }

            return result;
        }

        public async Task<CloudPushResult> PushCreateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default)
        {
            string? token = await OutlookCalendarOAuthService.EnsureValidAccessTokenAsync(account, state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = "Microsoft Calendar access token unavailable. Re-authenticate your Outlook account to grant Calendars.ReadWrite consent."
                };
            }

            string calId = string.IsNullOrWhiteSpace(ev.RemoteCalendarId)
                ? (state.Calendars.FirstOrDefault(c => c.IsPrimary)?.Id ?? "")
                : ev.RemoteCalendarId;

            string url = string.IsNullOrWhiteSpace(calId)
                ? $"{GraphBase}/me/events"
                : $"{GraphBase}/me/calendars/{Uri.EscapeDataString(calId)}/events";

            string payload = BuildGraphEventPayload(ev);
            using var req = CreateRequest(HttpMethod.Post, url, token);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"Microsoft Graph create failed ({(int)res.StatusCode}): {json}"
                };
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = calId,
                RemoteEventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null,
                RemoteETag = root.TryGetProperty("@odata.etag", out var etagEl) ? etagEl.GetString() : null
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

            string? token = await OutlookCalendarOAuthService.EnsureValidAccessTokenAsync(account, state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = "Microsoft Calendar access token unavailable. Re-authenticate your Outlook account to grant Calendars.ReadWrite consent."
                };
            }

            string url = $"{GraphBase}/me/events/{Uri.EscapeDataString(ev.RemoteEventId)}";
            string payload = BuildGraphEventPayload(ev);

            using var req = CreateRequest(HttpMethod.Patch, url, token);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                return new CloudPushResult { Success = false, NotFoundRemotely = true, ErrorMessage = "Event no longer exists on Outlook Calendar." };
            }

            if (!res.IsSuccessStatusCode)
            {
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"Microsoft Graph update failed ({(int)res.StatusCode}): {json}"
                };
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = ev.RemoteCalendarId,
                RemoteEventId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : ev.RemoteEventId,
                RemoteETag = root.TryGetProperty("@odata.etag", out var etagEl) ? etagEl.GetString() : ev.RemoteETag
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

            string? token = await OutlookCalendarOAuthService.EnsureValidAccessTokenAsync(account, state, _syncStore, ct);
            if (string.IsNullOrWhiteSpace(token))
            {
                return (false, "Microsoft Calendar access token unavailable. Re-authenticate your Outlook account to grant Calendars.ReadWrite consent.");
            }

            string url = $"{GraphBase}/me/events/{Uri.EscapeDataString(remoteEventId)}";
            using var req = CreateRequest(HttpMethod.Delete, url, token);
            using var res = await HttpClient.SendAsync(req, ct);

            if (res.IsSuccessStatusCode || res.StatusCode == HttpStatusCode.NotFound)
            {
                return (true, null);
            }

            string body = await res.Content.ReadAsStringAsync(ct);
            return (false, $"Microsoft Graph delete failed ({(int)res.StatusCode}): {body}");
        }

        private static CloudEventRecord? ParseGraphEventElement(
            JsonElement item,
            string calendarId,
            string? calendarColorHex,
            bool isReadOnly)
        {
            string remoteId = item.TryGetProperty("id", out var idEl) ? (idEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(remoteId)) return null;

            bool isCancelled = item.TryGetProperty("isCancelled", out var cEl) && cEl.GetBoolean();
            if (isCancelled)
            {
                return new CloudEventRecord
                {
                    Provider = "MicrosoftGraph",
                    RemoteCalendarId = calendarId,
                    RemoteEventId = remoteId,
                    IsCancelled = true
                };
            }

            string title = item.TryGetProperty("subject", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString())
                ? sEl.GetString()!
                : "(No Title)";
            string description = item.TryGetProperty("bodyPreview", out var bEl) ? (bEl.GetString() ?? "") : "";
            string location = "";
            if (item.TryGetProperty("location", out var lEl) &&
                lEl.ValueKind == JsonValueKind.Object &&
                lEl.TryGetProperty("displayName", out var ldEl))
            {
                location = ldEl.GetString() ?? "";
            }

            bool isAllDay = item.TryGetProperty("isAllDay", out var adEl) && adEl.GetBoolean();
            DateTime startDate = ParseGraphDateTime(item, "start", isAllDay) ?? DateTime.Today.AddHours(9);
            DateTime endDate = ParseGraphDateTime(item, "end", isAllDay) ?? startDate.AddHours(1);

            if (isAllDay)
            {
                DateTime inclusiveEnd = endDate.Date.AddDays(-1);
                if (inclusiveEnd < startDate.Date) inclusiveEnd = startDate.Date;
                startDate = startDate.Date;
                endDate = inclusiveEnd.AddDays(1).AddSeconds(-1);
            }

            int reminderMinutes = -1;
            bool isReminderOn = item.TryGetProperty("isReminderOn", out var roEl) && roEl.GetBoolean();
            if (isReminderOn && item.TryGetProperty("reminderMinutesBeforeStart", out var rmEl))
            {
                reminderMinutes = rmEl.GetInt32();
            }

            string recurrence = "None";
            string? rrule = null;
            DateTime? recurrenceEnd = null;
            if (item.TryGetProperty("recurrence", out var recEl) && recEl.ValueKind == JsonValueKind.Object)
            {
                var pattern = ParseGraphRecurrence(recEl, startDate);
                if (pattern != null && pattern.IsActive)
                {
                    recurrence = pattern.Frequency;
                    rrule = RecurrenceHelper.ToRRule(pattern);
                    recurrenceEnd = pattern.UntilDate;
                }
            }

            DateTime? updatedAtUtc = null;
            if (item.TryGetProperty("lastModifiedDateTime", out var lmEl) &&
                DateTimeOffset.TryParse(lmEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lmDto))
            {
                updatedAtUtc = lmDto.UtcDateTime;
            }

            string? etag = item.TryGetProperty("@odata.etag", out var etEl) ? etEl.GetString() : null;

            return new CloudEventRecord
            {
                Provider = "MicrosoftGraph",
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

        private static DateTime? ParseGraphDateTime(JsonElement parent, string propertyName, bool isAllDay)
        {
            if (!parent.TryGetProperty(propertyName, out var dtObj) || dtObj.ValueKind != JsonValueKind.Object)
                return null;

            string? dtStr = dtObj.TryGetProperty("dateTime", out var dEl) ? dEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(dtStr)) return null;

            if (!DateTime.TryParse(dtStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
                return null;

            if (isAllDay) return DateTime.SpecifyKind(utc.Date, DateTimeKind.Local);
            return utc.ToLocalTime();
        }

        private static RecurrencePattern? ParseGraphRecurrence(JsonElement recEl, DateTime startDate)
        {
            if (!recEl.TryGetProperty("pattern", out var pat) || pat.ValueKind != JsonValueKind.Object)
                return null;

            string type = pat.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
            int interval = pat.TryGetProperty("interval", out var iEl) ? Math.Max(1, iEl.GetInt32()) : 1;

            var rp = new RecurrencePattern { Interval = interval };
            switch (type.ToLowerInvariant())
            {
                case "daily": rp.Frequency = "Daily"; break;
                case "weekly":
                    rp.Frequency = "Weekly";
                    if (pat.TryGetProperty("daysOfWeek", out var days) && days.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in days.EnumerateArray())
                        {
                            if (Enum.TryParse<DayOfWeek>(d.GetString(), true, out var dow))
                                rp.DaysOfWeek.Add(dow);
                        }
                    }
                    break;
                case "absolutemonthly":
                    rp.Frequency = "Monthly";
                    if (pat.TryGetProperty("dayOfMonth", out var dom)) rp.DayOfMonth = dom.GetInt32();
                    break;
                case "relativemonthly":
                    rp.Frequency = "Monthly";
                    rp.WeekOfMonth = ParseGraphIndex(pat.TryGetProperty("index", out var idx) ? idx.GetString() : null);
                    if (pat.TryGetProperty("daysOfWeek", out var mdays) && mdays.ValueKind == JsonValueKind.Array && mdays.GetArrayLength() > 0 &&
                        Enum.TryParse<DayOfWeek>(mdays[0].GetString(), true, out var mdow))
                    {
                        rp.SpecificWeekday = mdow;
                    }
                    break;
                case "absoluteyearly":
                    rp.Frequency = "Yearly";
                    if (pat.TryGetProperty("month", out var ym)) rp.MonthOfYear = ym.GetInt32();
                    if (pat.TryGetProperty("dayOfMonth", out var ydom)) rp.DayOfMonth = ydom.GetInt32();
                    break;
                default:
                    return null;
            }

            if (recEl.TryGetProperty("range", out var range) &&
                range.ValueKind == JsonValueKind.Object &&
                range.TryGetProperty("type", out var rt) &&
                string.Equals(rt.GetString(), "endDate", StringComparison.OrdinalIgnoreCase) &&
                range.TryGetProperty("endDate", out var ed) &&
                DateTime.TryParse(ed.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var until))
            {
                rp.UntilDate = until.Date.AddDays(1).AddSeconds(-1);
            }

            return rp;
        }

        private static int ParseGraphIndex(string? index) => (index ?? "").ToLowerInvariant() switch
        {
            "first" => 1,
            "second" => 2,
            "third" => 3,
            "fourth" => 4,
            "last" => -1,
            _ => 1
        };

        private static string BuildGraphEventPayload(CalendarEvent ev)
        {
            var obj = new JsonObject
            {
                ["subject"] = ev.Title ?? "",
                ["body"] = new JsonObject
                {
                    ["contentType"] = "text",
                    ["content"] = ev.Description ?? ""
                },
                ["location"] = new JsonObject
                {
                    ["displayName"] = ev.Location ?? ""
                },
                ["isAllDay"] = ev.IsAllDay,
                ["isReminderOn"] = ev.ReminderMinutesBefore >= 0,
                ["reminderMinutesBeforeStart"] = ev.ReminderMinutesBefore >= 0 ? ev.ReminderMinutesBefore : 0
            };

            if (ev.IsAllDay)
            {
                DateTime startDay = ev.StartDate.Date;
                DateTime exclusiveEnd = (ev.EndDate.Date < startDay ? startDay : ev.EndDate.Date).AddDays(1);
                obj["start"] = new JsonObject { ["dateTime"] = startDay.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };
                obj["end"] = new JsonObject { ["dateTime"] = exclusiveEnd.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };
            }
            else
            {
                DateTime startUtc = DateTime.SpecifyKind(ev.StartDate, DateTimeKind.Local).ToUniversalTime();
                DateTime endUtc = DateTime.SpecifyKind(ev.EndDate <= ev.StartDate ? ev.StartDate.AddHours(1) : ev.EndDate, DateTimeKind.Local).ToUniversalTime();
                obj["start"] = new JsonObject { ["dateTime"] = startUtc.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };
                obj["end"] = new JsonObject { ["dateTime"] = endUtc.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };
            }

            if (ev.IsRecurring && !string.IsNullOrWhiteSpace(ev.RecurrenceRule))
            {
                var p = RecurrenceHelper.ParseRRule(ev.RecurrenceRule, ev.StartDate);
                if (p.IsActive)
                {
                    var pat = new JsonObject { ["interval"] = Math.Max(1, p.Interval) };
                    switch (p.Frequency)
                    {
                        case "Daily":
                            pat["type"] = "daily";
                            break;
                        case "Weekly":
                            pat["type"] = "weekly";
                            var daysArr = new JsonArray();
                            foreach (var d in (p.DaysOfWeek.Count > 0 ? p.DaysOfWeek : new List<DayOfWeek> { ev.StartDate.DayOfWeek }))
                                daysArr.Add(d.ToString().ToLowerInvariant());
                            pat["daysOfWeek"] = daysArr;
                            break;
                        case "Monthly":
                            if (p.WeekOfMonth.HasValue && p.SpecificWeekday.HasValue)
                            {
                                pat["type"] = "relativeMonthly";
                                pat["index"] = p.WeekOfMonth.Value switch { 1 => "first", 2 => "second", 3 => "third", 4 => "fourth", -1 => "last", _ => "first" };
                                pat["daysOfWeek"] = new JsonArray(p.SpecificWeekday.Value.ToString().ToLowerInvariant());
                            }
                            else
                            {
                                pat["type"] = "absoluteMonthly";
                                pat["dayOfMonth"] = p.DayOfMonth ?? ev.StartDate.Day;
                            }
                            break;
                        case "Yearly":
                            pat["type"] = "absoluteYearly";
                            pat["month"] = p.MonthOfYear ?? ev.StartDate.Month;
                            pat["dayOfMonth"] = p.DayOfMonth ?? ev.StartDate.Day;
                            break;
                    }

                    var range = new JsonObject
                    {
                        ["startDate"] = ev.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    };
                    if (p.UntilDate.HasValue)
                    {
                        range["type"] = "endDate";
                        range["endDate"] = p.UntilDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        range["type"] = "noEnd";
                    }

                    obj["recurrence"] = new JsonObject { ["pattern"] = pat, ["range"] = range };
                }
            }

            return obj.ToJsonString();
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
