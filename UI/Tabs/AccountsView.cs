using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezCalendar.Models;
using KerkenezCalendar.Services;
using KerkenezCalendar.UI.Dialogs;

namespace KerkenezCalendar.UI.Tabs
{
    public class AccountsView : UserControl
    {
        private readonly CalendarConfigService _configService;
        private readonly ImapService _imapService;

        private FlowLayoutPanel _pnlCards = null!;
        private Label _lblTitle = null!;
        private Button _btnAddAccount = null!;
        private Button _btnTestAll = null!;
        private Button _btnBottomAdd = null!;
        private Label _lblEmpty = null!;

        public event Action? AccountsChanged;

        public AccountsView(CalendarConfigService configService)
        {
            _configService = configService;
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

            // Header container holding action bar and info banner to guarantee zero clipping
            int topBarHeight = (int)(52 * scale);
            int bannerHeight = (int)(34 * scale);

            var headerContainer = new Panel
            {
                Dock = DockStyle.Top,
                Height = topBarHeight + bannerHeight,
                BackColor = Color.White
            };

            // 1. Top Action Toolbar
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
                Text = "Configured Email Accounts (Shared)",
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

            // 2. Information banner explaining shared accounts.dat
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
                Text = "🔒 kerkenez apps uses shared accounts in %APPDATA%\\Kerkenez\\accounts.dat",
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = Color.FromArgb(0, 102, 204),
                TextAlign = ContentAlignment.MiddleLeft
            };
            infoBanner.Controls.Add(lblInfoText);

            headerContainer.Controls.Add(infoBanner);
            headerContainer.Controls.Add(topPanel);
            topPanel.BringToFront();
            infoBanner.BringToFront();

            // Card container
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

        public void LoadAccounts()
        {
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

            // Always provide prominent bottom Add button
            int addBtnWidth = Math.Max((int)(460 * scale), _pnlCards.ClientSize.Width - (int)(32 * scale));
            _btnBottomAdd.Width = addBtnWidth;
            _pnlCards.Controls.Add(_btnBottomAdd);

            _pnlCards.ResumeLayout(true);
        }

        private static string FormatConnectionStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status) || status.Equals("Untested", StringComparison.OrdinalIgnoreCase))
            {
                return "Untested";
            }
            if (status.StartsWith("Connected", StringComparison.OrdinalIgnoreCase))
            {
                return status;
            }
            if (status.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
            {
                return "Failed";
            }
            return status;
        }

        private Panel CreateAccountCard(EmailAccount account, int width, float scale)
        {
            var card = new Panel
            {
                Width = width,
                Height = (int)(84 * scale),
                Margin = new Padding(0, 0, 0, (int)(10 * scale)),
                BackColor = Color.White,
                Padding = new Padding((int)(12 * scale), (int)(6 * scale), (int)(12 * scale), (int)(6 * scale))
            };

            card.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(220, 224, 230), 1);
                e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
            };

            // Left: Enable checkbox + Name & Email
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
                Top = (int)(10 * scale)
            };

            var lblEmail = new Label
            {
                Text = string.IsNullOrEmpty(account.Email) ? "(No email specified)" : account.Email,
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                ForeColor = account.IsEnabled ? Color.FromArgb(70, 75, 82) : Color.FromArgb(160, 160, 160),
                AutoSize = true,
                Left = textLeft,
                Top = (int)(32 * scale)
            };

            string providerTag = account.IsOutlookOAuth ? " [Outlook OAuth]" : "";
            var lblStatus = new Label
            {
                Text = $"{account.Host}:{account.Port}{providerTag} • Status: {FormatConnectionStatus(account.ConnectionStatus)}",
                Font = new Font("Segoe UI", 8.25F, FontStyle.Regular),
                ForeColor = account.ConnectionStatus.StartsWith("Connected", StringComparison.OrdinalIgnoreCase) ? Color.DarkGreen :
                            account.ConnectionStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase) ? Color.Red : Color.FromArgb(120, 120, 120),
                AutoSize = true,
                Left = textLeft,
                Top = (int)(54 * scale)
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

            // Right: Action buttons
            var pnlActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(0, (int)(14 * scale), 0, 0)
            };

            var btnTest = new Button
            {
                Text = "⚡ Test",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, 0, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            btnTest.Click += async (s, e) =>
            {
                btnTest.Enabled = false;
                lblStatus.ForeColor = Color.DarkOrange;
                lblStatus.Text = $"{account.Host}:{account.Port}{providerTag} • Status: Testing connection...";

                var (success, msg, unread) = await _imapService.TestConnectionAsync(account);
                account.ConnectionStatus = success ? $"Connected ({unread} unread)" : "Failed";
                account.ConnectionError = success ? null : msg;

                lblStatus.ForeColor = success ? Color.DarkGreen : Color.Red;
                lblStatus.Text = $"{account.Host}:{account.Port}{providerTag} • Status: {FormatConnectionStatus(account.ConnectionStatus)}";
                btnTest.Enabled = true;

                if (!success)
                {
                    MessageBox.Show(this, msg, "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            var btnEdit = new Button
            {
                Text = "✏️ Edit",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(10 * scale), (int)(4 * scale), (int)(10 * scale), (int)(4 * scale)),
                Margin = new Padding(0, 0, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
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
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Cursor = Cursors.Hand
            };
            btnDelete.Click += (s, e) =>
            {
                string msg = $"Are you sure you want to remove '{account.Name}' ({account.Email})?\nThis will remove it from %APPDATA%\\Kerkenez\\accounts.dat.";
                if (MessageBox.Show(this, msg, "Confirm Removal", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    var accounts = _configService.GetAccounts();
                    accounts.RemoveAll(a => a.Id == account.Id);
                    _configService.SaveAccounts(accounts);
                    _configService.Settings.AccountIds.Remove(account.Id);
                    _configService.SaveConfig();
                    LoadAccounts();
                    AccountsChanged?.Invoke();
                }
            };

            var actionTips = new ToolTip();
            actionTips.SetToolTip(btnTest, "Test connection");
            actionTips.SetToolTip(btnEdit, "Edit account settings");
            actionTips.SetToolTip(btnDelete, "Delete account");

            pnlActions.Controls.Add(btnTest);
            pnlActions.Controls.Add(btnEdit);
            pnlActions.Controls.Add(btnDelete);

            card.Controls.Add(chkEnabled);
            card.Controls.Add(lblName);
            card.Controls.Add(lblEmail);
            card.Controls.Add(lblStatus);
            card.Controls.Add(pnlActions);

            return card;
        }

        private void OnAddAccountClick(object? sender, EventArgs e)
        {
            using var dlg = new AddAccountDialog(_imapService);
            if (dlg.ShowDialog(this.FindForm()) == DialogResult.OK)
            {
                var accounts = _configService.GetAccounts();
                accounts.Add(dlg.ResultAccount);
                _configService.SaveAccounts(accounts);
                LoadAccounts();
                AccountsChanged?.Invoke();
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
            }

            LoadAccounts();
            _btnTestAll.Enabled = true;
        }
    }
}
