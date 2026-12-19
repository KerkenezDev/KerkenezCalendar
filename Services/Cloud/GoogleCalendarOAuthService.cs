using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class GoogleTokenResult
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public int ExpiresIn { get; set; } = 3600;
        public string Email { get; set; } = "";
    }

    public static class GoogleCalendarOAuthService
    {
        public const string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
        public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
        public const string RevokeEndpoint = "https://oauth2.googleapis.com/revoke";
        public const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v3/userinfo";

        // Exact scopes matching https://kerkenez.dev/privacy
        public const string Scopes =
            "openid https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/calendar.calendarlist.readonly https://www.googleapis.com/auth/calendar.events";

        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> AccountRefreshLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        public static string LocalOAuthJsonPath => Path.Combine(CalendarConfigService.CalendarFolder, "google_oauth.json");

        public static GoogleClientCredentials? ResolveClientCredentials(CalendarSyncStore? store = null)
        {
            // 1. Encrypted imported client credentials inside calendar_sync.dat
            if (store != null)
            {
                var imported = store.GetImportedGoogleClient();
                if (imported != null) return imported;
            }

            // 2. Local google_oauth.json file in %APPDATA%\Kerkenez\calendar\
            try
            {
                if (File.Exists(LocalOAuthJsonPath))
                {
                    var fromFile = ParseClientCredentialsJson(File.ReadAllText(LocalOAuthJsonPath), "LocalFile");
                    if (fromFile != null) return fromFile;
                }
            }
            catch { }

            // 3. Environment variables
            string? envId = Environment.GetEnvironmentVariable("KERKENEZ_GOOGLE_CLIENT_ID");
            string? envSecret = Environment.GetEnvironmentVariable("KERKENEZ_GOOGLE_CLIENT_SECRET");
            if (!string.IsNullOrWhiteSpace(envId) && !string.IsNullOrWhiteSpace(envSecret))
            {
                return new GoogleClientCredentials
                {
                    ClientId = envId.Trim(),
                    ClientSecret = envSecret.Trim(),
                    Source = "Environment"
                };
            }

            // 4. Build-time MSBuild AssemblyMetadata attributes
            string? metaId = null;
            string? metaSecret = null;
            try
            {
                var attrs = typeof(GoogleCalendarOAuthService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
                foreach (var attr in attrs)
                {
                    if (string.Equals(attr.Key, "GoogleOAuthClientId", StringComparison.Ordinal))
                        metaId = attr.Value;
                    else if (string.Equals(attr.Key, "GoogleOAuthClientSecret", StringComparison.Ordinal))
                        metaSecret = attr.Value;
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(metaId) && !string.IsNullOrWhiteSpace(metaSecret))
            {
                return new GoogleClientCredentials
                {
                    ClientId = metaId.Trim(),
                    ClientSecret = metaSecret.Trim(),
                    Source = "BuildMetadata"
                };
            }

            return null;
        }

        public static bool HasClientCredentials(CalendarSyncStore? store = null)
        {
            return ResolveClientCredentials(store) != null;
        }

        public static GoogleClientCredentials? ParseClientCredentialsJson(string json, string source = "Imported")
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            JsonElement target = root;
            if (root.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.Object)
            {
                target = installed;
            }
            else if (root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
            {
                target = web;
            }

            string? clientId = target.TryGetProperty("client_id", out var cid) ? cid.GetString() : null;
            string? clientSecret = target.TryGetProperty("client_secret", out var csec) ? csec.GetString() : null;

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                return null;
            }

            return new GoogleClientCredentials
            {
                ClientId = clientId.Trim(),
                ClientSecret = clientSecret.Trim(),
                Source = source
            };
        }

        public static (bool Success, string? ErrorMessage) ImportClientSecretFile(string filePath, CalendarSyncStore store)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    return (false, "Selected JSON file was not found.");
                }

                string json = File.ReadAllText(filePath);
                var creds = ParseClientCredentialsJson(json, "Imported");
                if (creds == null)
                {
                    return (false, "The selected JSON file does not contain valid Google OAuth client_id and client_secret fields.");
                }

                store.SaveImportedGoogleClient(creds.ClientId, creds.ClientSecret, "Imported");
                CalendarLogBus.Log("[✓] Google OAuth desktop client credentials imported and encrypted into calendar_sync.dat");
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, $"Failed to import Google OAuth JSON: {ex.Message}");
            }
        }

        public static async Task<(bool Success, string? ErrorMessage, GoogleTokenResult? Tokens)> SignInAsync(
            string? loginHintEmail,
            CalendarSyncStore store,
            CancellationToken ct = default)
        {
            var creds = ResolveClientCredentials(store);
            if (creds == null)
            {
                return (false, "Google OAuth client credentials are not configured in this build.", null);
            }

            int port = GetRandomUnusedPort();
            string redirectUri = $"http://127.0.0.1:{port}/";

            using var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(redirectUri);
                listener.Start();
            }
            catch (Exception ex)
            {
                return (false, $"Could not start local OAuth callback listener: {ex.Message}", null);
            }

            string codeVerifier = GenerateRandomString(64);
            string codeChallenge = GenerateCodeChallenge(codeVerifier);
            string state = Guid.NewGuid().ToString("N");

            var queryParams = new Dictionary<string, string>
            {
                { "client_id", creds.ClientId },
                { "redirect_uri", redirectUri },
                { "response_type", "code" },
                { "scope", Scopes },
                { "state", state },
                { "code_challenge", codeChallenge },
                { "code_challenge_method", "S256" },
                { "access_type", "offline" },
                { "prompt", "consent select_account" }
            };

            if (!string.IsNullOrWhiteSpace(loginHintEmail))
            {
                queryParams["login_hint"] = loginHintEmail.Trim();
            }

            string authUrl = AuthorizeEndpoint + "?" + string.Join("&",
                queryParams.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));

            try
            {
                Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                try { listener.Stop(); } catch { }
                return (false, $"Failed to launch system browser: {ex.Message}", null);
            }

            HttpListenerContext context;
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

                while (true)
                {
                    var getContextTask = listener.GetContextAsync();
                    var completed = await Task.WhenAny(getContextTask, Task.Delay(Timeout.Infinite, linkedCts.Token));
                    if (completed != getContextTask)
                    {
                        try { listener.Stop(); } catch { }
                        return (false, "Google sign-in was cancelled or timed out waiting for browser completion.", null);
                    }

                    context = await getContextTask;

                    // Ignore stray favicon requests from browsers and keep waiting for the OAuth callback
                    if (string.Equals(context.Request.Url?.AbsolutePath, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            context.Response.StatusCode = 204;
                            context.Response.Close();
                        }
                        catch { }
                        continue;
                    }

                    break;
                }
            }
            catch (Exception ex)
            {
                try { listener.Stop(); } catch { }
                return (false, $"Google sign-in listener error: {ex.Message}", null);
            }

            string? code = context.Request.QueryString["code"];
            string? returnedState = context.Request.QueryString["state"];
            string? error = context.Request.QueryString["error"];
            string? errorDescription = context.Request.QueryString["error_description"];

            await WriteBrowserResponseAsync(context, !string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error), errorDescription ?? error);
            try { listener.Stop(); } catch { }

            if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
            {
                return (false, $"Google Sign-In error: {errorDescription ?? error ?? "No authorization code returned."}", null);
            }

            if (!string.Equals(state, returnedState, StringComparison.Ordinal))
            {
                return (false, "State parameter mismatch (CSRF protection).", null);
            }

            return await ExchangeCodeForTokensAsync(creds, code, redirectUri, codeVerifier, ct);
        }

        private static async Task<(bool Success, string? ErrorMessage, GoogleTokenResult? Tokens)> ExchangeCodeForTokensAsync(
            GoogleClientCredentials creds,
            string code,
            string redirectUri,
            string codeVerifier,
            CancellationToken ct)
        {
            try
            {
                var form = new Dictionary<string, string>
                {
                    { "client_id", creds.ClientId },
                    { "client_secret", creds.ClientSecret },
                    { "code", code },
                    { "code_verifier", codeVerifier },
                    { "redirect_uri", redirectUri },
                    { "grant_type", "authorization_code" }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
                {
                    Content = new FormUrlEncodedContent(form)
                };

                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                {
                    return (false, $"Google token exchange failed ({(int)res.StatusCode}): {json}", null);
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                string accessToken = root.GetProperty("access_token").GetString() ?? "";
                string refreshToken = root.TryGetProperty("refresh_token", out var rt) ? (rt.GetString() ?? "") : "";
                int expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
                string idToken = root.TryGetProperty("id_token", out var idt) ? (idt.GetString() ?? "") : "";

                string email = ExtractEmailFromIdToken(idToken) ?? "";
                if (string.IsNullOrWhiteSpace(email))
                {
                    email = await FetchUserEmailAsync(accessToken, ct) ?? "";
                }

                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    return (false, "Google did not return a refresh token. Please remove Kerkenez Calendar from your Google Account permissions and try again.", null);
                }

                return (true, null, new GoogleTokenResult
                {
                    AccessToken = accessToken,
                    RefreshToken = refreshToken,
                    ExpiresIn = expiresIn,
                    Email = email
                });
            }
            catch (Exception ex)
            {
                return (false, $"Google token exchange exception: {ex.Message}", null);
            }
        }

        public static async Task<string?> EnsureValidAccessTokenAsync(
            AccountSyncState state,
            CalendarSyncStore store,
            CancellationToken ct = default)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.RefreshToken))
            {
                return !string.IsNullOrWhiteSpace(state?.AccessToken) ? state.AccessToken : null;
            }

            if (!string.IsNullOrWhiteSpace(state.AccessToken) &&
                state.AccessTokenExpiresUtc.HasValue &&
                state.AccessTokenExpiresUtc.Value > DateTime.UtcNow.AddMinutes(5))
            {
                return state.AccessToken;
            }

            var creds = ResolveClientCredentials(store);
            if (creds == null)
            {
                CalendarLogBus.Log("[!] Google OAuth client credentials missing; cannot refresh access token.");
                return null;
            }

            var gate = AccountRefreshLocks.GetOrAdd(state.AccountId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);

            try
            {
                // Re-check persisted state in case another caller refreshed it
                var latest = store.GetAccountState(state.AccountId);
                if (latest != null &&
                    !string.IsNullOrWhiteSpace(latest.AccessToken) &&
                    latest.AccessTokenExpiresUtc.HasValue &&
                    latest.AccessTokenExpiresUtc.Value > DateTime.UtcNow.AddMinutes(5))
                {
                    state.AccessToken = latest.AccessToken;
                    state.AccessTokenExpiresUtc = latest.AccessTokenExpiresUtc;
                    state.LastRefreshedUtc = latest.LastRefreshedUtc;
                    return state.AccessToken;
                }

                string refreshToken = !string.IsNullOrWhiteSpace(latest?.RefreshToken)
                    ? latest.RefreshToken
                    : state.RefreshToken;

                var form = new Dictionary<string, string>
                {
                    { "client_id", creds.ClientId },
                    { "client_secret", creds.ClientSecret },
                    { "refresh_token", refreshToken },
                    { "grant_type", "refresh_token" }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
                {
                    Content = new FormUrlEncodedContent(form)
                };

                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                {
                    CalendarLogBus.Log($"[!] Google token refresh failed for {state.LinkedEmail} ({(int)res.StatusCode}): {json}");
                    return null;
                }

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string newAccessToken = root.GetProperty("access_token").GetString() ?? "";
                int expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600;
                string? newRefreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;

                state.AccessToken = newAccessToken;
                if (!string.IsNullOrWhiteSpace(newRefreshToken))
                {
                    state.RefreshToken = newRefreshToken;
                }
                state.AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn);
                state.LastRefreshedUtc = DateTime.UtcNow;

                store.UpdateAccountState(state.AccountId, existing =>
                {
                    existing.AccountId = state.AccountId;
                    existing.Provider = "Google";
                    existing.AccessToken = state.AccessToken;
                    if (!string.IsNullOrWhiteSpace(state.RefreshToken))
                        existing.RefreshToken = state.RefreshToken;
                    existing.AccessTokenExpiresUtc = state.AccessTokenExpiresUtc;
                    existing.LastRefreshedUtc = state.LastRefreshedUtc;
                    return existing;
                });

                return newAccessToken;
            }
            catch (Exception ex)
            {
                CalendarLogBus.Log($"[!] Google token refresh exception for {state.LinkedEmail}: {ex.Message}");
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        public static async Task RevokeTokenAsync(string token, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(token)) return;
            try
            {
                var form = new Dictionary<string, string> { { "token", token } };
                using var req = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint)
                {
                    Content = new FormUrlEncodedContent(form)
                };
                using var _ = await HttpClient.SendAsync(req, ct);
            }
            catch { }
        }

        private static string? ExtractEmailFromIdToken(string idToken)
        {
            if (string.IsNullOrWhiteSpace(idToken)) return null;
            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }

                byte[] bytes = Convert.FromBase64String(payload);
                using var doc = JsonDocument.Parse(bytes);
                if (doc.RootElement.TryGetProperty("email", out var el))
                {
                    return el.GetString();
                }
            }
            catch { }
            return null;
        }

        private static async Task<string?> FetchUserEmailAsync(string accessToken, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var res = await HttpClient.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) return null;

                string json = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("email", out var el))
                {
                    return el.GetString();
                }
            }
            catch { }
            return null;
        }

        private static async Task WriteBrowserResponseAsync(HttpListenerContext context, bool success, string? error)
        {
            try
            {
                string html = success
                    ? @"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'><title>Google Calendar Connected</title></head>
<body style='font-family:Segoe UI,sans-serif;text-align:center;padding:40px;background:#f5f7fa;'>
  <div style='max-width:440px;margin:auto;background:#fff;padding:32px;border-radius:10px;box-shadow:0 4px 16px rgba(0,0,0,0.08);'>
    <div style='font-size:44px;color:#28a745;margin-bottom:12px;'>&#10003;</div>
    <h2 style='color:#1a1f36;margin:0 0 10px;'>Google Calendar Connected</h2>
    <p style='color:#4f566b;font-size:14px;line-height:1.5;'>You have linked Google Calendar to <strong>Kerkenez Calendar</strong>. You can close this browser tab and return to the application.</p>
  </div>
</body>
</html>"
                    : $@"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'><title>Google Calendar Connection Failed</title></head>
<body style='font-family:Segoe UI,sans-serif;text-align:center;padding:40px;background:#f5f7fa;'>
  <div style='max-width:440px;margin:auto;background:#fff;padding:32px;border-radius:10px;box-shadow:0 4px 16px rgba(0,0,0,0.08);'>
    <div style='font-size:44px;color:#d9534f;margin-bottom:12px;'>&#10005;</div>
    <h2 style='color:#1a1f36;margin:0 0 10px;'>Connection Failed</h2>
    <p style='color:#4f566b;font-size:14px;line-height:1.5;'>{WebUtility.HtmlEncode(error ?? "Unknown authorization error.")}</p>
  </div>
</body>
</html>";

                byte[] buffer = Encoding.UTF8.GetBytes(html);
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = buffer.Length;
                await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
                context.Response.OutputStream.Close();
            }
            catch { }
        }

        private static int GetRandomUnusedPort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        private static string GenerateRandomString(int length)
        {
            byte[] bytes = new byte[length];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=')
                .Substring(0, length);
        }

        private static string GenerateCodeChallenge(string verifier)
        {
            byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
            return Convert.ToBase64String(hash)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');
        }
    }
}
