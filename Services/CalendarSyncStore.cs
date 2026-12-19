using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services
{
    /// <summary>
    /// Manages %APPDATA%\Kerkenez\calendar\calendar_sync.dat using authenticated
    /// AES-256-GCM envelope encryption with a fresh 256-bit DEK wrapped via
    /// Windows DPAPI (CurrentUser scope). Never modifies shared accounts.dat.
    /// </summary>
    public class CalendarSyncStore
    {
        public const string SyncStoreMutexName = @"Global\KerkenezCalendar_SyncStore_Mutex";

        private static readonly byte[] HeaderAad = Encoding.ASCII.GetBytes("KCALSYNC\x01"); // 9 bytes
        private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("Kerkenez.CalendarSync.EnvelopeKey.v1");
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int DekSize = 32;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _filePath;
        private readonly object _lock = new object();
        private CalendarSyncStateFile _state = new CalendarSyncStateFile();

        public string FilePath => _filePath;

        public CalendarSyncStore(string? customFilePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(customFilePath)
                ? Path.Combine(CalendarConfigService.CalendarFolder, "calendar_sync.dat")
                : customFilePath;
            Reload();
        }

        public static bool IsGmailAccount(EmailAccount account)
        {
            if (account == null) return false;
            if (!string.IsNullOrWhiteSpace(account.Host) &&
                account.Host.Contains("gmail", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(account.Email))
            {
                string email = account.Email.Trim();
                if (email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) ||
                    email.EndsWith("@googlemail.com", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsOutlookAccount(EmailAccount account)
        {
            if (account == null) return false;
            if (account.IsOutlookOAuth) return true;
            if (!string.IsNullOrWhiteSpace(account.Host) &&
                (account.Host.Contains("office365", StringComparison.OrdinalIgnoreCase) ||
                 account.Host.Contains("outlook", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(account.Email))
            {
                string email = account.Email.Trim();
                if (email.EndsWith("@outlook.com", StringComparison.OrdinalIgnoreCase) ||
                    email.EndsWith("@hotmail.com", StringComparison.OrdinalIgnoreCase) ||
                    email.EndsWith("@live.com", StringComparison.OrdinalIgnoreCase) ||
                    email.EndsWith("@msn.com", StringComparison.OrdinalIgnoreCase) ||
                    email.Contains("@outlook.", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static bool IsCalDavCandidate(EmailAccount account)
        {
            if (account == null) return false;
            return !IsGmailAccount(account) && !IsOutlookAccount(account);
        }

        public static string GetExpectedProvider(EmailAccount account)
        {
            if (IsGmailAccount(account)) return "Google";
            if (IsOutlookAccount(account)) return "MicrosoftGraph";
            return "CalDAV";
        }

        public void Reload()
        {
            lock (_lock)
            {
                _state = LoadInternal();
            }
        }

        public bool HasLinkedGoogleCalendar(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lock)
            {
                if (_state.Accounts.TryGetValue(accountId, out var accState))
                {
                    return string.Equals(accState.Provider, "Google", StringComparison.OrdinalIgnoreCase) && accState.IsLinked;
                }
                return false;
            }
        }

        public bool HasLinkedCalendar(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lock)
            {
                return _state.Accounts.TryGetValue(accountId, out var accState) && accState.IsLinked;
            }
        }

        public AccountSyncState? GetAccountState(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            lock (_lock)
            {
                if (_state.Accounts.TryGetValue(accountId, out var state))
                {
                    return CloneState(state);
                }
                return null;
            }
        }

        public List<AccountSyncState> GetAllAccountStates()
        {
            lock (_lock)
            {
                return _state.Accounts.Values.Select(CloneState).ToList();
            }
        }

        public void SaveAccountState(AccountSyncState state)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.AccountId)) return;
            lock (_lock)
            {
                _state = LoadInternal();
                _state.Accounts[state.AccountId] = CloneState(state);
                SaveInternal(_state);
            }
        }

        public void UpdateAccountState(string accountId, Func<AccountSyncState, AccountSyncState?> updater)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return;
            lock (_lock)
            {
                _state = LoadInternal();
                _state.Accounts.TryGetValue(accountId, out var existing);
                var updated = updater(existing != null ? CloneState(existing) : new AccountSyncState { AccountId = accountId });
                if (updated == null)
                {
                    _state.Accounts.Remove(accountId);
                }
                else
                {
                    _state.Accounts[accountId] = CloneState(updated);
                }
                SaveInternal(_state);
            }
        }

        public void RemoveAccountState(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return;
            lock (_lock)
            {
                _state = LoadInternal();
                if (_state.Accounts.Remove(accountId))
                {
                    SaveInternal(_state);
                }
            }
        }

        public GoogleClientCredentials? GetImportedGoogleClient()
        {
            lock (_lock)
            {
                var creds = _state.ImportedGoogleClient;
                if (creds == null || string.IsNullOrWhiteSpace(creds.ClientId) || string.IsNullOrWhiteSpace(creds.ClientSecret))
                {
                    return null;
                }
                return new GoogleClientCredentials
                {
                    ClientId = creds.ClientId,
                    ClientSecret = creds.ClientSecret,
                    Source = creds.Source
                };
            }
        }

        public void SaveImportedGoogleClient(string clientId, string clientSecret, string source = "Imported")
        {
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new ArgumentException("Google Client ID and Client Secret cannot be empty.");
            }

            lock (_lock)
            {
                _state = LoadInternal();
                _state.ImportedGoogleClient = new GoogleClientCredentials
                {
                    ClientId = clientId.Trim(),
                    ClientSecret = clientSecret.Trim(),
                    Source = source
                };
                SaveInternal(_state);
            }
        }

        public static byte[] EncryptPayload(CalendarSyncStateFile state)
        {
            string json = JsonSerializer.Serialize(state ?? new CalendarSyncStateFile(), JsonOptions);
            byte[] plainBytes = Encoding.UTF8.GetBytes(json);
            byte[] dek = new byte[DekSize];
            byte[] nonce = new byte[NonceSize];
            byte[] tag = new byte[TagSize];
            byte[] cipherBytes = new byte[plainBytes.Length];

            try
            {
                RandomNumberGenerator.Fill(dek);
                RandomNumberGenerator.Fill(nonce);

                using (var aes = new AesGcm(dek, TagSize))
                {
                    aes.Encrypt(nonce, plainBytes, cipherBytes, tag, HeaderAad);
                }

                byte[] wrappedKey = ProtectedData.Protect(dek, KeyEntropy, DataProtectionScope.CurrentUser);

                using var ms = new MemoryStream(HeaderAad.Length + 4 + wrappedKey.Length + NonceSize + TagSize + cipherBytes.Length);
                using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
                bw.Write(HeaderAad);
                bw.Write(wrappedKey.Length);
                bw.Write(wrappedKey);
                bw.Write(nonce);
                bw.Write(tag);
                bw.Write(cipherBytes);
                bw.Flush();
                return ms.ToArray();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dek);
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        public static CalendarSyncStateFile DecryptPayload(byte[] blob)
        {
            if (blob == null || blob.Length < HeaderAad.Length + 4 + NonceSize + TagSize)
            {
                throw new CryptographicException("Sync state file is truncated or invalid.");
            }

            for (int i = 0; i < HeaderAad.Length; i++)
            {
                if (blob[i] != HeaderAad[i])
                {
                    throw new CryptographicException("Sync state file header or version mismatch.");
                }
            }

            int offset = HeaderAad.Length;
            int wrappedKeyLen = BitConverter.ToInt32(blob, offset);
            offset += 4;

            if (wrappedKeyLen <= 0 || offset + wrappedKeyLen + NonceSize + TagSize > blob.Length)
            {
                throw new CryptographicException("Sync state wrapped key length is invalid.");
            }

            byte[] wrappedKey = new byte[wrappedKeyLen];
            Buffer.BlockCopy(blob, offset, wrappedKey, 0, wrappedKeyLen);
            offset += wrappedKeyLen;

            byte[] nonce = new byte[NonceSize];
            Buffer.BlockCopy(blob, offset, nonce, 0, NonceSize);
            offset += NonceSize;

            byte[] tag = new byte[TagSize];
            Buffer.BlockCopy(blob, offset, tag, 0, TagSize);
            offset += TagSize;

            int cipherLen = blob.Length - offset;
            byte[] cipherBytes = new byte[cipherLen];
            Buffer.BlockCopy(blob, offset, cipherBytes, 0, cipherLen);

            byte[]? dek = null;
            byte[] plainBytes = new byte[cipherLen];

            try
            {
                dek = ProtectedData.Unprotect(wrappedKey, KeyEntropy, DataProtectionScope.CurrentUser);
                if (dek.Length != DekSize)
                {
                    throw new CryptographicException("Unwrapped sync DEK has unexpected length.");
                }

                using (var aes = new AesGcm(dek, TagSize))
                {
                    aes.Decrypt(nonce, cipherBytes, tag, plainBytes, HeaderAad);
                }

                string json = Encoding.UTF8.GetString(plainBytes);
                var parsed = JsonSerializer.Deserialize<CalendarSyncStateFile>(json, JsonOptions);
                return parsed ?? new CalendarSyncStateFile();
            }
            finally
            {
                if (dek != null) CryptographicOperations.ZeroMemory(dek);
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        private CalendarSyncStateFile LoadInternal()
        {
            return RunWithFileMutex(() =>
            {
                try
                {
                    if (!File.Exists(_filePath))
                    {
                        return new CalendarSyncStateFile();
                    }

                    byte[] blob = File.ReadAllBytes(_filePath);
                    var state = DecryptPayload(blob);
                    state.Accounts ??= new Dictionary<string, AccountSyncState>(StringComparer.OrdinalIgnoreCase);
                    return state;
                }
                catch (CryptographicException ex)
                {
                    CalendarLogBus.Log($"[!] Sync store authentication/decryption failed for {Path.GetFileName(_filePath)}: {ex.Message}");
                    return new CalendarSyncStateFile();
                }
                catch (Exception ex)
                {
                    CalendarLogBus.Log($"[!] Sync store load error: {ex.Message}");
                    return new CalendarSyncStateFile();
                }
            });
        }

        private void SaveInternal(CalendarSyncStateFile state)
        {
            RunWithFileMutex(() =>
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] encrypted = EncryptPayload(state);
                string tempFile = _filePath + ".tmp";
                File.WriteAllBytes(tempFile, encrypted);
                File.Move(tempFile, _filePath, overwrite: true);
                return true;
            });
        }

        private static T RunWithFileMutex<T>(Func<T> action)
        {
            using var mutex = new Mutex(false, SyncStoreMutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                return action();
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }

        private static AccountSyncState CloneState(AccountSyncState s)
        {
            string json = JsonSerializer.Serialize(s, JsonOptions);
            return JsonSerializer.Deserialize<AccountSyncState>(json, JsonOptions) ?? new AccountSyncState();
        }
    }
}
