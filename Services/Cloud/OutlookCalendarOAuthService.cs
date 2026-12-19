using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services.Cloud
{
    public class OutlookCalendarTokenResult
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public int ExpiresIn { get; set; } = 3600;
        public string Email { get; set; } = "";
    }

    /// <summary>
    /// Microsoft Graph OAuth 2.0 helper strictly for Calendar sync (Calendars.ReadWrite).
    /// Tokens are stored exclusively in calendar_sync.dat so shared accounts.dat IMAP/SMTP tokens
    /// used by Kerkenez Mail are never overwritten or stripped.
    /// </summary>
    public static class OutlookCalendarOAuthService
    {
        public const string GraphScopes = "offline_access openid profile email https://graph.microsoft.com/Calendars.ReadWrite";

        private static readonly HttpClient HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> AccountRefreshLocks =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        public static async Task<(bool Success, string? ErrorMessage, OutlookCalendarTokenResult? Tokens)> SignInAsync(
            string? loginHintEmail,
            CancellationToken ct = default)
        {
            int port = GetRandomUnusedPort();
            string redirectUri = $"http://localhost:{port}/";

            using var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(redirectUri);
                listener.Start();
            }
            catch (Exception ex)
            {
                return (false, $"Could not start local callback listener: {ex.Message}", null);
            }

            string codeVerifier = GenerateRandomString(64);
            string codeChallenge = GenerateCodeChallenge(codeVerifier);
            string state = Guid.NewGuid().ToString("N");

            var queryParams = new Dictionary<string, string>
            {
                { "client_id", OutlookOAuthService.ClientId },
                { "response_type", "code" },
                { "redirect_uri", redirectUri },
                { "response_mode", "query" },
                { "scope", GraphScopes },
                { "state", state },
                { "code_challenge", codeChallenge },
                { "code_challenge_method", "S256" },
                { "prompt", "select_account" }
            };

            if (!string.IsNullOrWhiteSpace(loginHintEmail))
            {
                queryParams["login_hint"] = loginHintEmail.Trim();
            }

            string authUrl = OutlookOAuthService.AuthorizeEndpoint + "?" + string.Join("&",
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
                        return (false, "Microsoft Calendar sign-in was cancelled or timed out.", null);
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
                return (false, $"Microsoft Calendar listener error: {ex.Message}", null);
            }

            string? code = context.Request.QueryString["code"];
            string? returnedState = context.Request.QueryString["state"];
            string? error = context.Request.QueryString["error"];
            string? errorDescription = context.Request.QueryString["error_description"];

            await WriteBrowserResponseAsync(context, !string.IsNullOrEmpty(code) && string.IsNullOrEmpty(error), errorDescription ?? error);
            try { listener.Stop(); } catch { }

            if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
            {
                string detail = errorDescription ?? error ?? "No authorization code returned.";
                return (false, $"Microsoft Calendar Sign-In error: {detail}", null);
            }

            if (!string.Equals(state, returnedState, StringComparison.Ordinal))
            {
                return (false, "State parameter mismatch (CSRF protection).", null);
            }

            return await ExchangeCodeForTokensAsync(code, redirectUri, codeVerifier, ct);
        }

        private static async Task<(bool Success, string? ErrorMessage, OutlookCalendarTokenResult? Tokens)> ExchangeCodeForTokensAsync(
            string code,
            string redirectUri,
            string codeVerifier,
            CancellationToken ct)
        {
            try
            {
                var form = new Dictionary<string, string>
                {
                    { "client_id", OutlookOAuthService.ClientId },
                    { "grant_type", "authorization_code" },
                    { "code", code },
                    { "redirect_uri", redirectUri },
                    { "code_verifier", codeVerifier },
                    { "scope", GraphScopes }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, OutlookOAuthService.TokenEndpoint)
                {
                    Content = new FormUrlEncodedContent(form)
                };

                using var res = await HttpClient.SendAsync(req, ct);
                string json = await res.Content.ReadAsStringAsync(ct);

                if (!res.IsSuccessStatusCode)
                {
                    return (false, $"Microsoft Graph token exchange failed ({(int)res.StatusCode}): {json}", null);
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
                    email = await FetchEmailFromGraphAsync(accessToken, ct) ?? "";
                }

                return (true, null, new OutlookCalendarTokenResult
                {
                    AccessToken = accessToken,
                    RefreshToken = refreshToken,
                    ExpiresIn = expiresIn,
                    Email = email
                });
            }
            catch (Exception ex)
            {
                return (false, $"Microsoft Graph token exchange exception: {ex.Message}", null);
            }
        }

        public static async Task<string?> EnsureValidAccessTokenAsync(
            EmailAccount account,
            AccountSyncState state,
            CalendarSyncStore store,
            CancellationToken ct = default)
        {
            if (state == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(state.AccessToken) &&
                state.AccessTokenExpiresUtc.HasValue &&
                state.AccessTokenExpiresUtc.Value > DateTime.UtcNow.AddMinutes(5))
            {
                return state.AccessToken;
            }

            var gate = AccountRefreshLocks.GetOrAdd(state.AccountId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);

            try
            {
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

                // Candidate 1: dedicated Graph refresh token stored in calendar_sync.dat
                string? calendarRefreshToken = !string.IsNullOrWhiteSpace(latest?.RefreshToken)
                    ? latest.RefreshToken
                    : state.RefreshToken;

                // Candidate 2: existing Outlook OAuth refresh token from shared accounts.dat (read-only)
                string? sharedRefreshToken = !string.IsNullOrWhiteSpace(account.EncryptedRefreshToken)
                    ? AccountCryptoService.DecryptString(account.EncryptedRefreshToken)
                    : null;

                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(calendarRefreshToken)) candidates.Add(calendarRefreshToken);
                if (!string.IsNullOrWhiteSpace(sharedRefreshToken) &&
                    !string.Equals(sharedRefreshToken, calendarRefreshToken, StringComparison.Ordinal))
                {
                    candidates.Add(sharedRefreshToken);
                }

                if (candidates.Count == 0)
                {
                    return !string.IsNullOrWhiteSpace(state.AccessToken) ? state.AccessToken : null;
                }

                string? lastError = null;
                foreach (var refreshToken in candidates)
                {
                    var (ok, tokenResult, errorText) = await TryExchangeRefreshTokenAsync(refreshToken, ct);
                    if (ok && tokenResult != null)
                    {
                        state.Provider = "MicrosoftGraph";
                        state.LinkedEmail = string.IsNullOrWhiteSpace(state.LinkedEmail) ? account.Email : state.LinkedEmail;
                        state.AccessToken = tokenResult.AccessToken;
                        if (!string.IsNullOrWhiteSpace(tokenResult.RefreshToken))
                        {
                            state.RefreshToken = tokenResult.RefreshToken;
                        }
                        state.AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(tokenResult.ExpiresIn);
                        state.LastRefreshedUtc = DateTime.UtcNow;

                        store.UpdateAccountState(state.AccountId, existing =>
                        {
                            existing.AccountId = state.AccountId;
                            existing.Provider = "MicrosoftGraph";
                            existing.LinkedEmail = string.IsNullOrWhiteSpace(existing.LinkedEmail) ? account.Email : existing.LinkedEmail;
                            existing.AccessToken = state.AccessToken;
                            if (!string.IsNullOrWhiteSpace(state.RefreshToken))
                                existing.RefreshToken = state.RefreshToken;
                            existing.AccessTokenExpiresUtc = state.AccessTokenExpiresUtc;
                            existing.LastRefreshedUtc = state.LastRefreshedUtc;
                            return existing;
                        });

                        return tokenResult.AccessToken;
                    }

                    lastError = errorText;
                }

                if (RequiresInteractiveConsent(lastError))
                {
                    CalendarLogBus.Log($"[!] Microsoft Graph requires one-time user consent for Calendars.ReadWrite on {account.Email}: {lastError}");
                }
                else if (!string.IsNullOrWhiteSpace(lastError))
                {
                    CalendarLogBus.Log($"[!] Microsoft Graph token refresh failed for {account.Email}: {lastError}");
                }

                return null;
            }
            catch (Exception ex)
            {
                CalendarLogBus.Log($"[!] Microsoft Graph token refresh exception: {ex.Message}");
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private static async Task<(bool Success, OutlookCalendarTokenResult? Tokens, string? ErrorText)> TryExchangeRefreshTokenAsync(
            string refreshToken,
            CancellationToken ct)
        {
            var form = new Dictionary<string, string>
            {
                { "client_id", OutlookOAuthService.ClientId },
                { "grant_type", "refresh_token" },
                { "refresh_token", refreshToken },
                { "scope", GraphScopes }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, OutlookOAuthService.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form)
            };

            using var res = await HttpClient.SendAsync(req, ct);
            string json = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return (false, null, $"({(int)res.StatusCode}) {json}");
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return (true, new OutlookCalendarTokenResult
            {
                AccessToken = root.GetProperty("access_token").GetString() ?? "",
                RefreshToken = root.TryGetProperty("refresh_token", out var rt) ? (rt.GetString() ?? "") : "",
                ExpiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600
            }, null);
        }

        public static bool RequiresInteractiveConsent(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("AADSTS65001", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("consent_required", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("interaction_required", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsAzurePermissionError(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("AADSTS", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("consent", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("unauthorized_client", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("invalid_scope", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Calendars.ReadWrite", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase);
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
                var root = doc.RootElement;
                if (root.TryGetProperty("email", out var e) && !string.IsNullOrWhiteSpace(e.GetString())) return e.GetString();
                if (root.TryGetProperty("preferred_username", out var u) && !string.IsNullOrWhiteSpace(u.GetString())) return u.GetString();
                if (root.TryGetProperty("upn", out var upn) && !string.IsNullOrWhiteSpace(upn.GetString())) return upn.GetString();
            }
            catch { }
            return null;
        }

        private static async Task<string?> FetchEmailFromGraphAsync(string accessToken, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var res = await HttpClient.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) return null;

                string json = await res.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("mail", out var m) && !string.IsNullOrWhiteSpace(m.GetString())) return m.GetString();
                if (root.TryGetProperty("userPrincipalName", out var u) && !string.IsNullOrWhiteSpace(u.GetString())) return u.GetString();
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
<head><meta charset='utf-8'><title>Outlook Calendar Connected</title></head>
<body style='font-family:Segoe UI,sans-serif;text-align:center;padding:40px;background:#f5f7fa;'>
  <div style='max-width:440px;margin:auto;background:#fff;padding:32px;border-radius:10px;box-shadow:0 4px 16px rgba(0,0,0,0.08);'>
    <div style='font-size:44px;color:#28a745;margin-bottom:12px;'>&#10003;</div>
    <h2 style='color:#1a1f36;margin:0 0 10px;'>Outlook Calendar Connected</h2>
    <p style='color:#4f566b;font-size:14px;line-height:1.5;'>You have linked Outlook Calendar to <strong>Kerkenez Calendar</strong>. You can close this browser tab and return to the application.</p>
  </div>
</body>
</html>"
                    : $@"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'><title>Outlook Calendar Connection Failed</title></head>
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
