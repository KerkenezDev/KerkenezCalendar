using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class CalDavCalendarProvider : ICalendarCloudProvider
    {
        private static readonly XNamespace DavNs = "DAV:";
        private static readonly XNamespace CalDavNs = "urn:ietf:params:xml:ns:caldav";
        private static readonly XNamespace AppleNs = "http://apple.com/ns/ical/";
        private static readonly XNamespace CsNs = "http://calendarserver.org/ns/";

        private static readonly HttpClient HttpClient = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        public string ProviderName => "CalDAV";

        public static string ResolveDefaultCalDavUrl(EmailAccount account, AccountSyncState? state = null)
        {
            if (!string.IsNullOrWhiteSpace(state?.CalDavUrl))
            {
                return state.CalDavUrl!.Trim();
            }

            string host = (account.Host ?? "").Trim().ToLowerInvariant();
            string email = (account.Email ?? "").Trim().ToLowerInvariant();

            if (host.Contains("mail.me.com") || host.Contains("icloud") || email.EndsWith("@icloud.com") || email.EndsWith("@me.com"))
            {
                return "https://caldav.icloud.com/";
            }
            if (host.Contains("yahoo") || email.EndsWith("@yahoo.com"))
            {
                return "https://caldav.calendar.yahoo.com/";
            }

            if (!string.IsNullOrWhiteSpace(host))
            {
                string cleanHost = host.StartsWith("imap.") ? host.Substring(5) : host;
                return $"https://{cleanHost}/.well-known/caldav";
            }

            return "";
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
                    Message = $"Connected to CalDAV ({calendars.Count} calendar(s), {totalEvents} event(s) on '{primary?.Name ?? "default"}')."
                };
            }
            catch (Exception ex)
            {
                return new CloudTestResult
                {
                    Success = false,
                    Message = $"CalDAV test failed: {ex.Message}"
                };
            }
        }

        public async Task<List<RemoteCalendarEntry>> ListCalendarsAsync(
            EmailAccount account,
            AccountSyncState state,
            CancellationToken ct = default)
        {
            string startUrl = ResolveDefaultCalDavUrl(account, state);
            if (string.IsNullOrWhiteSpace(startUrl))
            {
                throw new InvalidOperationException("CalDAV server URL is not configured.");
            }
            state.CalDavUrl = startUrl;

            // Step 1: Discover current-user-principal
            string principalUrl = state.CalDavPrincipalUrl ?? "";
            if (string.IsNullOrWhiteSpace(principalUrl))
            {
                const string principalBody =
                    @"<?xml version=""1.0"" encoding=""utf-8""?>
<d:propfind xmlns:d=""DAV:"">
  <d:prop><d:current-user-principal/></d:prop>
</d:propfind>";
                var (respUri, xml) = await SendDavXmlAsync(new HttpMethod("PROPFIND"), startUrl, "0", principalBody, account, ct);
                principalUrl = ExtractHref(xml, DavNs + "current-user-principal", respUri) ?? startUrl;
                state.CalDavPrincipalUrl = principalUrl;
            }

            // Step 2: Discover calendar-home-set
            string homeUrl = state.CalDavHomeUrl ?? "";
            if (string.IsNullOrWhiteSpace(homeUrl))
            {
                const string homeBody =
                    @"<?xml version=""1.0"" encoding=""utf-8""?>
<d:propfind xmlns:d=""DAV:"" xmlns:c=""urn:ietf:params:xml:ns:caldav"">
  <d:prop><c:calendar-home-set/></d:prop>
</d:propfind>";
                var (respUri, xml) = await SendDavXmlAsync(new HttpMethod("PROPFIND"), principalUrl, "0", homeBody, account, ct);
                homeUrl = ExtractHref(xml, CalDavNs + "calendar-home-set", respUri) ?? principalUrl;
                state.CalDavHomeUrl = homeUrl;
            }

            // Step 3: List calendar collections
            const string listBody =
                @"<?xml version=""1.0"" encoding=""utf-8""?>
<d:propfind xmlns:d=""DAV:"" xmlns:c=""urn:ietf:params:xml:ns:caldav"" xmlns:cs=""http://calendarserver.org/ns/"" xmlns:a=""http://apple.com/ns/ical/"">
  <d:prop>
    <d:resourcetype/>
    <d:displayname/>
    <cs:getctag/>
    <a:calendar-color/>
    <c:supported-calendar-component-set/>
  </d:prop>
</d:propfind>";

            var (homeRespUri, listXml) = await SendDavXmlAsync(new HttpMethod("PROPFIND"), homeUrl, "1", listBody, account, ct);
            var existingById = (state.Calendars ?? new List<RemoteCalendarEntry>())
                .ToDictionary(c => c.Id, StringComparer.Ordinal);

            var results = new List<RemoteCalendarEntry>();
            foreach (var resp in listXml.Descendants(DavNs + "response"))
            {
                string? href = resp.Element(DavNs + "href")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(href)) continue;

                var prop = resp.Elements(DavNs + "propstat")
                    .FirstOrDefault(ps => (ps.Element(DavNs + "status")?.Value ?? "").Contains("200"))
                    ?.Element(DavNs + "prop");
                if (prop == null) continue;

                var resourceType = prop.Element(DavNs + "resourcetype");
                bool isCalendar = resourceType?.Element(CalDavNs + "calendar") != null;
                if (!isCalendar) continue;

                // Ensure VEVENT is supported (or unspecified)
                var compSet = prop.Element(CalDavNs + "supported-calendar-component-set");
                if (compSet != null)
                {
                    var comps = compSet.Elements(CalDavNs + "comp")
                        .Select(c => c.Attribute("name")?.Value?.ToUpperInvariant())
                        .ToList();
                    if (comps.Count > 0 && !comps.Contains("VEVENT"))
                        continue;
                }

                string absUrl = ResolveUri(homeRespUri, href);
                string name = prop.Element(DavNs + "displayname")?.Value?.Trim() ?? absUrl;
                string? ctag = prop.Element(CsNs + "getctag")?.Value?.Trim();
                string color = NormalizeColor(prop.Element(AppleNs + "calendar-color")?.Value?.Trim());

                existingById.TryGetValue(absUrl, out var prev);

                results.Add(new RemoteCalendarEntry
                {
                    Id = absUrl,
                    Href = absUrl,
                    Name = name,
                    ColorHex = color,
                    IsPrimary = results.Count == 0,
                    IsReadOnly = false,
                    SyncEnabled = prev?.SyncEnabled ?? true,
                    SyncToken = prev?.SyncToken,
                    CTag = ctag ?? prev?.CTag
                });
            }

            return results;
        }

        public async Task<CloudPullResult> PullEventsAsync(
            EmailAccount account,
            AccountSyncState state,
            RemoteCalendarEntry calendar,
            CancellationToken ct = default)
        {
            string targetUrl = !string.IsNullOrWhiteSpace(calendar.Href) ? calendar.Href! : calendar.Id;
            if (string.IsNullOrWhiteSpace(targetUrl))
            {
                return new CloudPullResult { Success = false, ErrorMessage = "CalDAV calendar URL is empty." };
            }

            try
            {
                const string reportBody =
                    @"<?xml version=""1.0"" encoding=""utf-8""?>
<c:calendar-query xmlns:d=""DAV:"" xmlns:c=""urn:ietf:params:xml:ns:caldav"">
  <d:prop>
    <d:getetag/>
    <c:calendar-data/>
  </d:prop>
  <c:filter>
    <c:comp-filter name=""VCALENDAR"">
      <c:comp-filter name=""VEVENT""/>
    </c:comp-filter>
  </c:filter>
</c:calendar-query>";

                var (respUri, xml) = await SendDavXmlAsync(new HttpMethod("REPORT"), targetUrl, "1", reportBody, account, ct);

                var result = new CloudPullResult
                {
                    Success = true,
                    FullResyncPerformed = true,
                    NextCTag = calendar.CTag
                };

                foreach (var resp in xml.Descendants(DavNs + "response"))
                {
                    string? href = resp.Element(DavNs + "href")?.Value?.Trim();
                    string? absHref = !string.IsNullOrWhiteSpace(href) ? ResolveUri(respUri, href) : null;

                    var prop = resp.Elements(DavNs + "propstat")
                        .FirstOrDefault(ps => (ps.Element(DavNs + "status")?.Value ?? "").Contains("200"))
                        ?.Element(DavNs + "prop");
                    if (prop == null) continue;

                    string? etag = prop.Element(DavNs + "getetag")?.Value?.Trim();
                    string? icsData = prop.Element(CalDavNs + "calendar-data")?.Value;
                    if (string.IsNullOrWhiteSpace(icsData)) continue;

                    var records = IcsEventCodec.ParseCalendarData(icsData, calendar.Id, absHref, etag, calendar.ColorHex, calendar.IsReadOnly);
                    foreach (var rec in records)
                    {
                        if (rec.IsCancelled)
                            result.DeletedRemoteIds.Add(rec.RemoteEventId);
                        else
                            result.Events.Add(rec);
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                return new CloudPullResult
                {
                    Success = false,
                    ErrorMessage = $"CalDAV pull failed: {ex.Message}"
                };
            }
        }

        public async Task<CloudPushResult> PushCreateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default)
        {
            var cal = state.Calendars.FirstOrDefault(c => c.Id == ev.RemoteCalendarId)
                      ?? state.Calendars.FirstOrDefault(c => c.IsPrimary)
                      ?? state.Calendars.FirstOrDefault();

            if (cal == null)
            {
                return new CloudPushResult { Success = false, ErrorMessage = "No CalDAV calendar available for upload." };
            }

            string calHref = cal.Href ?? cal.Id;
            if (!calHref.EndsWith("/")) calHref += "/";

            string uid = !string.IsNullOrWhiteSpace(ev.RemoteEventId) ? ev.RemoteEventId! : $"{ev.Id}@kerkenez.local";
            string eventHref = calHref + Uri.EscapeDataString(uid) + ".ics";
            string ics = IcsEventCodec.SerializeEvent(ev, uid);

            using var res = await SendDavRawAsync(HttpMethod.Put, eventHref, null, ics, "text/calendar; charset=utf-8", account, ct);
            if (!res.IsSuccessStatusCode)
            {
                string body = await res.Content.ReadAsStringAsync(ct);
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"CalDAV PUT create failed ({(int)res.StatusCode}): {body}"
                };
            }

            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = cal.Id,
                RemoteEventId = uid,
                RemoteHref = eventHref,
                RemoteETag = res.Headers.ETag?.Tag
            };
        }

        public async Task<CloudPushResult> PushUpdateAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarEvent ev,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(ev.RemoteHref) && string.IsNullOrWhiteSpace(ev.RemoteEventId))
            {
                return await PushCreateAsync(account, state, ev, ct);
            }

            string eventHref = ev.RemoteHref ?? "";
            if (string.IsNullOrWhiteSpace(eventHref))
            {
                string calHref = ev.RemoteCalendarId ?? state.Calendars.FirstOrDefault()?.Href ?? "";
                if (!calHref.EndsWith("/")) calHref += "/";
                eventHref = calHref + Uri.EscapeDataString(ev.RemoteEventId!) + ".ics";
            }

            string ics = IcsEventCodec.SerializeEvent(ev, ev.RemoteEventId);
            using var res = await SendDavRawAsync(HttpMethod.Put, eventHref, null, ics, "text/calendar; charset=utf-8", account, ct);

            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                return new CloudPushResult { Success = false, NotFoundRemotely = true, ErrorMessage = "Event not found on CalDAV server." };
            }

            if (!res.IsSuccessStatusCode)
            {
                string body = await res.Content.ReadAsStringAsync(ct);
                return new CloudPushResult
                {
                    Success = false,
                    ErrorMessage = $"CalDAV PUT update failed ({(int)res.StatusCode}): {body}"
                };
            }

            return new CloudPushResult
            {
                Success = true,
                RemoteCalendarId = ev.RemoteCalendarId,
                RemoteEventId = ev.RemoteEventId,
                RemoteHref = eventHref,
                RemoteETag = res.Headers.ETag?.Tag ?? ev.RemoteETag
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
            string target = remoteHref ?? "";
            if (string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(remoteCalendarId) && !string.IsNullOrWhiteSpace(remoteEventId))
            {
                string calHref = remoteCalendarId.EndsWith("/") ? remoteCalendarId : remoteCalendarId + "/";
                target = calHref + Uri.EscapeDataString(remoteEventId) + ".ics";
            }
            if (string.IsNullOrWhiteSpace(target)) return (true, null);

            using var res = await SendDavRawAsync(HttpMethod.Delete, target, null, null, null, account, ct);
            if (res.IsSuccessStatusCode || res.StatusCode == HttpStatusCode.NotFound || res.StatusCode == HttpStatusCode.Gone)
            {
                return (true, null);
            }

            string body = await res.Content.ReadAsStringAsync(ct);
            return (false, $"CalDAV DELETE failed ({(int)res.StatusCode}): {body}");
        }

        private static async Task<(Uri ResponseUri, XDocument Xml)> SendDavXmlAsync(
            HttpMethod method,
            string url,
            string depth,
            string xmlBody,
            EmailAccount account,
            CancellationToken ct)
        {
            using var res = await SendDavRawAsync(method, url, depth, xmlBody, "application/xml; charset=utf-8", account, ct);
            string body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode && (int)res.StatusCode != 207)
            {
                throw new HttpRequestException($"CalDAV {method} {url} failed ({(int)res.StatusCode}): {body}");
            }

            using var sr = new StringReader(body);
            using var xr = XmlReader.Create(sr, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            return (res.RequestMessage?.RequestUri ?? new Uri(url), XDocument.Load(xr));
        }

        private static async Task<HttpResponseMessage> SendDavRawAsync(
            HttpMethod method,
            string url,
            string? depth,
            string? body,
            string? contentType,
            EmailAccount account,
            CancellationToken ct)
        {
            var initialUri = new Uri(url);
            string currentUrl = url;
            string basicToken = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.Email}:{account.AppPassword}"));

            for (int redirects = 0; redirects < 5; redirects++)
            {
                using var req = new HttpRequestMessage(method, currentUrl);
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicToken);
                req.Headers.UserAgent.ParseAdd("KerkenezCalendar/0.6");
                if (!string.IsNullOrWhiteSpace(depth))
                {
                    req.Headers.TryAddWithoutValidation("Depth", depth);
                }
                if (body != null && contentType != null)
                {
                    req.Content = new StringContent(body, Encoding.UTF8);
                    req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                }

                var res = await HttpClient.SendAsync(req, ct);
                int status = (int)res.StatusCode;
                if ((status == 301 || status == 302 || status == 303 || status == 307 || status == 308) &&
                    res.Headers.Location != null)
                {
                    Uri next = res.Headers.Location.IsAbsoluteUri
                        ? res.Headers.Location
                        : new Uri(new Uri(currentUrl), res.Headers.Location);
                    res.Dispose();

                    if (initialUri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    {
                        throw new HttpRequestException("Refusing insecure HTTP redirect for CalDAV.");
                    }
                    if (!IsSafeCredentialRedirect(initialUri, next))
                    {
                        throw new HttpRequestException("Refusing cross-domain CalDAV redirect with credentials.");
                    }

                    currentUrl = next.ToString();
                    continue;
                }

                return res;
            }

            throw new HttpRequestException($"Too many CalDAV redirects starting from {url}");
        }

        private static bool IsSafeCredentialRedirect(Uri origin, Uri target)
        {
            if (string.Equals(origin.Host, target.Host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string[] originParts = origin.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            string[] targetParts = target.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (originParts.Length >= 2 && targetParts.Length >= 2)
            {
                string originParent = $"{originParts[^2]}.{originParts[^1]}";
                string targetParent = $"{targetParts[^2]}.{targetParts[^1]}";
                return string.Equals(originParent, targetParent, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static string? ExtractHref(XDocument doc, XName propertyName, Uri baseUri)
        {
            var hrefVal = doc.Descendants(propertyName)
                .Select(el => el.Element(DavNs + "href")?.Value?.Trim())
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            return string.IsNullOrWhiteSpace(hrefVal) ? null : ResolveUri(baseUri, hrefVal);
        }

        private static string ResolveUri(Uri baseUri, string href)
        {
            if (Uri.TryCreate(href, UriKind.Absolute, out var abs)) return abs.ToString();
            return new Uri(baseUri, href).ToString();
        }

        private static string NormalizeColor(string? color)
        {
            if (string.IsNullOrWhiteSpace(color)) return "#0078D7";
            string c = color.Trim();
            if (c.StartsWith("#") && c.Length == 9) return c.Substring(0, 7); // Strip alpha from #RRGGBBAA
            if (c.StartsWith("#") && c.Length == 7) return c;
            return "#0078D7";
        }
    }
}
