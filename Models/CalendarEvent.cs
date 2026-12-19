using System;
using System.Text.Json.Serialization;

namespace KerkenezCalendar.Models
{
    public class CalendarEvent
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "New Event";
        public string Description { get; set; } = "";
        public string Location { get; set; } = "";
        public DateTime StartDate { get; set; } = DateTime.Today.AddHours(9);
        public DateTime EndDate { get; set; } = DateTime.Today.AddHours(10);
        public bool IsAllDay { get; set; } = false;

        /// <summary>
        /// Reminder offset in minutes before event start.
        /// -1 = None, 0 = At time of event, 5 = 5m before, 15 = 15m before, 60 = 1h before, 1440 = 1 day before.
        /// </summary>
        public int ReminderMinutesBefore { get; set; } = 15;

        public string? AccountId { get; set; }
        public string Category { get; set; } = "Work";
        public string ColorTag { get; set; } = "#0078D7";
        public string Recurrence { get; set; } = "None";
        public string? RecurrenceRule { get; set; }
        public DateTime? RecurrenceEnd { get; set; }
        public DateTime? NextOccurrence { get; set; }
        public string? MasterEventId { get; set; }
        public bool IsCompleted { get; set; } = false;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        // Cloud Sync Metadata (backward-compatible nullable/defaulted fields)
        public string? Provider { get; set; }
        public string? RemoteEventId { get; set; }
        public string? RemoteCalendarId { get; set; }
        public string? RemoteHref { get; set; }
        public string? RemoteETag { get; set; }
        public DateTime? LastSyncedUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        public string SyncStatus { get; set; } = "Local";
        public string? SyncError { get; set; }
        public bool IsReadOnly { get; set; } = false;

        [JsonIgnore]
        public bool IsRecurring => !string.IsNullOrEmpty(Recurrence) && !Recurrence.Equals("None", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsVirtualOccurrence => !string.IsNullOrEmpty(MasterEventId);

        [JsonIgnore]
        public DateTime? EffectiveReminderTime
        {
            get
            {
                if (ReminderMinutesBefore < 0) return null;
                // If this is a recurring master event with NextOccurrence set, use NextOccurrence
                DateTime eventStart = (IsRecurring && NextOccurrence.HasValue && !IsVirtualOccurrence)
                    ? NextOccurrence.Value
                    : StartDate;
                return eventStart.AddMinutes(-ReminderMinutesBefore);
            }
        }

        public CalendarEvent CloneOccurrence(DateTime occurrenceDate)
        {
            TimeSpan duration = EndDate - StartDate;
            DateTime newStart = occurrenceDate.Date.Add(StartDate.TimeOfDay);
            DateTime newEnd = newStart.Add(duration);

            return new CalendarEvent
            {
                Id = $"{Id}_occ_{occurrenceDate:yyyyMMdd}",
                MasterEventId = this.Id,
                Title = this.Title,
                Description = this.Description,
                Location = this.Location,
                StartDate = newStart,
                EndDate = newEnd,
                IsAllDay = this.IsAllDay,
                ReminderMinutesBefore = this.ReminderMinutesBefore,
                AccountId = this.AccountId,
                Category = this.Category,
                ColorTag = this.ColorTag,
                Recurrence = this.Recurrence,
                RecurrenceRule = this.RecurrenceRule,
                RecurrenceEnd = this.RecurrenceEnd,
                IsCompleted = this.IsCompleted,
                CreatedAt = this.CreatedAt,
                Provider = this.Provider,
                RemoteEventId = this.RemoteEventId,
                RemoteCalendarId = this.RemoteCalendarId,
                RemoteHref = this.RemoteHref,
                RemoteETag = this.RemoteETag,
                LastSyncedUtc = this.LastSyncedUtc,
                UpdatedAtUtc = this.UpdatedAtUtc,
                SyncStatus = this.SyncStatus,
                SyncError = this.SyncError,
                IsReadOnly = this.IsReadOnly
            };
        }

        public string GetTimeRangeDisplayText(bool use24Hour = false)
        {
            if (IsAllDay)
            {
                return "All Day";
            }
            return use24Hour
                ? $"{StartDate:HH:mm} - {EndDate:HH:mm}"
                : $"{StartDate:hh:mm tt} - {EndDate:hh:mm tt}";
        }

        public string GetReminderDisplayText()
        {
            return ReminderMinutesBefore switch
            {
                -1 => "None",
                0 => "At time of event",
                5 => "5 minutes before",
                10 => "10 minutes before",
                15 => "15 minutes before",
                30 => "30 minutes before",
                60 => "1 hour before",
                120 => "2 hours before",
                1440 => "1 day before",
                2880 => "2 days before",
                10080 => "1 week before",
                _ => $"{ReminderMinutesBefore} minutes before"
            };
        }

        public override string ToString()
        {
            return $"{Title} ({GetTimeRangeDisplayText()})";
        }
    }
}
