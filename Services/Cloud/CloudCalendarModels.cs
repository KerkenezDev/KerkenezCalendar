using System;
using System.Collections.Generic;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class CloudEventRecord
    {
        public string Provider { get; set; } = "";
        public string RemoteEventId { get; set; } = "";
        public string RemoteCalendarId { get; set; } = "";
        public string? RemoteHref { get; set; }
        public string? RemoteETag { get; set; }
        public string Title { get; set; } = "(No Title)";
        public string Description { get; set; } = "";
        public string Location { get; set; } = "";
        public DateTime StartDate { get; set; }
        public DateTime EndDate { get; set; }
        public bool IsAllDay { get; set; }
        public int ReminderMinutesBefore { get; set; } = -1;
        public string Recurrence { get; set; } = "None";
        public string? RecurrenceRule { get; set; }
        public DateTime? RecurrenceEnd { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
        public bool IsCancelled { get; set; }
        public bool IsReadOnly { get; set; }
        public string? ColorHex { get; set; }
    }

    public class CloudPullResult
    {
        public bool Success { get; set; } = true;
        public string? ErrorMessage { get; set; }
        public List<CloudEventRecord> Events { get; set; } = new List<CloudEventRecord>();
        public List<string> DeletedRemoteIds { get; set; } = new List<string>();
        public string? NextSyncToken { get; set; }
        public string? NextCTag { get; set; }
        public bool FullResyncPerformed { get; set; }
    }

    public class CloudPushResult
    {
        public bool Success { get; set; }
        public string? RemoteEventId { get; set; }
        public string? RemoteCalendarId { get; set; }
        public string? RemoteHref { get; set; }
        public string? RemoteETag { get; set; }
        public string? ErrorMessage { get; set; }
        public bool NotFoundRemotely { get; set; }
    }

    public class CloudTestResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public int CalendarCount { get; set; }
        public int EventCount { get; set; }
    }

    public class AccountSyncReport
    {
        public string AccountId { get; set; } = "";
        public string AccountName { get; set; } = "";
        public string Email { get; set; } = "";
        public string Provider { get; set; } = "";
        public bool Success { get; set; }
        public bool Skipped { get; set; }
        public int PulledCount { get; set; }
        public int CreatedRemoteCount { get; set; }
        public int UpdatedRemoteCount { get; set; }
        public int DeletedRemoteCount { get; set; }
        public int DeletedLocalCount { get; set; }
        public string Message { get; set; } = "";
        public string? ErrorMessage { get; set; }
    }

    public class SyncRunSummary
    {
        public List<AccountSyncReport> Reports { get; set; } = new List<AccountSyncReport>();
        public int SyncedAccounts => Reports.FindAll(r => r.Success && !r.Skipped).Count;
        public int FailedAccounts => Reports.FindAll(r => !r.Success && !r.Skipped).Count;
        public int LinkedAccountsCount => Reports.FindAll(r => !r.Skipped).Count;
        public int TotalPulled { get; set; }
        public int TotalPushed { get; set; }
        public int TotalDeleted { get; set; }
        public bool DataChanged { get; set; }
        public bool AlreadyRunning { get; set; }
    }
}
