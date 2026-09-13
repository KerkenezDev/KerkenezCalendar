using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KerkenezCalendar.Models;

namespace KerkenezCalendar.Services
{
    public static class AccountCryptoService
    {
        private static readonly byte[] PrimaryEntropy = Encoding.UTF8.GetBytes("Kerkenez.SecureAccounts.v1");
        private static readonly byte[] LegacyEmailSummarizerEntropy = Encoding.UTF8.GetBytes("EmailSummarizer.SecureAccounts.v1");
        private static readonly byte[] KerkenezMailEntropy = Encoding.UTF8.GetBytes("KerkenezMail.SecureAccounts.v1");

        // String entropy for individual tokens and secrets
        private static readonly byte[] PrimaryStringEntropy = Encoding.UTF8.GetBytes("KerkenezMail.SecureSecrets.v1");
        private static readonly byte[] LegacyStringEntropy = Encoding.UTF8.GetBytes("EmailSummarizer.SecureSecrets.v1");

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNameCaseInsensitive = true
        };

        /// <summary>
        /// Encrypts a sensitive string (such as an OAuth Token) using Windows DPAPI.
        /// Returns a Base64-encoded ciphertext string compatible with Kerkenez Mail.
        /// </summary>
        public static string EncryptString(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return "";
            }

            try
            {
                byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
                byte[] cipherBytes = ProtectedData.Protect(plainBytes, PrimaryStringEntropy, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(cipherBytes);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AccountCryptoService] String encryption failed: {ex.Message}");
                return "";
            }
        }

        /// <summary>
        /// Decrypts a Base64-encoded DPAPI-protected ciphertext into the original plaintext string.
        /// </summary>
        public static string DecryptString(string cipherText)
        {
            if (string.IsNullOrWhiteSpace(cipherText))
            {
                return "";
            }

            try
            {
                byte[] cipherBytes = Convert.FromBase64String(cipherText);
                byte[][] candidateEntropies = { PrimaryStringEntropy, LegacyStringEntropy };
                foreach (var entropy in candidateEntropies)
                {
                    try
                    {
                        byte[] plainBytes = ProtectedData.Unprotect(cipherBytes, entropy, DataProtectionScope.CurrentUser);
                        return Encoding.UTF8.GetString(plainBytes);
                    }
                    catch
                    {
                        // Try next entropy
                    }
                }
                return "";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AccountCryptoService] String decryption failed: {ex.Message}");
                return "";
            }
        }

        public static byte[] EncryptAccounts(List<EmailAccount> accounts)
        {
            if (accounts == null) accounts = new List<EmailAccount>();
            string json = JsonSerializer.Serialize(accounts, JsonOptions);
            byte[] plainBytes = Encoding.UTF8.GetBytes(json);
            return ProtectedData.Protect(plainBytes, PrimaryEntropy, DataProtectionScope.CurrentUser);
        }

        public static List<EmailAccount> DecryptAccounts(byte[] encryptedBytes)
        {
            if (encryptedBytes == null || encryptedBytes.Length == 0)
            {
                return new List<EmailAccount>();
            }

            // Try primary entropy first, then legacy entropies for 100% interoperability
            byte[][] candidateEntropies = { PrimaryEntropy, LegacyEmailSummarizerEntropy, KerkenezMailEntropy };

            foreach (var entropy in candidateEntropies)
            {
                try
                {
                    byte[] plainBytes = ProtectedData.Unprotect(encryptedBytes, entropy, DataProtectionScope.CurrentUser);
                    string json = Encoding.UTF8.GetString(plainBytes);
                    var accounts = JsonSerializer.Deserialize<List<EmailAccount>>(json, JsonOptions);
                    if (accounts != null)
                    {
                        return accounts;
                    }
                }
                catch
                {
                    // Continue to next entropy candidate
                }
            }

            return new List<EmailAccount>();
        }

        public static bool SaveToEncryptedFile(string filePath, List<EmailAccount> accounts)
        {
            try
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                byte[] encryptedBytes = EncryptAccounts(accounts);
                string tempFile = filePath + ".tmp";
                File.WriteAllBytes(tempFile, encryptedBytes);

                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                File.Move(tempFile, filePath);
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AccountCryptoService] Save error: {ex.Message}");
                return false;
            }
        }

        public static List<EmailAccount> LoadFromEncryptedFile(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return new List<EmailAccount>();
                }

                byte[] encryptedBytes = File.ReadAllBytes(filePath);
                return DecryptAccounts(encryptedBytes);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AccountCryptoService] Read error: {ex.Message}");
                return new List<EmailAccount>();
            }
        }
    }
}
