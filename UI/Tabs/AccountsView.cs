using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezCalendar.Models;
using KerkenezCalendar.Services;
using KerkenezCalendar.Services.Cloud;
using KerkenezCalendar.UI.Controls;
using KerkenezCalendar.UI.Dialogs;

namespace KerkenezCalendar.UI.Tabs
{
    public class AccountsView : UserControl
    {
        private readonly CalendarConfigService _configService;
        private readonly CalendarEventService? _eventService;
        private readonly CalendarSyncStore _syncStore;
        private readonly CloudCalendarSyncService? _syncService;
        private readonly ImapService _imapService;

        private FlowLayoutPanel _pnlCards = null!;
        private Label _lblTitle = null!;
        private Button _btnAddAccount = null!;
        private Button _btnTestAll = null!;
        private Button _btnBottomAdd = null!;
        private Label _lblEmpty = null!;
        private readonly List<PulseButtonHost> _unlinkedCalendarPulseHosts = new List<PulseButtonHost>();

        public event Action? AccountsChanged;

        public AccountsView(
            CalendarConfigService configService,
            CalendarSyncStore? syncStore = null,
            CloudCalendarSyncService? syncService = null,
            CalendarEventService? eventService = null)
        {
            _configService = configService;
            _eventService = eventService;
            _syncStore = syncStore ?? new CalendarSyncStore();
            _syncService = syncService;
            _imapService = new ImapService();

            InitializeComponent();
            LoadAccounts();
        }

        private void InitializeComponent()
        {
            this.Dock = DockStyle.Fill;
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);

            float scale = this.DeviceDpi / 96f;

            int topBarHeight = (int)(52 * scale);
            int bannerHeight = (int)(34 * scale);

            var headerContainer = new Panel
            {
                Dock = DockStyle.Top,
                Height = topBarHeight + bannerHeight,
                BackColor = Color.White
            };

            var topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = topBarHeight,
                Padding = new Padding((int)(14 * scale), 0, (int)(14 * scale), 0),
                BackColor = Color.White
            };

