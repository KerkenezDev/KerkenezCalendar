using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace KerkenezCalendar.Models
{
    public class CalendarSyncStateFile
    {
        public int SchemaVersion { get; set; } = 1;
        public GoogleClientCredentials? ImportedGoogleClient { get; set; }
        public Dictionary<string, AccountSyncState> Accounts { get; set; } = new Dictionary<string, AccountSyncState>(StringComparer.OrdinalIgnoreCase);
    }

    public class GoogleClientCredentials
    {
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
        public string Source { get; set; } = "Imported";
    }

    public class AccountSyncState
    {
        public string AccountId { get; set; } = "";
        public string Provider { get; set; } = ""; // "Google", "MicrosoftGraph", "CalDAV"
        public string LinkedEmail { get; set; } = "";

        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public DateTime? AccessTokenExpiresUtc { get; set; }
        public DateTime? LastRefreshedUtc { get; set; }

        // CalDAV discovery & endpoint metadata
        public string? CalDavUrl { get; set; }
        public string? CalDavPrincipalUrl { get; set; }
        public string? CalDavHomeUrl { get; set; }

        public List<RemoteCalendarEntry> Calendars { get; set; } = new List<RemoteCalendarEntry>();
        public List<PendingRemoteDelete> PendingDeletes { get; set; } = new List<PendingRemoteDelete>();

        public DateTime? LastSyncUtc { get; set; }
        public string? LastSyncStatus { get; set; }
        public string? LastSyncError { get; set; }

        [JsonIgnore]
        public bool IsLinked
        {
            get
            {
                if (string.Equals(Provider, "Google", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Provider, "MicrosoftGraph", StringComparison.OrdinalIgnoreCase))
                {
                    return !string.IsNullOrWhiteSpace(RefreshToken);
                }

                if (string.Equals(Provider, "CalDAV", StringComparison.OrdinalIgnoreCase))
                {
                    return !string.IsNullOrWhiteSpace(CalDavUrl);
                }

                return false;
            }
        }
    }

    public class RemoteCalendarEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ColorHex { get; set; } = "#0078D7";
        public bool IsPrimary { get; set; }
        public bool IsReadOnly { get; set; }
        public bool SyncEnabled { get; set; } = true;
        public string? SyncToken { get; set; }
        public string? CTag { get; set; }
        public string? Href { get; set; }
    }

    public class PendingRemoteDelete
    {
        public string RemoteCalendarId { get; set; } = "";
        public string RemoteEventId { get; set; } = "";
        public string? RemoteHref { get; set; }
        public string Provider { get; set; } = "";
        public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;
    }
}
