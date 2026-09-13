using System;
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Smtp;
using MailKit.Security;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services
{
    public class SmtpService
    {
        public async Task<(bool Success, string Message)> TestSmtpConnectionAsync(
            EmailAccount account,
            CancellationToken ct = default)
        {
            using var client = new SmtpClient();
            try
            {
                client.Timeout = 12000;
                string host = account.GetEffectiveSmtpHost();
                int port = account.GetEffectiveSmtpPort();
                var sslOption = port == 465 || account.SmtpUseSsl 
                    ? SecureSocketOptions.SslOnConnect 
                    : SecureSocketOptions.StartTlsWhenAvailable;

                await client.ConnectAsync(host, port, sslOption, ct);
                await OutlookOAuthService.AuthenticateMailServiceAsync(client, account, ct: ct);
                await client.DisconnectAsync(true, ct);

                return (true, $"SMTP Connected & Authenticated successfully ({host}:{port}).");
            }
            catch (Exception ex)
            {
                return (false, $"SMTP Connection Failed: {ex.Message}");
            }
        }
    }
}
