using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using KerkenezCalendar.Models;
using KerkenezCalendar.Services;
using KerkenezCalendar.Services.Cloud;
using KerkenezCalendar.UI.Controls;
using KerkenezCalendar.UI.Dialogs;
using KerkenezCalendar.UI.Tabs;

namespace KerkenezCalendar.UI
{
    public class MainForm : Form
    {
        private readonly CalendarConfigService _configService;
        private readonly CalendarEventService _eventService;
        private readonly CalendarSyncStore _syncStore;
        private readonly CloudCalendarSyncService _syncService;
        private readonly HashSet<string> _dismissedGooglePromptAccountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _isSyncing;

        // Lazy Google Calendar link prompt banner (allocated only when unlinked Gmail exists)
        private Panel? _pnlGoogleLinkBanner;
        private Label? _lblGoogleBannerText;
        private Button? _btnGoogleBannerConnect;
        private Action<string>? _logBusHandler;

        private SidebarNav _sidebar = null!;
        private Panel _contentPanel = null!;
        private StatusStrip _statusStrip = null!;
        private ToolStripStatusLabel _lblStatus = null!;
        private ToolStripStatusLabel _lblMetrics = null!;

        // Views
        private Panel _calendarTabContainer = null!;
        private SplitContainer _mainSplit = null!;
        private SplitContainer _middleSplit = null!;
        private MonthCalendarView _monthView = null!;
        private ChosenEventView _chosenEventView = null!;
        private DayEventsView _dayEventsView = null!;

        private AgendaView _agendaView = null!;
        private AccountsView _accountsView = null!;
        private SettingsView _settingsView = null!;
        private LogsView _logsView = null!;

