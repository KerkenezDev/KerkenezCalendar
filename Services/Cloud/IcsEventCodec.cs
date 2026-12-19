using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    /// <summary>
    /// Pure C# RFC 5545 VCALENDAR/VEVENT parser and serializer for CalDAV providers.
    /// </summary>
    public static class IcsEventCodec
    {
        public static List<CloudEventRecord> ParseCalendarData(
            string icsText,
            string remoteCalendarId,
            string? remoteHref = null,
            string? remoteETag = null,
            string? colorHex = null,
            bool isReadOnly = false)
        {
            var results = new List<CloudEventRecord>();
            if (string.IsNullOrWhiteSpace(icsText)) return results;

            var lines = UnfoldLines(icsText);
            bool inEvent = false;
            bool inAlarm = false;

            string? uid = null;
            string? summary = null;
            string? description = null;
            string? location = null;
            string? rrule = null;
            string? status = null;
            DateTime? startDate = null;
            DateTime? endDate = null;
            DateTime? lastModifiedUtc = null;
            bool isAllDay = false;
            int reminderMinutes = -1;

            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;

                if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    inEvent = true;
                    inAlarm = false;
                    uid = null;
                    summary = null;
                    description = null;
                    location = null;
                    rrule = null;
                    status = null;
                    startDate = null;
                    endDate = null;
                    lastModifiedUtc = null;
                    isAllDay = false;
                    reminderMinutes = -1;
                    continue;
                }

                if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    if (inEvent && !string.IsNullOrWhiteSpace(uid))
                    {
                        bool cancelled = string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
                        DateTime start = startDate ?? DateTime.Today.AddHours(9);
                        DateTime end = endDate ?? (isAllDay ? start.Date.AddDays(1).AddSeconds(-1) : start.AddHours(1));

                        if (isAllDay && endDate.HasValue)
                        {
                            DateTime inclusiveEnd = endDate.Value.Date.AddDays(-1);
                            if (inclusiveEnd < start.Date) inclusiveEnd = start.Date;
                            end = inclusiveEnd.AddDays(1).AddSeconds(-1);
                        }

                        string recFreq = "None";
                        DateTime? recEnd = null;
                        if (!string.IsNullOrWhiteSpace(rrule))
                        {
                            var pattern = RecurrenceHelper.ParseRRule(rrule, start);
                            if (pattern.IsActive)
                            {
                                recFreq = pattern.Frequency;
                                recEnd = pattern.UntilDate;
                            }
                        }

                        results.Add(new CloudEventRecord
                        {
                            Provider = "CalDAV",
                            RemoteCalendarId = remoteCalendarId,
                            RemoteEventId = uid!,
                            RemoteHref = remoteHref,
                            RemoteETag = remoteETag,
                            Title = string.IsNullOrWhiteSpace(summary) ? "(No Title)" : summary!,
                            Description = description ?? "",
                            Location = location ?? "",
                            StartDate = start,
                            EndDate = end,
                            IsAllDay = isAllDay,
                            ReminderMinutesBefore = reminderMinutes,
                            Recurrence = recFreq,
                            RecurrenceRule = rrule,
                            RecurrenceEnd = recEnd,
                            UpdatedAtUtc = lastModifiedUtc,
                            IsCancelled = cancelled,
                            IsReadOnly = isReadOnly,
                            ColorHex = colorHex
                        });
                    }
                    inEvent = false;
                    inAlarm = false;
                    continue;
                }

                if (!inEvent) continue;

                if (line.Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase))
                {
                    inAlarm = true;
                    continue;
                }
                if (line.Equals("END:VALARM", StringComparison.OrdinalIgnoreCase))
                {
                    inAlarm = false;
                    continue;
                }

                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string propPart = line.Substring(0, colonIdx);
                string value = line.Substring(colonIdx + 1);
                var propTokens = propPart.Split(';');
                string propName = propTokens[0].ToUpperInvariant();

                if (inAlarm)
                {
                    if (propName == "TRIGGER" && reminderMinutes < 0)
                    {
                        var parsed = ParseTriggerMinutes(value);
                        if (parsed.HasValue) reminderMinutes = parsed.Value;
                    }
                    continue;
                }

                switch (propName)
                {
                    case "UID":
                        uid = UnescapeIcs(value).Trim();
                        break;
                    case "SUMMARY":
                        summary = UnescapeIcs(value);
                        break;
                    case "DESCRIPTION":
                        description = UnescapeIcs(value);
                        break;
                    case "LOCATION":
                        location = UnescapeIcs(value);
                        break;
                    case "STATUS":
                        status = value.Trim();
                        break;
                    case "RRULE":
                        rrule = value.Trim();
                        break;
                    case "DTSTART":
                        var ds = ParseIcsDateTime(propTokens, value);
                        if (ds.Date.HasValue)
                        {
                            startDate = ds.Date.Value;
                            isAllDay = ds.IsDateOnly;
                        }
                        break;
                    case "DTEND":
                        var de = ParseIcsDateTime(propTokens, value);
                        if (de.Date.HasValue)
                        {
                            endDate = de.Date.Value;
                        }
                        break;
                    case "LAST-MODIFIED":
                    case "DTSTAMP":
                        if (propName == "LAST-MODIFIED" || !lastModifiedUtc.HasValue)
                        {
                            var lm = ParseIcsDateTime(propTokens, value);
                            if (lm.Date.HasValue) lastModifiedUtc = lm.Date.Value.ToUniversalTime();
                        }
                        break;
                }
            }

            return results;
        }

        public static string SerializeEvent(CalendarEvent ev, string? uidOverride = null)
        {
            string uid = !string.IsNullOrWhiteSpace(uidOverride)
                ? uidOverride!
                : (!string.IsNullOrWhiteSpace(ev.RemoteEventId) ? ev.RemoteEventId! : $"{ev.Id}@kerkenez.local");

            var sb = new StringBuilder();
            sb.Append("BEGIN:VCALENDAR\r\n");
            sb.Append("VERSION:2.0\r\n");
            sb.Append("PRODID:-//Kerkenez//Kerkenez Calendar 1.1//EN\r\n");
            sb.Append("CALSCALE:GREGORIAN\r\n");
            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append($"UID:{EscapeIcs(uid)}\r\n");
            sb.Append($"DTSTAMP:{DateTime.UtcNow:yyyyMMdd\\THHmmss\\Z}\r\n");
            sb.Append($"LAST-MODIFIED:{DateTime.UtcNow:yyyyMMdd\\THHmmss\\Z}\r\n");

            if (ev.IsAllDay)
            {
                DateTime startDay = ev.StartDate.Date;
                DateTime endInclusive = ev.EndDate.Date < startDay ? startDay : ev.EndDate.Date;
                sb.Append($"DTSTART;VALUE=DATE:{startDay:yyyyMMdd}\r\n");
                sb.Append($"DTEND;VALUE=DATE:{endInclusive.AddDays(1):yyyyMMdd}\r\n");
            }
            else
            {
                DateTime startUtc = DateTime.SpecifyKind(ev.StartDate, DateTimeKind.Local).ToUniversalTime();
                DateTime endUtc = DateTime.SpecifyKind(ev.EndDate <= ev.StartDate ? ev.StartDate.AddHours(1) : ev.EndDate, DateTimeKind.Local).ToUniversalTime();
                sb.Append($"DTSTART:{startUtc:yyyyMMdd\\THHmmss\\Z}\r\n");
                sb.Append($"DTEND:{endUtc:yyyyMMdd\\THHmmss\\Z}\r\n");
            }

            if (ev.IsRecurring && !string.IsNullOrWhiteSpace(ev.RecurrenceRule))
            {
                string rule = ev.RecurrenceRule.Trim();
                if (rule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                    rule = rule.Substring(6);
                sb.Append($"RRULE:{rule}\r\n");
            }

            sb.Append($"SUMMARY:{EscapeIcs(ev.Title ?? "")}\r\n");
            if (!string.IsNullOrWhiteSpace(ev.Description))
            {
                sb.Append($"DESCRIPTION:{EscapeIcs(ev.Description)}\r\n");
            }
            if (!string.IsNullOrWhiteSpace(ev.Location))
            {
                sb.Append($"LOCATION:{EscapeIcs(ev.Location)}\r\n");
            }

            if (ev.ReminderMinutesBefore >= 0)
            {
                sb.Append("BEGIN:VALARM\r\n");
                sb.Append("ACTION:DISPLAY\r\n");
                sb.Append($"DESCRIPTION:{EscapeIcs(ev.Title ?? "Reminder")}\r\n");
                sb.Append($"TRIGGER:-PT{ev.ReminderMinutesBefore}M\r\n");
                sb.Append("END:VALARM\r\n");
            }

            sb.Append("END:VEVENT\r\n");
            sb.Append("END:VCALENDAR\r\n");
            return sb.ToString();
        }

        private static List<string> UnfoldLines(string text)
        {
            string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
            var rawLines = normalized.Split('\n');
            var unfolded = new List<string>(rawLines.Length);

            foreach (var line in rawLines)
            {
                if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && unfolded.Count > 0)
                {
                    unfolded[^1] += line.Substring(1);
                }
                else
                {
                    unfolded.Add(line);
                }
            }
            return unfolded;
        }

        private static (DateTime? Date, bool IsDateOnly) ParseIcsDateTime(string[] propTokens, string value)
        {
            string v = value.Trim();
            bool valueIsDate = false;
            string? tzid = null;

            for (int i = 1; i < propTokens.Length; i++)
            {
                string tok = propTokens[i];
                if (tok.Equals("VALUE=DATE", StringComparison.OrdinalIgnoreCase))
                {
                    valueIsDate = true;
                }
                else if (tok.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))
                {
                    tzid = tok.Substring(5).Trim('"');
                }
            }

            if (valueIsDate || (v.Length == 8 && v.All(char.IsDigit)))
            {
                if (DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    return (DateTime.SpecifyKind(d.Date, DateTimeKind.Local), true);
                }
            }

            if (v.EndsWith("Z", StringComparison.OrdinalIgnoreCase))
            {
                if (DateTime.TryParseExact(v, "yyyyMMdd\\THHmmss\\Z", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
                {
                    return (utc.ToLocalTime(), false);
                }
            }

            if (DateTime.TryParseExact(v, "yyyyMMdd\\THHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                if (!string.IsNullOrWhiteSpace(tzid))
                {
                    var tz = ResolveTimeZone(tzid);
                    if (tz != null)
                    {
                        DateTime utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), tz);
                        return (utc.ToLocalTime(), false);
                    }
                }
                return (DateTime.SpecifyKind(dt, DateTimeKind.Local), false);
            }

            return (null, false);
        }

        private static TimeZoneInfo? ResolveTimeZone(string tzid)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(tzid); } catch { }
            try
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(tzid, out string? winId) && !string.IsNullOrWhiteSpace(winId))
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(winId);
                }
            }
            catch { }
            return null;
        }

        private static int? ParseTriggerMinutes(string value)
        {
            string v = value.Trim().ToUpperInvariant();
            if (v == "PT0S" || v == "PT0M" || v == "-PT0S" || v == "-PT0M") return 0;

            // Only handle "before start" triggers (leading '-')
            var match = Regex.Match(v, @"^-P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$");
            if (!match.Success) return null;

            int weeks = match.Groups[1].Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            int days = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            int hours = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
            int mins = match.Groups[4].Success ? int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
            return (weeks * 7 * 1440) + (days * 1440) + (hours * 60) + mins;
        }

        public static string EscapeIcs(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text
                .Replace("\\", "\\\\")
                .Replace(";", "\\;")
                .Replace(",", "\\,")
                .Replace("\r\n", "\\n")
                .Replace("\n", "\\n")
                .Replace("\r", "\\n");
        }

        public static string UnescapeIcs(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length)
                {
                    char next = text[++i];
                    sb.Append(next switch
                    {
                        'n' or 'N' => "\r\n",
                        ';' => ";",
                        ',' => ",",
                        '\\' => "\\",
                        _ => "\\" + next
                    });
                }
                else
                {
                    sb.Append(text[i]);
                }
            }
            return sb.ToString();
        }
    }
}
