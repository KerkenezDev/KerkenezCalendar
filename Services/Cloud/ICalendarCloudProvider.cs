using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public interface ICalendarCloudProvider
    {
        string ProviderName { get; }

        Task<CloudTestResult> TestConnectionAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default);

        Task<List<RemoteCalendarEntry>> ListCalendarsAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default);

        Task<CloudPullResult> PullEventsAsync(
            EmailAccount account,
            AccountSyncState state,
            RemoteCalendarEntry calendar,
            CancellationToken ct = default);

        Task<CloudPushResult> PushCreateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default);

        Task<CloudPushResult> PushUpdateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default);

        Task<(bool Success, string? ErrorMessage)> PushDeleteAsync(
            EmailAccount account,
            AccountSyncState state,
            string remoteCalendarId,
            string remoteEventId,
            string? remoteHref,
            CancellationToken ct = default);
    }
}
