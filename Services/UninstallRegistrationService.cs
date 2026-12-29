using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KerkenezCalendar.Services
{
    public static class UninstallRegistrationService
    {
        private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\KerkenezCalendar";
        private const string DisplayName = "Kerkenez Calendar";
        private const string Publisher = "KerkenezDev";
        private const string UrlInfoAbout = "https://github.com/KerkenezDev/KerkenezCalendar";
        private const string HelpLink = "https://github.com/KerkenezDev/KerkenezCalendar";

        /// <summary>
        /// Gets the active application version dynamically from assembly metadata (e.g. "0.6.1").
        /// Automatically reflects changes to &lt;Version&gt; in KerkenezCalendar.csproj upon new builds/releases.
        /// </summary>
        public static string CurrentVersion
        {
            get
            {
                try
                {
                    var infoVer = typeof(UninstallRegistrationService).Assembly
                        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                        .InformationalVersion;

                    if (!string.IsNullOrWhiteSpace(infoVer))
                    {
                        int plusIdx = infoVer.IndexOf('+');
                        string clean = (plusIdx > 0 ? infoVer[..plusIdx] : infoVer).Trim();
                        if (!string.IsNullOrEmpty(clean)) return clean;
                    }
                }
                catch { }

                try
                {
                    string prodVer = Application.ProductVersion;
                    if (!string.IsNullOrWhiteSpace(prodVer))
                    {
                        int plusIdx = prodVer.IndexOf('+');
                        string clean = (plusIdx > 0 ? prodVer[..plusIdx] : prodVer).Trim();
                        if (!string.IsNullOrEmpty(clean)) return clean;
                    }
                }
                catch { }

                try
                {
                    var ver = typeof(UninstallRegistrationService).Assembly.GetName().Version;
                    if (ver != null)
                    {
                        return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
                    }
                }
                catch { }

                return "0.0.0";
            }
        }

        /// <summary>
        /// Registers or updates the application in HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\KerkenezCalendar
        /// so it shows up in Windows Settings -> Installed Apps and Control Panel -> Programs and Features.
        /// Also updates existing shortcuts if the executable path was moved.
        /// </summary>
        public static void RegisterOrUpdate()
        {
            try
            {
                string exePath = StartupRegistrationService.GetExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

                // 1. Update Uninstall Entry for Windows Installed Apps
                UpdateUninstallEntry(exePath);

                // 2. Update existing shortcuts if moved
                StartupRegistrationService.UpdateShortcutsIfMoved();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UninstallRegistrationService] Error during register/update: {ex.Message}");
            }
        }

        /// <summary>
        /// Heals the HKCU Uninstall registry key only if it currently exists, updating all paths to the current executable.
        /// Returns true if updated, false if key does not exist or was already up-to-date.
        /// </summary>
        public static bool HealUninstallEntryIfExists(string exePath)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath, true);
                if (key == null) return false;

                string installDir = Path.GetDirectoryName(exePath) ?? "";
                string uninstallCmd = $"\"{exePath}\" --uninstall";
                string quietUninstallCmd = $"\"{exePath}\" --uninstall --quiet";
                string displayIcon = $"\"{exePath}\",0";
                string activeVersion = CurrentVersion;

                if (IsUninstallEntryStale(key, installDir, uninstallCmd, quietUninstallCmd, displayIcon, activeVersion))
                {
                    WriteUninstallValues(key, exePath, installDir, uninstallCmd, quietUninstallCmd, displayIcon, activeVersion, ensureInstallDate: false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UninstallRegistrationService] HealUninstallEntry error: {ex.Message}");
            }
            return false;
        }

        private static void UpdateUninstallEntry(string exePath)
        {
            try
            {
                string installDir = Path.GetDirectoryName(exePath) ?? "";
                string uninstallCmd = $"\"{exePath}\" --uninstall";
                string quietUninstallCmd = $"\"{exePath}\" --uninstall --quiet";
                string displayIcon = $"\"{exePath}\",0";
                string activeVersion = CurrentVersion;

                using var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath, true);
                if (key != null && IsUninstallEntryStale(key, installDir, uninstallCmd, quietUninstallCmd, displayIcon, activeVersion))
                {
                    WriteUninstallValues(key, exePath, installDir, uninstallCmd, quietUninstallCmd, displayIcon, activeVersion, ensureInstallDate: true);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UninstallRegistrationService] Error updating uninstall entry: {ex.Message}");
            }
        }

        private static bool IsUninstallEntryStale(
            RegistryKey key,
            string installDir,
            string uninstallCmd,
            string quietUninstallCmd,
            string displayIcon,
            string activeVersion)
        {
            var currentUninstall = key.GetValue("UninstallString") as string;
            var currentQuiet = key.GetValue("QuietUninstallString") as string;
            var currentLocation = key.GetValue("InstallLocation") as string;
            var currentIcon = key.GetValue("DisplayIcon") as string;
            var currentVersion = key.GetValue("DisplayVersion") as string;

            return !string.Equals(currentUninstall, uninstallCmd, StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(currentQuiet, quietUninstallCmd, StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(currentLocation, installDir, StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(currentIcon, displayIcon, StringComparison.OrdinalIgnoreCase) ||
                   !string.Equals(currentVersion?.TrimStart('v', 'V'), activeVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
        }

        private static void WriteUninstallValues(
            RegistryKey key,
            string exePath,
            string installDir,
            string uninstallCmd,
            string quietUninstallCmd,
            string displayIcon,
            string activeVersion,
            bool ensureInstallDate)
        {
            key.SetValue("DisplayName", DisplayName);
            key.SetValue("DisplayVersion", activeVersion);
            key.SetValue("Publisher", Publisher);
            key.SetValue("DisplayIcon", displayIcon);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("UninstallString", uninstallCmd);
            key.SetValue("QuietUninstallString", quietUninstallCmd);
            key.SetValue("URLInfoAbout", UrlInfoAbout);
            key.SetValue("HelpLink", HelpLink);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

            string numericVersion = activeVersion.TrimStart('v', 'V').Split('-')[0];
            if (Version.TryParse(numericVersion, out var parsedVer))
            {
                key.SetValue("MajorVersion", parsedVer.Major, RegistryValueKind.DWord);
                key.SetValue("MinorVersion", parsedVer.Minor, RegistryValueKind.DWord);
                key.SetValue("Version", (parsedVer.Major << 24) | (parsedVer.Minor << 16) | Math.Max(0, parsedVer.Build), RegistryValueKind.DWord);
            }

            if (ensureInstallDate && key.GetValue("InstallDate") == null)
            {
                key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            }

            try
            {
                var fi = new FileInfo(exePath);
                long sizeKb = fi.Length / 1024;
                key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
            }
            catch { }
        }

        /// <summary>
        /// Deletes the application registration key from HKCU Uninstall registry.
        /// </summary>
        public static void Unregister()
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UninstallRegistrationService] Error unregistering app: {ex.Message}");
            }
        }
    }
}