            topPanel.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(225, 228, 232), 1);
                e.Graphics.DrawLine(p, 0, topPanel.Height - 1, topPanel.Width, topPanel.Height - 1);
            };

            _lblTitle = new Label
            {
                Text = "Configured Email & Calendar Accounts",
                Dock = DockStyle.Left,
                AutoSize = true,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = Color.FromArgb(30, 30, 30),
                TextAlign = ContentAlignment.MiddleLeft
            };

            var rightActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(0, (int)(10 * scale), 0, 0),
                Margin = new Padding(0)
            };

            _btnAddAccount = new Button
            {
                Text = "➕ Add Account",
                UseMnemonic = false,
                AutoSize = true,
                Height = (int)(32 * scale),
                Padding = new Padding((int)(12 * scale), 0, (int)(12 * scale), 0),
                Margin = new Padding(0, 0, (int)(8 * scale), 0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnAddAccount.Click += OnAddAccountClick;

            _btnTestAll = new Button
            {
                Text = "⚡ Test All Connections",
                UseMnemonic = false,
                AutoSize = true,
                Height = (int)(32 * scale),
                Padding = new Padding((int)(12 * scale), 0, (int)(12 * scale), 0),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            _btnTestAll.Click += async (s, e) => await TestAllAccountsAsync();

            rightActions.Controls.Add(_btnAddAccount);
            rightActions.Controls.Add(_btnTestAll);

            topPanel.Controls.Add(_lblTitle);
            topPanel.Controls.Add(rightActions);

            var infoBanner = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(238, 245, 254),
                Padding = new Padding((int)(14 * scale), 0, (int)(14 * scale), 0)
            };

            infoBanner.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(215, 230, 250), 1);
                e.Graphics.DrawLine(p, 0, infoBanner.Height - 1, infoBanner.Width, infoBanner.Height - 1);
            };

            var lblInfoText = new Label
            {
                Text = "🔒 Accounts are shared via %APPDATA%\\Kerkenez\\accounts.dat • Calendar tokens are isolated & AES-256-GCM + DPAPI encrypted in calendar_sync.dat",
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Regular),
                ForeColor = Color.FromArgb(0, 102, 204),
                TextAlign = ContentAlignment.MiddleLeft
            };
            infoBanner.Controls.Add(lblInfoText);

            headerContainer.Controls.Add(infoBanner);
            headerContainer.Controls.Add(topPanel);
            topPanel.BringToFront();
            infoBanner.BringToFront();

            _pnlCards = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding((int)(14 * scale), (int)(12 * scale), (int)(14 * scale), (int)(14 * scale)),
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = Color.FromArgb(248, 249, 250)
            };

            _lblEmpty = new Label
            {
                Text = "No email accounts configured yet in %APPDATA%\\Kerkenez\\accounts.dat.\r\nEvents default to Local Calendar. Click 'Add Account' to link an email account.",
                AutoSize = false,
                Size = new Size((int)(500 * scale), (int)(80 * scale)),
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Color.FromArgb(120, 120, 120),
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                Visible = false
            };
            _pnlCards.Controls.Add(_lblEmpty);

            _btnBottomAdd = new Button
            {
                Text = "➕ Add Account",
                UseMnemonic = false,
                Width = (int)(500 * scale),
                Height = (int)(38 * scale),
                Margin = new Padding(0, (int)(8 * scale), 0, (int)(20 * scale)),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = Color.FromArgb(0, 102, 204),
                BackColor = Color.FromArgb(240, 246, 255),
                Cursor = Cursors.Hand
            };
            _btnBottomAdd.FlatAppearance.BorderColor = Color.FromArgb(180, 215, 250);
            _btnBottomAdd.Click += OnAddAccountClick;

            this.Controls.Add(_pnlCards);
            this.Controls.Add(headerContainer);
            _pnlCards.BringToFront();
            headerContainer.SendToBack();

            this.Resize += (s, e) => RefreshCardWidths();
        }

        private void RefreshCardWidths()
        {
            float scale = this.DeviceDpi / 96f;
            int targetWidth = Math.Max((int)(460 * scale), _pnlCards.ClientSize.Width - (int)(32 * scale));
            foreach (Control c in _pnlCards.Controls)
            {
                if (c is Panel p)
                {
                    p.Width = targetWidth;
                }
                else if (c == _btnBottomAdd)
                {
                    _btnBottomAdd.Width = targetWidth;
                }
                else if (c == _lblEmpty)
                {
                    _lblEmpty.Width = targetWidth;
                }
            }
        }

        public void StopConnectButtonPulse()
        {
            foreach (var host in _unlinkedCalendarPulseHosts)
            {
                if (!host.IsDisposed)
                {
                    host.StopPulse();
                }
            }
        }

        public void HighlightUnlinkedCalendarButtons(int waves = 3)
        {
            if (_unlinkedCalendarPulseHosts.Count == 0) return;

            Control? firstCard = _unlinkedCalendarPulseHosts[0].Parent?.Parent;
            if (firstCard != null && !firstCard.IsDisposed)
            {
                try { _pnlCards.ScrollControlIntoView(firstCard); } catch { }
            }

            foreach (var host in _unlinkedCalendarPulseHosts)
            {
                if (!host.IsDisposed)
                {
                    host.StartPulse(waves);
                }
            }
        }

        public void LoadAccounts()
        {
            StopConnectButtonPulse();
            _unlinkedCalendarPulseHosts.Clear();

            _syncStore.Reload();
            _pnlCards.SuspendLayout();
            _pnlCards.Controls.Clear();

            float scale = this.DeviceDpi / 96f;
            var accounts = _configService.GetAccounts();

            if (accounts.Count == 0)
            {
                _lblEmpty.Visible = true;
                _pnlCards.Controls.Add(_lblEmpty);
            }
            else
            {
                _lblEmpty.Visible = false;
                int targetWidth = Math.Max((int)(460 * scale), _pnlCards.ClientSize.Width - (int)(32 * scale));
                foreach (var acc in accounts)
                {
                    var card = CreateAccountCard(acc, targetWidth, scale);
                    _pnlCards.Controls.Add(card);
                }
            }

            int addBtnWidth = Math.Max((int)(460 * scale), _pnlCards.ClientSize.Width - (int)(32 * scale));
            _btnBottomAdd.Width = addBtnWidth;
            _pnlCards.Controls.Add(_btnBottomAdd);

            _pnlCards.ResumeLayout(true);
        }

        private static string FormatMailStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status) || status.Equals("Untested", StringComparison.OrdinalIgnoreCase))
                return "Untested";
            if (status.StartsWith("Connected", StringComparison.OrdinalIgnoreCase))
                return status;
            if (status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
                return "Failed";
            return status;
        }

        private (string Text, Color Color) BuildCalendarStatusLine(EmailAccount account, AccountSyncState? syncState)
        {
            if (CalendarSyncStore.IsGmailAccount(account))
            {
                if (syncState != null && syncState.IsLinked)
                {
                    string last = syncState.LastSyncUtc.HasValue
                        ? $" • Last synced {syncState.LastSyncUtc.Value.ToLocalTime():HH:mm}"
                        : "";
                    string suffix = !string.IsNullOrWhiteSpace(syncState.LastSyncError) ? " (sync error)" : "";
                    return ($"Calendar: Google Calendar linked ({syncState.Calendars.Count(c => c.SyncEnabled)} cal){last}{suffix}",
                        !string.IsNullOrWhiteSpace(syncState.LastSyncError) ? Color.DarkOrange : Color.FromArgb(16, 124, 65));
                }
                return ("Calendar: Google Calendar not linked — click 'Link Calendar' to sign in via browser", Color.FromArgb(180, 95, 0));
            }

            if (CalendarSyncStore.IsOutlookAccount(account))
            {
                if (syncState != null && syncState.LastSyncUtc.HasValue)
                {
                    string last = syncState.LastSyncUtc.Value.ToLocalTime().ToString("HH:mm");
                    string suffix = !string.IsNullOrWhiteSpace(syncState.LastSyncError) ? " (sync error)" : "";
                    int calCount = syncState.Calendars.Count(c => c.SyncEnabled);
                    return ($"Calendar: Outlook (Microsoft Graph) • Synced ({calCount} cal) • Last synced {last}{suffix}",
                        !string.IsNullOrWhiteSpace(syncState.LastSyncError) ? Color.DarkOrange : Color.FromArgb(16, 124, 65));
                }
                if (account.IsOutlookOAuth && !string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
                {
                    return ("Calendar: Outlook (Microsoft Graph) • Ready (uses Outlook OAuth)", Color.FromArgb(16, 124, 65));
                }
                return ("Calendar: Outlook OAuth sign-in required", Color.FromArgb(180, 95, 0));
            }

            // CalDAV (iCloud, Yahoo, Custom)
            if (syncState != null && syncState.IsLinked)
            {
                string last = syncState.LastSyncUtc.HasValue
                    ? $" • Last synced {syncState.LastSyncUtc.Value.ToLocalTime():HH:mm}"
                    : "";
                return ($"Calendar: CalDAV configured ({syncState.CalDavUrl}){last}", Color.FromArgb(16, 124, 65));
            }
            return ("Calendar: CalDAV not configured — click 'CalDAV' to set server URL", Color.FromArgb(110, 115, 125));
        }

        private Panel CreateAccountCard(EmailAccount account, int width, float scale)
        {
            var syncState = _syncStore.GetAccountState(account.Id);
            bool isGmail = CalendarSyncStore.IsGmailAccount(account);
            bool isOutlook = CalendarSyncStore.IsOutlookAccount(account);
            bool isCalDav = !isGmail && !isOutlook;
            bool isLinked = syncState != null && syncState.IsLinked;

            var card = new Panel
            {
                Width = width,
                Height = (int)(108 * scale),
                Margin = new Padding(0, 0, 0, (int)(10 * scale)),
                BackColor = Color.White,
                Padding = new Padding((int)(12 * scale), (int)(6 * scale), (int)(12 * scale), (int)(6 * scale))
            };

            card.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(220, 224, 230), 1);
                e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
            };

            var chkEnabled = new CheckBox
            {
                Checked = account.IsEnabled,
                Text = "",
                AutoSize = true,
                Left = (int)(10 * scale),
                Top = (int)(12 * scale),
                Cursor = Cursors.Hand
            };

            int textLeft = (int)(36 * scale);

            var lblName = new Label
            {
                Text = account.IsEnabled ? account.Name : $"{account.Name} (Disabled)",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = account.IsEnabled ? Color.FromArgb(30, 30, 30) : Color.FromArgb(140, 140, 140),
                AutoSize = true,
                Left = textLeft,
                Top = (int)(8 * scale)
            };

            var lblEmail = new Label
            {
                Text = string.IsNullOrEmpty(account.Email) ? "(No email specified)" : account.Email,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                ForeColor = account.IsEnabled ? Color.FromArgb(70, 75, 82) : Color.FromArgb(160, 160, 160),
                AutoSize = true,
                Left = textLeft,
                Top = (int)(30 * scale)
            };

            string providerTag = account.IsOutlookOAuth ? " [Outlook OAuth]" : "";
            var lblMailStatus = new Label
            {
                Text = $"Mail (IMAP): {account.Host}:{account.Port}{providerTag} • {FormatMailStatus(account.ConnectionStatus)}",
                Font = new Font("Segoe UI", 8.0F, FontStyle.Regular),
                ForeColor = account.ConnectionStatus.StartsWith("Connected", StringComparison.OrdinalIgnoreCase) ? Color.DarkGreen :
                            account.ConnectionStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) ? Color.Red : Color.FromArgb(120, 120, 120),
                AutoSize = true,
                Left = textLeft,
                Top = (int)(52 * scale)
            };

            var (calText, calColor) = BuildCalendarStatusLine(account, syncState);
            var lblCalStatus = new Label
            {
                Text = calText,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = calColor,
                AutoSize = true,
                Left = textLeft,
                Top = (int)(74 * scale)
            };

            chkEnabled.CheckedChanged += (s, e) =>
            {
                account.IsEnabled = chkEnabled.Checked;
                var accounts = _configService.GetAccounts();
                var existing = accounts.FirstOrDefault(a => a.Id == account.Id);
                if (existing != null)
                {
                    existing.IsEnabled = account.IsEnabled;
                    _configService.SaveAccounts(accounts);
                }

                lblName.Text = account.IsEnabled ? account.Name : $"{account.Name} (Disabled)";
                lblName.ForeColor = account.IsEnabled ? Color.FromArgb(30, 30, 30) : Color.FromArgb(140, 140, 140);
                lblEmail.ForeColor = account.IsEnabled ? Color.FromArgb(70, 75, 82) : Color.FromArgb(160, 160, 160);

                if (account.IsEnabled)
                {
                    if (!_configService.Settings.AccountIds.Contains(account.Id))
                        _configService.Settings.AccountIds.Add(account.Id);
                }
                else
                {
                    _configService.Settings.AccountIds.Remove(account.Id);
                }
                _configService.SaveConfig();

                AccountsChanged?.Invoke();
            };

            int haloPad = Math.Max(6, (int)Math.Ceiling(8f * scale));
            var pnlActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(0, Math.Max(0, (int)(16 * scale) - haloPad), 0, 0)
            };

            var actionTips = new ToolTip();

            // Provider-specific calendar buttons
            if (isGmail)
            {
                if (!isLinked)
                {
                    var btnLink = new Button
                    {
                        Text = "🔗 Link Calendar",
                        UseMnemonic = false,
                        AutoSize = true,
                        AutoSizeMode = AutoSizeMode.GrowAndShrink,
                        Padding = new Padding((int)(9 * scale), (int)(4 * scale), (int)(9 * scale), (int)(4 * scale)),
                        Margin = new Padding(0),
                        FlatStyle = FlatStyle.System,
                        Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                        Cursor = Cursors.Hand
                    };
                    var pulseHost = new PulseButtonHost(btnLink, scale)
                    {
                        Margin = new Padding(0, 0, Math.Max(0, (int)(6 * scale) - haloPad), 0)
                    };
                    if (account.IsEnabled)
                    {
                        _unlinkedCalendarPulseHosts.Add(pulseHost);
                    }
                    btnLink.Click += async (s, e) =>
                    {
                        pulseHost.StopPulse();
                        btnLink.Enabled = false;
                        lblCalStatus.ForeColor = Color.DarkOrange;
                        lblCalStatus.Text = "Calendar: Waiting for Google browser sign-in...";
                        bool linked = await LinkGoogleCalendarAsync(account);
                        LoadAccounts();
                        AccountsChanged?.Invoke();
                        if (linked && _unlinkedCalendarPulseHosts.Count > 0)
                        {
                            this.BeginInvoke(new Action(() => HighlightUnlinkedCalendarButtons(waves: 1)));
                        }
                    };
                    actionTips.SetToolTip(btnLink, "Sign in with Google to enable two-way calendar sync");
                    pnlActions.Controls.Add(pulseHost);
                }
                else
                {
                    var btnSyncNow = CreateActionButton("🔄 Sync", scale, haloPad);
                    btnSyncNow.Click += async (s, e) =>
                    {
                        btnSyncNow.Enabled = false;
                        lblCalStatus.ForeColor = Color.DarkOrange;
                        lblCalStatus.Text = "Calendar: Syncing Google Calendar...";
                        await SyncSingleAccountAsync(account);
                        LoadAccounts();
                        AccountsChanged?.Invoke();
                    };
                    actionTips.SetToolTip(btnSyncNow, "Sync Google Calendar now");
                    pnlActions.Controls.Add(btnSyncNow);
                }
            }
            else if (isOutlook)
            {
                var btnSyncOutlook = CreateActionButton("🔄 Sync", scale, haloPad);
                btnSyncOutlook.Click += async (s, e) =>
                {
                    btnSyncOutlook.Enabled = false;
                    lblCalStatus.ForeColor = Color.DarkOrange;
                    lblCalStatus.Text = "Calendar: Syncing Outlook Calendar...";

                    var report = _syncService != null ? await _syncService.SyncAccountAsync(account) : null;
                    if (report != null && !report.Success && OutlookCalendarOAuthService.RequiresInteractiveConsent(report.ErrorMessage))
                    {
                        var consent = MessageBox.Show(
                            this,
                            $"Microsoft requires one-time consent for Calendar access (Calendars.ReadWrite) on '{account.Email}'.\n\nOpen browser to grant permission now?",
                            "Outlook Calendar Consent",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Information);
                        if (consent == DialogResult.Yes)
                        {
                            var (ok, err, tokens) = await OutlookCalendarOAuthService.SignInAsync(account.Email);
                            if (ok && tokens != null)
                            {
                                _syncStore.SaveAccountState(new AccountSyncState
                                {
                                    AccountId = account.Id,
                                    Provider = "MicrosoftGraph",
                                    LinkedEmail = string.IsNullOrWhiteSpace(tokens.Email) ? account.Email : tokens.Email,
                                    AccessToken = tokens.AccessToken,
                                    RefreshToken = tokens.RefreshToken,
                                    AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(tokens.ExpiresIn),
                                    LastRefreshedUtc = DateTime.UtcNow
                                });
                                await SyncSingleAccountAsync(account);
                            }
                            else
                            {
                                CalendarLogBus.Log($"[!] Outlook Calendar consent failed for {account.Email}: {err}");
                                MessageBox.Show(this, err ?? "Microsoft Calendar sign-in failed.", "Outlook Calendar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            }
                        }
                    }

                    LoadAccounts();
                    AccountsChanged?.Invoke();
                };
                actionTips.SetToolTip(btnSyncOutlook, "Sync Outlook Calendar via Microsoft Graph");
                pnlActions.Controls.Add(btnSyncOutlook);
            }
            else if (isCalDav)
            {
                var btnCalDav = CreateActionButton("⚙ CalDAV", scale, haloPad);
                btnCalDav.Click += async (s, e) =>
                {
                    await ConfigureCalDavAsync(account, syncState);
                    LoadAccounts();
                    AccountsChanged?.Invoke();
                };
                actionTips.SetToolTip(btnCalDav, "Configure CalDAV server URL and test discovery");
                pnlActions.Controls.Add(btnCalDav);

                if (isLinked)
                {
                    var btnSyncCalDav = CreateActionButton("🔄 Sync", scale, haloPad);
                    btnSyncCalDav.Click += async (s, e) =>
                    {
                        btnSyncCalDav.Enabled = false;
                        lblCalStatus.ForeColor = Color.DarkOrange;
                        lblCalStatus.Text = "Calendar: Syncing CalDAV...";
                        await SyncSingleAccountAsync(account);
                        LoadAccounts();
                        AccountsChanged?.Invoke();
                    };
                    pnlActions.Controls.Add(btnSyncCalDav);
                }
            }

            var btnTest = CreateActionButton("⚡ Test", scale, haloPad);
            btnTest.Click += async (s, e) =>
            {
                btnTest.Enabled = false;
                lblMailStatus.ForeColor = Color.DarkOrange;
                lblMailStatus.Text = $"Mail (IMAP): {account.Host}:{account.Port}{providerTag} • Testing...";
                lblCalStatus.ForeColor = Color.DarkOrange;
                lblCalStatus.Text = "Calendar: Testing connection...";

                var (imapOk, imapMsg, unread) = await _imapService.TestConnectionAsync(account);
                account.ConnectionStatus = imapOk ? $"Connected ({unread} unread)" : "Failed";
                account.ConnectionError = imapOk ? null : imapMsg;

                lblMailStatus.ForeColor = imapOk ? Color.DarkGreen : Color.Red;
                lblMailStatus.Text = $"Mail (IMAP): {account.Host}:{account.Port}{providerTag} • {FormatMailStatus(account.ConnectionStatus)}";

                if (_syncService != null)
                {
                    var calResult = await _syncService.TestAccountCalendarAsync(account);
                    lblCalStatus.ForeColor = calResult.Success ? Color.FromArgb(16, 124, 65) : Color.FromArgb(180, 95, 0);
                    lblCalStatus.Text = $"Calendar: {calResult.Message}";
                    CalendarLogBus.Log(calResult.Success
                        ? $"[✓] Test ({account.Email}) {calResult.Message}"
                        : $"[!] Test ({account.Email}) {calResult.Message}");
                }
                else
                {
                    var (txt, col) = BuildCalendarStatusLine(account, _syncStore.GetAccountState(account.Id));
                    lblCalStatus.Text = txt;
                    lblCalStatus.ForeColor = col;
                }

                btnTest.Enabled = true;

                if (!imapOk)
                {
                    MessageBox.Show(this, imapMsg, "IMAP Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            var btnEdit = CreateActionButton("✏️ Edit", scale, haloPad);
            btnEdit.Click += (s, e) =>
            {
                using var dlg = new AddAccountDialog(_imapService, account);
                if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK)
                {
                    var updated = dlg.ResultAccount;
                    account.Name = updated.Name;
                    account.Email = updated.Email;
                    account.AppPassword = updated.AppPassword;
                    account.Host = updated.Host;
                    account.Port = updated.Port;
                    account.UseSsl = updated.UseSsl;
                    account.SmtpHost = updated.SmtpHost;
                    account.SmtpPort = updated.SmtpPort;
                    account.SmtpUseSsl = updated.SmtpUseSsl;
                    account.Provider = updated.Provider;
                    account.EncryptedAccessToken = updated.EncryptedAccessToken;
                    account.EncryptedRefreshToken = updated.EncryptedRefreshToken;
                    account.AccessTokenExpiresUtc = updated.AccessTokenExpiresUtc;
                    account.LastRefreshedUtc = updated.LastRefreshedUtc;

                    var accounts = _configService.GetAccounts();
                    var idx = accounts.FindIndex(a => a.Id == account.Id);
                    if (idx >= 0) accounts[idx] = account;
                    else accounts.Add(account);

                    _configService.SaveAccounts(accounts);
                    LoadAccounts();
                    AccountsChanged?.Invoke();
                }
            };

            var btnDelete = new Button
            {
                Text = "🗑️",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(8 * scale), (int)(4 * scale), (int)(8 * scale), (int)(4 * scale)),
                Margin = new Padding(0, haloPad, 0, 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            btnDelete.Click += (s, e) =>
            {
                string msg = $"Are you sure you want to remove '{account.Name}' ({account.Email})?\nThis will remove it from %APPDATA%\\Kerkenez\\accounts.dat and delete local cached copies of its synced events without deleting events from cloud servers.";
                if (MessageBox.Show(this, msg, "Confirm Removal", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    var accounts = _configService.GetAccounts();
                    accounts.RemoveAll(a => a.Id == account.Id);
                    _configService.SaveAccounts(accounts);
                    _configService.Settings.AccountIds.Remove(account.Id);
                    _configService.SaveConfig();

                    var stateToClean = _syncStore.GetAccountState(account.Id);
                    if (stateToClean != null &&
                        string.Equals(stateToClean.Provider, "Google", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(stateToClean.RefreshToken))
                    {
                        _ = GoogleCalendarOAuthService.RevokeTokenAsync(stateToClean.RefreshToken);
                    }

                    _syncStore.RemoveAccountState(account.Id);
                    _eventService?.RemoveCloudEventsForAccount(account.Id);

                    LoadAccounts();
                    AccountsChanged?.Invoke();
                }
            };

            actionTips.SetToolTip(btnTest, "Test IMAP mail & Calendar connections");
            actionTips.SetToolTip(btnEdit, "Edit account settings");
            actionTips.SetToolTip(btnDelete, "Delete account");

            pnlActions.Controls.Add(btnTest);
            pnlActions.Controls.Add(btnEdit);
            pnlActions.Controls.Add(btnDelete);

            card.Controls.Add(chkEnabled);
            card.Controls.Add(lblName);
            card.Controls.Add(lblEmail);
            card.Controls.Add(lblMailStatus);
            card.Controls.Add(lblCalStatus);
            card.Controls.Add(pnlActions);

            return card;
        }

        private static Button CreateActionButton(string text, float scale, int topOffset = 0)
        {
            return new Button
            {
                Text = text,
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(9 * scale), (int)(4 * scale), (int)(9 * scale), (int)(4 * scale)),
                Margin = new Padding(0, topOffset, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
        }

        public async Task<bool> LinkGoogleCalendarAsync(EmailAccount account)
        {
            var (ok, err, tokens) = await GoogleCalendarOAuthService.SignInAsync(account.Email, _syncStore);
            if (!ok || tokens == null)
            {
                CalendarLogBus.Log($"[!] Google Calendar sign-in failed for {account.Email}: {err}");
                MessageBox.Show(this.FindForm(), err ?? "Google Calendar sign-in failed.", "Google Calendar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            _syncStore.SaveAccountState(new AccountSyncState
            {
                AccountId = account.Id,
                Provider = "Google",
                LinkedEmail = string.IsNullOrWhiteSpace(tokens.Email) ? account.Email : tokens.Email,
                AccessToken = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken,
                AccessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(tokens.ExpiresIn),
                LastRefreshedUtc = DateTime.UtcNow
            });

            CalendarLogBus.Log($"[✓] Google Calendar linked for {account.Email}");
            await SyncSingleAccountAsync(account);
            return true;
        }

        private async Task ConfigureCalDavAsync(EmailAccount account, AccountSyncState? existing)
        {
            string defaultUrl = CalDavCalendarProvider.ResolveDefaultCalDavUrl(account, existing);

            using var dlg = new Form
            {
                Text = $"CalDAV Settings — {account.Name}",
                Size = new Size(460, 210),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                Font = new Font("Segoe UI", 9F)
            };

            var lbl = new Label
            {
                Text = $"CalDAV Server URL for {account.Email} (uses saved email + app password):",
                Left = 16,
                Top = 16,
                Width = 412,
                AutoSize = false,
                Height = 32
            };
            var txtUrl = new TextBox
            {
                Text = defaultUrl,
                Left = 16,
                Top = 52,
                Width = 412
            };
            var btnSave = new Button
            {
                Text = "Save & Test",
                DialogResult = DialogResult.OK,
                Left = 246,
                Top = 104,
                Width = 96,
                Height = 32,
                FlatStyle = FlatStyle.System
            };
            var btnCancel = new Button
            {
                Text = "Cancel",
                DialogResult = DialogResult.Cancel,
                Left = 348,
                Top = 104,
                Width = 80,
                Height = 32,
                FlatStyle = FlatStyle.System
            };
            var btnDisable = new Button
            {
                Text = "Remove",
                Left = 16,
                Top = 104,
                Width = 80,
                Height = 32,
                FlatStyle = FlatStyle.System
            };
            btnDisable.Click += (s, e) =>
            {
                _syncStore.RemoveAccountState(account.Id);
                _eventService?.RemoveCloudEventsForAccount(account.Id);
                dlg.DialogResult = DialogResult.Abort;
                dlg.Close();
            };

            dlg.Controls.AddRange(new Control[] { lbl, txtUrl, btnDisable, btnSave, btnCancel });
            dlg.AcceptButton = btnSave;
            dlg.CancelButton = btnCancel;

            var res = dlg.ShowDialog(this.FindForm());
            if (res == DialogResult.OK)
            {
                string url = txtUrl.Text.Trim();
                if (string.IsNullOrWhiteSpace(url)) return;

                var state = new AccountSyncState
                {
                    AccountId = account.Id,
                    Provider = "CalDAV",
                    LinkedEmail = account.Email,
                    CalDavUrl = url
                };
                _syncStore.SaveAccountState(state);

                if (_syncService != null)
                {
                    var test = await _syncService.TestAccountCalendarAsync(account);
                    CalendarLogBus.Log(test.Success
                        ? $"[✓] CalDAV ({account.Email}): {test.Message}"
                        : $"[!] CalDAV ({account.Email}): {test.Message}");
                    MessageBox.Show(this.FindForm(), test.Message, "CalDAV Discovery", MessageBoxButtons.OK,
                        test.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    if (test.Success)
                    {
                        await SyncSingleAccountAsync(account);
                    }
                }
            }
        }

        private async Task SyncSingleAccountAsync(EmailAccount account)
        {
            if (_syncService == null) return;
            await _syncService.SyncAccountAsync(account);
        }

        private void OnAddAccountClick(object? sender, EventArgs e)
        {
            using var dlg = new AddAccountDialog(_imapService);
            if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK)
            {
                var added = dlg.ResultAccount;
                var accounts = _configService.GetAccounts();
                accounts.Add(added);
                _configService.SaveAccounts(accounts);
                LoadAccounts();
                AccountsChanged?.Invoke();

                if (CalendarSyncStore.IsGmailAccount(added) && _unlinkedCalendarPulseHosts.Count > 0)
                {
                    this.BeginInvoke(new Action(() => HighlightUnlinkedCalendarButtons(waves: 2)));
                }
            }
        }

        public async Task TestAllAccountsAsync()
        {
            _btnTestAll.Enabled = false;
            var accounts = _configService.GetAccounts();

            foreach (var acc in accounts)
            {
                var (success, msg, unread) = await _imapService.TestConnectionAsync(acc);
                acc.ConnectionStatus = success ? $"Connected ({unread} unread)" : "Failed";
                acc.ConnectionError = success ? null : msg;

                if (_syncService != null)
                {
                    var cal = await _syncService.TestAccountCalendarAsync(acc);
                    CalendarLogBus.Log(cal.Success
                        ? $"[✓] Calendar Test ({acc.Email}): {cal.Message}"
                        : $"[!] Calendar Test ({acc.Email}): {cal.Message}");
                }
            }

            LoadAccounts();
            _btnTestAll.Enabled = true;
        }
    }
}