        public MainForm(
            CalendarConfigService? configService = null,
            CalendarEventService? eventService = null,
            CalendarSyncStore? syncStore = null,
            CloudCalendarSyncService? syncService = null)
        {
            this.AutoScaleMode = AutoScaleMode.Dpi;

            _configService = configService ?? new CalendarConfigService();
            _eventService = eventService ?? new CalendarEventService(_configService);
            _syncStore = syncStore ?? new CalendarSyncStore();
            _syncService = syncService ?? new CloudCalendarSyncService(_configService, _eventService, _syncStore);

            InitializeComponent();
            WireEvents();

            _logBusHandler = msg => _logsView?.AppendLog(msg);
            CalendarLogBus.MessageLogged += _logBusHandler;

            foreach (var existing in CalendarLogBus.GetBufferedLogs())
            {
                _logsView.AppendLog(existing);
            }

            this.Shown += (s, e) =>
            {
                UpdateStatusMetrics();

                Log("[*] Kerkenez Calendar initialized (.NET 10 Win32)");
                Log($"[*] Configuration: Scaling {_configService.Settings.WindowWidthScale * 100:F0}% × {_configService.Settings.WindowHeightScale * 100:F0}%");

                var accounts = _configService.GetAccounts();
                Log($"[✓] Accounts: {accounts.Count} accounts loaded ({accounts.Count(a => a.IsEnabled)} active)");

                var events = _eventService.GetAllEvents();
                Log($"[✓] Calendar: {events.Count} events decrypted from events.dat");

                if (_configService.Settings.AlwaysKeepOn)
                {
                    CalendarDaemonHelper.StartDaemon();
                    Log("[✓] Background tray daemon is running");
                }
                else
                {
                    CalendarDaemonHelper.StopDaemon();
                    Log("[*] Background tray daemon is disabled");
                }

                CheckUnlinkedGmailAccountsLightweight();

                _ = RunCloudSyncAsync(silentIfNoneLinked: true);

                if (_configService.IsFirstInstallation)
                {
                    this.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            var res = MessageBox.Show(
                                this,
                                "Welcome to Kerkenez Calendar!\r\n\r\nWould you like to create shortcuts on your Desktop and Start Menu for easy access?",
                                "Kerkenez Calendar Shortcuts",
                                MessageBoxButtons.YesNo,
                                MessageBoxIcon.Question);

                            if (res == DialogResult.Yes)
                            {
                                bool ok = StartupRegistrationService.CreateShortcuts();
                                if (ok)
                                {
                                    UninstallRegistrationService.RegisterOrUpdate();
                                    Log("[✓] Shortcuts created on Desktop and Start Menu");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log($"[!] Shortcut prompt error: {ex.Message}");
                        }
                    }));
                }
            };
        }

        private void InitializeComponent()
        {
            this.Text = "Kerkenez Calendar";
            this.Icon = CalendarIconHelper.GetApplicationIcon();

            // Screen sizing matching Kerkenez Mail philosophy
            var currentScreen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            var workingArea = currentScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);

            double widthScale = _configService.Settings.WindowWidthScale > 0.1 ? _configService.Settings.WindowWidthScale : 0.65;
            double heightScale = _configService.Settings.WindowHeightScale > 0.1 ? _configService.Settings.WindowHeightScale : 0.65;

            int targetWidth = _configService.Settings.WindowWidth >= 960
                ? _configService.Settings.WindowWidth
                : (int)Math.Round(workingArea.Width * widthScale);
            int targetHeight = _configService.Settings.WindowHeight >= 540
                ? _configService.Settings.WindowHeight
                : (int)Math.Round(workingArea.Height * heightScale);

            targetWidth = Math.Clamp(targetWidth, 960, workingArea.Width);
            targetHeight = Math.Clamp(targetHeight, 540, workingArea.Height);

            this.MinimumSize = new Size(960, 540);
            this.Size = new Size(targetWidth, targetHeight);
            this.StartPosition = FormStartPosition.Manual;
            this.Location = new Point(
                workingArea.Left + Math.Max(0, (workingArea.Width - targetWidth) / 2),
                workingArea.Top + Math.Max(0, (workingArea.Height - targetHeight) / 2));
            this.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            this.BackColor = Color.FromArgb(248, 249, 250);

            float scale = this.DeviceDpi / 96f;

            // 1. Bottom Status Strip
            _statusStrip = new StatusStrip
            {
                Dock = DockStyle.Bottom,
                BackColor = Color.FromArgb(242, 244, 247),
                Font = new Font("Segoe UI", 8.5F),
                Height = (int)(26 * scale)
            };

            _lblStatus = new ToolStripStatusLabel
            {
                Text = "Ready",
                Spring = true,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(60, 65, 75)
            };

            _lblMetrics = new ToolStripStatusLabel
            {
                Text = "Today: 0 events",
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = Color.FromArgb(90, 95, 105),
                BorderSides = ToolStripStatusLabelBorderSides.Left,
                BorderStyle = Border3DStyle.Etched
            };

            _statusStrip.Items.AddRange(new ToolStripItem[] { _lblStatus, _lblMetrics });

            // 2. Left Collapsible Sidebar
            _sidebar = new SidebarNav();
            _sidebar.IsCollapsed = _configService.Settings.CollapseSidebarByDefault;
            _sidebar.TabChanged += (s, idx) => SwitchTab(idx);

            // 3. Central Content Panel
            _contentPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 249, 250)
            };

            // 4. Tab 0: Calendar Workspace (Month View + Chosen Event + That Day's Events)
            BuildCalendarTab(scale);

            // 5. Secondary Tabs
            _agendaView = new AgendaView(_eventService, _configService) { Dock = DockStyle.Fill, Visible = false };
            _agendaView.EventSelected += OnEventSelectedFromExternal;

            _accountsView = new AccountsView(_configService, _syncStore, _syncService, _eventService) { Dock = DockStyle.Fill, Visible = false };
            _accountsView.AccountsChanged += () =>
            {
                _syncStore.Reload();
                _monthView.RefreshCalendarGrid();
                _dayEventsView.ReloadEvents();
                _chosenEventView.RefreshDisplay();
                _agendaView.ReloadAgenda();
                Log("[*] Accounts updated from Accounts tab");
            };
            _settingsView = new SettingsView(_configService, _eventService) { Dock = DockStyle.Fill, Visible = false };
            _settingsView.SettingsSaved += () =>
            {
                _sidebar.IsCollapsed = _configService.Settings.CollapseSidebarByDefault;
                _monthView.RefreshCalendarGrid();
                Log("[*] Settings saved and applied");
            };

            _logsView = new LogsView { Dock = DockStyle.Fill, Visible = false };

            _contentPanel.Controls.Add(_calendarTabContainer);
            _contentPanel.Controls.Add(_agendaView);
            _contentPanel.Controls.Add(_accountsView);
            _contentPanel.Controls.Add(_settingsView);
            _contentPanel.Controls.Add(_logsView);

            this.Controls.Add(_contentPanel);
            this.Controls.Add(_sidebar);
            this.Controls.Add(_statusStrip);

            this.FormClosing += (s, e) =>
            {
                if (_logBusHandler != null)
                {
                    CalendarLogBus.MessageLogged -= _logBusHandler;
                    _logBusHandler = null;
                }

                _configService.Settings.WindowWidth = this.Width;
                _configService.Settings.WindowHeight = this.Height;
                _configService.SaveConfig();

                if (!_configService.Settings.AlwaysKeepOn)
                {
                    CalendarDaemonHelper.StopDaemon();
                }
            };
        }

        private void BuildCalendarTab(float scale)
        {
            _calendarTabContainer = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 249, 250)
            };

            // Two-column split layout matching EmailSummarizer / Kerkenez Mail:
            // MainSplit: Left/Middle = Month View (top) + Chosen Event (bottom), Right = That Day's Scheduled Events
            _mainSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                FixedPanel = FixedPanel.Panel2,
                SplitterWidth = 6,
                Padding = new Padding((int)(10 * scale))
            };

            // Left/Middle horizontal split: Top = Month View, Bottom = Chosen Event
            _middleSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterWidth = 6
            };

            _monthView = new MonthCalendarView(_eventService, _configService) { Dock = DockStyle.Fill };
            _chosenEventView = new ChosenEventView(_eventService, _configService) { Dock = DockStyle.Fill };
            _dayEventsView = new DayEventsView(_eventService, _configService) { Dock = DockStyle.Fill };

            _middleSplit.Panel1.Controls.Add(_monthView);
            _middleSplit.Panel2.Controls.Add(_chosenEventView);

            _mainSplit.Panel1.Controls.Add(_middleSplit);
            _mainSplit.Panel2.Controls.Add(_dayEventsView);

            _calendarTabContainer.Controls.Add(_mainSplit);

            // Initial Splitter Distances after layout
            this.Load += (s, e) =>
            {
                try
                {
                    int totalW = _mainSplit.Width;
                    int rightPanelW = Math.Max(280, (int)(320 * scale));
                    if (totalW > rightPanelW + 200)
                    {
                        _mainSplit.SplitterDistance = totalW - rightPanelW;
                    }

                    int middleH = _middleSplit.Height;
                    if (middleH > 300)
                    {
                        _middleSplit.SplitterDistance = (int)(middleH * 0.52); // 52% month grid, 48% chosen event
                    }

                    if (_middleSplit.Height > 320)
                    {
                        _middleSplit.Panel1MinSize = Math.Min((int)(160 * scale), _middleSplit.Height / 2);
                        _middleSplit.Panel2MinSize = Math.Min((int)(140 * scale), _middleSplit.Height / 2);
                    }
                }
                catch { }
            };
        }

        private void WireEvents()
        {
            // When day clicked in month view -> update day events list and chosen event date context
            _monthView.DateSelected += date =>
            {
                _dayEventsView.SetDate(date);
                _chosenEventView.SetDateContext(date);
                UpdateStatusMetrics();
            };

            // When double click in month view -> open add event dialog
            _monthView.CreateEventRequested += date => OpenCreateEventDialog(date);

            // When user clicks 'Add Event' in day events view -> open add event dialog
            _dayEventsView.AddEventRequested += date => OpenCreateEventDialog(date);

            // When user selects an event from that day's schedule -> show in chosen event inspector
            _dayEventsView.EventSelected += ev =>
            {
                _chosenEventView.SetEvent(ev);
            };

            // When user double clicks an event card -> edit event
            _dayEventsView.EditEventRequested += ev => OpenEditEventDialog(ev);

            // When user clicks Edit button in chosen event view
            _chosenEventView.EditRequested += ev => OpenEditEventDialog(ev);

            // Month view sync and context actions
            _monthView.SyncAccountsRequested += OnSyncAccountsRequested;
            _monthView.EditEventRequested += ev => OpenEditEventDialog(ev);
            _monthView.DeleteEventRequested += ev => ConfirmAndDeleteEvent(ev);

            // Day events view delete
            _dayEventsView.DeleteEventRequested += ev => ConfirmAndDeleteEvent(ev);

            // Chosen event view delete & quick-add push
            _chosenEventView.DeleteRequested += ev => ConfirmAndDeleteEvent(ev);
            _chosenEventView.QuickEventAdded += ev =>
            {
                if (!string.IsNullOrWhiteSpace(ev.AccountId))
                {
                    _ = PushCreatedEventAsync(ev);
                }
            };

            // Agenda view actions
            _agendaView.EditRequested += ev => OpenEditEventDialog(ev);
            _agendaView.DeleteRequested += ev => ConfirmAndDeleteEvent(ev);
            _agendaView.AddEventRequested += () => OpenCreateEventDialog(DateTime.Today);

            // Event service updates
            _eventService.EventsChanged += () =>
            {
                if (this.IsHandleCreated)
                {
                    this.BeginInvoke(new Action(UpdateStatusMetrics));
                }
            };

            // Settings updates (instantly reload all views with new time format, first day of week, etc.)
            _settingsView.SettingsSaved += () =>
            {
                _monthView.RefreshCalendarGrid();
                _dayEventsView.ReloadEvents();
                _chosenEventView.RefreshDisplay();
                _agendaView.ReloadAgenda();
                UpdateStatusMetrics();
            };
        }

        private async void OnSyncAccountsRequested()
        {
            await RunCloudSyncAsync(silentIfNoneLinked: false);
        }

        private async Task RunCloudSyncAsync(bool silentIfNoneLinked)
        {
            if (_isSyncing) return;
            _isSyncing = true;

            try
            {
                _configService.LoadConfig();
                _syncStore.Reload();

                if (!silentIfNoneLinked)
                {
                    _lblStatus.Text = "Syncing cloud calendars...";
                }

                var summary = await _syncService.SyncAllAccountsAsync();

                _eventService.LoadEvents();
                RefreshAllCalendarViews();

                if (summary.LinkedAccountsCount == 0)
                {
                    if (!silentIfNoneLinked)
                    {
                        var accounts = _configService.GetAccounts();
                        int activeAccounts = accounts.Count(a => a.IsEnabled);
                        int totalEvents = _eventService.GetAllEvents().Count;
                        _lblStatus.Text = $"No cloud calendars linked • {activeAccounts} email account(s) • {totalEvents} local event(s)";
                    }
                }
                else
                {
                    _lblStatus.Text = summary.FailedAccounts > 0
                        ? $"Cloud sync finished with warnings • {summary.SyncedAccounts} ok, {summary.FailedAccounts} failed • pulled {summary.TotalPulled}, pushed {summary.TotalPushed}"
                        : $"Cloud sync complete • {summary.SyncedAccounts} account(s) • pulled {summary.TotalPulled}, pushed {summary.TotalPushed}";
                }
            }
            catch (Exception ex)
            {
                Log($"[!] Cloud sync error: {ex.Message}");
                if (!silentIfNoneLinked)
                {
                    _lblStatus.Text = $"Sync error: {ex.Message}";
                }
            }
            finally
            {
                _isSyncing = false;
            }
        }

        private void RefreshAllCalendarViews()
        {
            if (this.IsDisposed) return;
            if (this.InvokeRequired)
            {
                this.BeginInvoke(new Action(RefreshAllCalendarViews));
                return;
            }

            _monthView.RefreshCalendarGrid();
            _dayEventsView.ReloadEvents();
            _chosenEventView.RefreshDisplay();
            _agendaView.ReloadAgenda();
            UpdateStatusMetrics();
        }

        private List<EmailAccount> GetUnlinkedGmailAccounts()
        {
            return _configService.GetAccounts()
                .Where(a => a.IsEnabled &&
                            CalendarSyncStore.IsGmailAccount(a) &&
                            !_syncStore.HasLinkedGoogleCalendar(a.Id) &&
                            !_dismissedGooglePromptAccountIds.Contains(a.Id))
                .ToList();
        }

        /// <summary>
        /// Lightweight check executed when the app opens or returns to the Calendar tab.
        /// Allocates the link banner lazily only when at least one enabled Gmail account lacks
        /// a linked Google Calendar token in calendar_sync.dat.
        /// </summary>
        private void CheckUnlinkedGmailAccountsLightweight()
        {
            try
            {
                _syncStore.Reload();
                var unlinked = GetUnlinkedGmailAccounts();
                if (unlinked.Count == 0)
                {
                    if (_pnlGoogleLinkBanner != null)
                    {
                        _pnlGoogleLinkBanner.Visible = false;
                    }
                    return;
                }

                EnsureGoogleLinkBannerCreated();
                string emailsPreview = string.Join(", ", unlinked.Take(3).Select(a => a.Email));
                if (unlinked.Count > 3) emailsPreview += $" +{unlinked.Count - 3} more";

                _lblGoogleBannerText!.Text =
                    $"Google Calendar is not linked for {unlinked.Count} Gmail account{(unlinked.Count == 1 ? "" : "s")} ({emailsPreview}). Sign in via browser to enable two-way calendar sync.";
                _pnlGoogleLinkBanner!.Visible = true;
                _pnlGoogleLinkBanner.BringToFront();
                _mainSplit.BringToFront();
            }
            catch (Exception ex)
            {
                Log($"[!] Google Calendar link check error: {ex.Message}");
            }
        }

        private void EnsureGoogleLinkBannerCreated()
        {
            if (_pnlGoogleLinkBanner != null) return;

            float scale = this.DeviceDpi / 96f;
            _pnlGoogleLinkBanner = new Panel
            {
                Dock = DockStyle.Top,
                Height = (int)(40 * scale),
                BackColor = Color.FromArgb(255, 248, 225),
                Padding = new Padding((int)(12 * scale), (int)(5 * scale), (int)(12 * scale), (int)(5 * scale)),
                Visible = false
            };

            _pnlGoogleLinkBanner.Paint += (s, e) =>
            {
                using var p = new Pen(Color.FromArgb(240, 210, 140), 1);
                e.Graphics.DrawLine(p, 0, _pnlGoogleLinkBanner.Height - 1, _pnlGoogleLinkBanner.Width, _pnlGoogleLinkBanner.Height - 1);
            };

            var btnFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoSize = true,
                Margin = new Padding(0)
            };

            _btnGoogleBannerConnect = new Button
            {
                Text = "🔗 Connect Google Calendar",
                UseMnemonic = false,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(8 * scale), (int)(2 * scale), (int)(8 * scale), (int)(2 * scale)),
                Margin = new Padding(0, 0, (int)(6 * scale), 0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnGoogleBannerConnect.Click += (s, e) =>
            {
                _sidebar.SelectedIndex = 2; // Open Accounts tab and highlight unlinked Connect Calendar buttons
                this.BeginInvoke(new Action(() => _accountsView.HighlightUnlinkedCalendarButtons(waves: 3)));
            };

            var btnLater = new Button
            {
                Text = "Later",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding((int)(8 * scale), (int)(2 * scale), (int)(8 * scale), (int)(2 * scale)),
                Margin = new Padding(0),
                FlatStyle = FlatStyle.System,
                Font = new Font("Segoe UI", 8.5F),
                Cursor = Cursors.Hand
            };
            btnLater.Click += (s, e) =>
            {
                foreach (var acc in GetUnlinkedGmailAccounts())
                {
                    _dismissedGooglePromptAccountIds.Add(acc.Id);
                }
                if (_pnlGoogleLinkBanner != null) _pnlGoogleLinkBanner.Visible = false;
            };

            btnFlow.Controls.Add(_btnGoogleBannerConnect);
            btnFlow.Controls.Add(btnLater);

            _lblGoogleBannerText = new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(110, 70, 0),
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular)
            };

            _pnlGoogleLinkBanner.Controls.Add(_lblGoogleBannerText);
            _pnlGoogleLinkBanner.Controls.Add(btnFlow);

            _calendarTabContainer.Controls.Add(_pnlGoogleLinkBanner);
            _mainSplit.BringToFront();
        }

        private async Task PushCreatedEventAsync(CalendarEvent ev)
        {
            var (_, msg) = await _syncService.PushEventCreatedAsync(ev);
            if (!this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    if (_chosenEventView.CurrentEvent?.Id == ev.Id)
                    {
                        var refreshed = _eventService.GetEventById(ev.Id) ?? ev;
                        _chosenEventView.SetEvent(refreshed);
                    }
                    _lblStatus.Text = msg;
                }));
            }
        }

        private async Task PushUpdatedEventAsync(
            CalendarEvent ev,
            string? prevAccountId,
            string? prevRemoteCalId,
            string? prevRemoteEventId,
            string? prevRemoteHref,
            string? prevProvider)
        {
            var (_, msg) = await _syncService.PushEventUpdatedAsync(
                ev, prevAccountId, prevRemoteCalId, prevRemoteEventId, prevRemoteHref, prevProvider);
            if (!this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    if (_chosenEventView.CurrentEvent?.Id == ev.Id)
                    {
                        var refreshed = _eventService.GetEventById(ev.Id) ?? ev;
                        _chosenEventView.SetEvent(refreshed);
                    }
                    _lblStatus.Text = msg;
                }));
            }
        }

        private async Task PushDeletedEventAsync(CalendarEvent ev)
        {
            var (_, msg) = await _syncService.PushEventDeletedAsync(ev);
            if (!this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    _lblStatus.Text = msg;
                }));
            }
        }

        private void ConfirmAndDeleteEvent(CalendarEvent ev)
        {
            if (ev.IsReadOnly)
            {
                MessageBox.Show(this, "This event belongs to a read-only calendar and cannot be deleted.", "Read-Only Calendar", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string targetId = (!string.IsNullOrEmpty(ev.MasterEventId)) ? ev.MasterEventId : ev.Id;
            CalendarEvent snapshot = _eventService.GetEventById(targetId) ?? ev;
            string prompt = (ev.IsVirtualOccurrence || ev.IsRecurring)
                ? $"'{ev.Title}' is a recurring event. Are you sure you want to delete this event series?"
                : $"Are you sure you want to delete '{ev.Title}'?";

            var res = MessageBox.Show(this, prompt, "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (res == DialogResult.Yes)
            {
                _eventService.DeleteEvent(targetId);
                if (_chosenEventView.CurrentEvent?.Id == ev.Id || _chosenEventView.CurrentEvent?.Id == targetId)
                {
                    _chosenEventView.SetEvent(null);
                }
                _dayEventsView.ReloadEvents();
                _monthView.RefreshCalendarGrid();
                _agendaView.ReloadAgenda();
                UpdateStatusMetrics();

                if (!string.IsNullOrWhiteSpace(snapshot.AccountId) && !string.IsNullOrWhiteSpace(snapshot.RemoteEventId))
                {
                    _ = PushDeletedEventAsync(snapshot);
                }
            }
        }

        private void OnEventSelectedFromExternal(CalendarEvent ev)
        {
            _sidebar.SelectedIndex = 0; // Switch to Calendar tab
            _monthView.SelectDate(ev.StartDate);
            _dayEventsView.SelectEvent(ev);
            _chosenEventView.SetEvent(ev);
        }

        private void OpenCreateEventDialog(DateTime date)
        {
            using var dlg = new EventEditDialog(_configService, null, date);
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _eventService.AddEvent(dlg.ResultEvent);
                _monthView.RefreshCalendarGrid();
                _dayEventsView.ReloadEvents();
                _chosenEventView.SetEvent(dlg.ResultEvent);
                _agendaView.ReloadAgenda();
                UpdateStatusMetrics();

                if (!string.IsNullOrWhiteSpace(dlg.ResultEvent.AccountId))
                {
                    _ = PushCreatedEventAsync(dlg.ResultEvent);
                }
            }
        }

        private void OpenEditEventDialog(CalendarEvent ev)
        {
            CalendarEvent targetEvent = ev;
            if (ev.IsVirtualOccurrence && !string.IsNullOrEmpty(ev.MasterEventId))
            {
                var master = _eventService.GetAllEvents().FirstOrDefault(e => e.Id == ev.MasterEventId);
                if (master != null)
                {
                    targetEvent = master;
                }
            }

            string? prevAccountId = targetEvent.AccountId;
            string? prevRemoteCalId = targetEvent.RemoteCalendarId;
            string? prevRemoteEventId = targetEvent.RemoteEventId;
            string? prevRemoteHref = targetEvent.RemoteHref;
            string? prevProvider = targetEvent.Provider;

            using var dlg = new EventEditDialog(_configService, targetEvent);
            var res = dlg.ShowDialog(this);
            if (res == DialogResult.OK)
            {
                _eventService.UpdateEvent(dlg.ResultEvent);
                _monthView.RefreshCalendarGrid();
                _dayEventsView.ReloadEvents();
                _chosenEventView.SetEvent(dlg.ResultEvent);
                _agendaView.ReloadAgenda();
                UpdateStatusMetrics();

                if (!string.IsNullOrWhiteSpace(dlg.ResultEvent.AccountId) || !string.IsNullOrWhiteSpace(prevRemoteEventId))
                {
                    _ = PushUpdatedEventAsync(dlg.ResultEvent, prevAccountId, prevRemoteCalId, prevRemoteEventId, prevRemoteHref, prevProvider);
                }
            }
            else if (res == DialogResult.Abort)
            {
                string targetId = (!string.IsNullOrEmpty(targetEvent.MasterEventId)) ? targetEvent.MasterEventId : targetEvent.Id;
                _eventService.DeleteEvent(targetId);
                if (_chosenEventView.CurrentEvent?.Id == ev.Id || _chosenEventView.CurrentEvent?.Id == targetId)
                {
                    _chosenEventView.SetEvent(null);
                }
                _dayEventsView.ReloadEvents();
                _monthView.RefreshCalendarGrid();
                _agendaView.ReloadAgenda();
                UpdateStatusMetrics();

                if (!string.IsNullOrWhiteSpace(prevAccountId) && !string.IsNullOrWhiteSpace(prevRemoteEventId))
                {
                    _ = PushDeletedEventAsync(targetEvent);
                }
            }
        }

        private void SwitchTab(int index)
        {
            _calendarTabContainer.Visible = (index == 0);
            _agendaView.Visible = (index == 1);
            _accountsView.Visible = (index == 2);
            _settingsView.Visible = (index == 3);
            _logsView.Visible = (index == 4);

            if (index == 0) CheckUnlinkedGmailAccountsLightweight();
            if (index == 1) _agendaView.ReloadAgenda();
            if (index == 2) _accountsView.LoadAccounts();
            if (index != 2) _accountsView.StopConnectButtonPulse();
        }

        public void Log(string message)
        {
            CalendarLogBus.Log(message);
        }

        private void UpdateStatusStrip(string status, string metrics)
        {
            _lblStatus.Text = status;
            _lblMetrics.Text = metrics;
        }

        private void UpdateStatusMetrics()
        {
            int countToday = _eventService.GetEventsForDate(DateTime.Today).Count;
            var next = _eventService.GetNextUpcomingReminder(DateTime.Now);

            string metrics = next != null
                ? $"Next reminder: {next.Title} ({next.GetTimeRangeDisplayText(_configService.Settings.TimeFormat24Hour)})"
                : $"Today: {countToday} event{(countToday == 1 ? "" : "s")}";

            UpdateStatusStrip("Ready", metrics);
        }

        public void ApplyConfiguredLayout(bool resetPosition = false)
        {
            var currentScreen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
            var workingArea = currentScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);

            double widthScale = _configService.Settings.WindowWidthScale > 0.1 ? _configService.Settings.WindowWidthScale : 0.60;
            double heightScale = _configService.Settings.WindowHeightScale > 0.1 ? _configService.Settings.WindowHeightScale : 0.56;

            int targetWidth = (int)Math.Round(workingArea.Width * widthScale);
            int targetHeight = (int)Math.Round(workingArea.Height * heightScale);

            targetWidth = Math.Clamp(targetWidth, 960, workingArea.Width);
            targetHeight = Math.Clamp(targetHeight, 540, workingArea.Height);

            this.Size = new Size(targetWidth, targetHeight);
            if (resetPosition)
            {
                this.Location = new Point(
                    workingArea.Left + Math.Max(0, (workingArea.Width - targetWidth) / 2),
                    workingArea.Top + Math.Max(0, (workingArea.Height - targetHeight) / 2));
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x04C8) // Custom message from daemon to re-apply layout
            {
                _configService.LoadConfig();
                ApplyConfiguredLayout(true);
                _sidebar.IsCollapsed = _configService.Settings.CollapseSidebarByDefault;
                return;
            }
            base.WndProc(ref m);
        }

    }
}
