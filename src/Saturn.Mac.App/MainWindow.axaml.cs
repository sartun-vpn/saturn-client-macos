using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Styling;
using Avalonia.Threading;
using Saturn.AppLogic;
using Saturn.Core.Models;
using Saturn.Core.Utils;
using Saturn.Mac.App.Services;
using Saturn.Presentation;
using Saturn.Presentation.ViewModels;

namespace Saturn.Mac.App;

public partial class MainWindow : Window
{
    private static readonly string[] TabKeys = UiContract.Sections.Select(section => section.Key).ToArray();
    private readonly MainViewModel _main;
    private readonly RadialGradientBrush _ambientBrush;
    private readonly GradientStop _ambientStop0 = new(Color.Parse("#2C5B8DEF"), 0);
    private Color _lastGlowColor = Color.Parse("#2C5B8DEF");
    private string _activePageKey = "dashboard";
    private bool _dark = true;
    private bool _initializingToggles = true;
    private bool _initializingLogs;
    private int _serversRenderPending;
    private int _rulesRenderPending;
    private int _logsRenderPending;
    private DispatcherTimer? _statusTimer;

    public MainWindow() : this(MacAppServices.Main) { }

    public MainWindow(MainViewModel main)
    {
        InitializeComponent();
        _main = main;

        ModeAppsBtn.Content = $"🌐 {UiContract.Texts.AppsAndWeb}";
        ModeAllBtn.Content = $"💻 {UiContract.Texts.WholeDevice}";
        PasteQuickBtn.Content = $"📋 {UiContract.Texts.PasteLink}";
        ToolTip.SetTip(PasteLinkBtn, UiContract.Texts.PasteLink);

        AutomationProperties.SetName(NavHome, UiContract.GetSection("dashboard").Title);
        AutomationProperties.SetName(NavServers, UiContract.GetSection("servers").Title);
        AutomationProperties.SetName(NavRouting, UiContract.GetSection("routing").Title);
        AutomationProperties.SetName(NavLogs, UiContract.GetSection("logs").Title);
        AutomationProperties.SetName(NavSettings, UiContract.GetSection("settings").Title);
        AutomationProperties.SetName(ModeAppsBtn, UiContract.Texts.AppsAndWeb);
        AutomationProperties.SetName(ModeAllBtn, UiContract.Texts.WholeDevice);
        AutomationProperties.SetName(PasteQuickBtn, UiContract.Texts.PasteLink);
        AutomationProperties.SetName(PasteLinkBtn, UiContract.Texts.PasteLink);

        DefaultTransportCombo.ItemsSource = _main.Settings.TransportOptions;

        ProxyPortBox.KeyDown += PortBox_KeyDown;
        EnginePortBox.KeyDown += PortBox_KeyDown;

        _ambientBrush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.68, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.62, RelativeUnit.Relative),
            GradientStops = { _ambientStop0, new GradientStop(Colors.Transparent, 1) }
        };
        AmbientGlow.Background = _ambientBrush;
        ConfigurePageTransitions(HomePage, ServersPage, RoutingPage, LogsPage, SettingsPage);

        _main.PropertyChanged += OnMainPropertyChanged;
        _main.Dashboard.PropertyChanged += OnDashboardPropertyChanged;
        _main.Settings.PropertyChanged += OnSettingsPropertyChanged;
        _main.Logs.PropertyChanged += OnLogsPropertyChanged;
        _main.Servers.Items.CollectionChanged += OnServersCollectionChanged;
        _main.Routing.Rules.CollectionChanged += OnRulesCollectionChanged;
        _main.Logs.Entries.CollectionChanged += OnLogsCollectionChanged;

        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        Closed += OnWindowClosed;

        RefreshSettingsInfo();
        SyncEffectiveTheme();
        ApplyThemePalette();
        RefreshAll();
    }

    private void PortBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ReferenceEquals(sender, ProxyPortBox)) CommitProxyPort();
        else if (ReferenceEquals(sender, EnginePortBox)) CommitEnginePort();
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage) &&
                !string.Equals(_main.CurrentNav.Key, _activePageKey, StringComparison.Ordinal))
            {
                ShowPage(_main.CurrentNav.Key);
                return;
            }
            RefreshAll();
        });
    }

    private void OnDashboardPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.UIThread.Post(RefreshDashboard);

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            RefreshSettingsInfo(forcePortSync: e.PropertyName == nameof(SettingsViewModel.ProxyPortText) ||
                                               e.PropertyName == nameof(SettingsViewModel.EnginePortText));
            if (e.PropertyName == nameof(SettingsViewModel.ThemeIndex))
            {
                SyncEffectiveTheme();
                ApplyThemePalette();
            }
        });

    private void OnLogsPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        ScheduleRenderLogs();

    private void OnServersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleRenderServers();

    private void OnRulesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleRenderRules();

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        ScheduleRenderLogs();

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        SyncEffectiveTheme();
        ApplyThemePalette();
        RefreshAll();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        _main.PropertyChanged -= OnMainPropertyChanged;
        _main.Dashboard.PropertyChanged -= OnDashboardPropertyChanged;
        _main.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _main.Logs.PropertyChanged -= OnLogsPropertyChanged;
        _main.Servers.Items.CollectionChanged -= OnServersCollectionChanged;
        _main.Routing.Rules.CollectionChanged -= OnRulesCollectionChanged;
        _main.Logs.Entries.CollectionChanged -= OnLogsCollectionChanged;
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        Closed -= OnWindowClosed;
    }

    /// <summary>Shows a non-blocking banner above the active page and hides it automatically.</summary>
    public void ShowStatus(string message, bool error = false, bool warning = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Dispatcher.UIThread.Post(() =>
        {
            StatusBannerText.Text = message;
            StatusBanner.BorderBrush = new SolidColorBrush(Color.Parse(
                error ? UiContract.Palette.Danger
                : warning ? UiContract.Palette.Warning
                : UiContract.Palette.Success));
            StatusBanner.IsVisible = true;
            _statusTimer?.Stop();
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(error ? 8 : 6) };
            _statusTimer.Tick += (_, _) =>
            {
                _statusTimer?.Stop();
                StatusBanner.IsVisible = false;
            };
            _statusTimer.Start();
        });
    }

    public void ShowInviteStatus(InviteResult result)
    {
        var name = string.IsNullOrWhiteSpace(result.Profile?.Name) ? "Profile" : result.Profile!.Name;
        if (!result.ProfileSaved)
        {
            ShowStatus("Import failed: " + Humanize.FriendlyError(result.Error ?? result.Message), error: true);
            return;
        }
        if (result.Revoked)
        {
            ShowStatus($"Link revoked. \"{name}\" was kept, but connecting is blocked until a new link is added. {result.Error}",
                error: true);
            return;
        }
        if (result.Error != null)
        {
            ShowStatus($"\"{name}\" was saved, but the link could not be loaded yet. {result.Error}", error: true);
            return;
        }
        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            ShowStatus($"\"{name}\" updated. {result.Warning}", warning: true);
            return;
        }
        var verb = result.Created ? "added" : "updated";
        var subscription = result.SubscriptionRefreshed ? " Subscription loaded." : "";
        ShowStatus($"\"{name}\" {verb}.{subscription}", error: false);
    }

    private void ScheduleRenderServers()
    {
        if (Interlocked.CompareExchange(ref _serversRenderPending, 1, 0) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Interlocked.Exchange(ref _serversRenderPending, 0) == 0) return;
            if (_activePageKey == "servers") RenderServers();
        });
    }

    private void ScheduleRenderRules()
    {
        if (Interlocked.CompareExchange(ref _rulesRenderPending, 1, 0) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Interlocked.Exchange(ref _rulesRenderPending, 0) == 0) return;
            if (_activePageKey == "routing") RenderRules();
        });
    }

    private void ScheduleRenderLogs()
    {
        if (Interlocked.CompareExchange(ref _logsRenderPending, 1, 0) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Interlocked.Exchange(ref _logsRenderPending, 0) == 0) return;
            if (_activePageKey == "logs") RenderLogs();
        });
    }

    private void SyncEffectiveTheme()
    {
        var effectiveVariant = Application.Current?.ActualThemeVariant ?? ActualThemeVariant;
        _dark = effectiveVariant != ThemeVariant.Light;
    }

    private Color FgPrimary => Color.Parse(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight);
    private Color FgSecondary => Color.Parse(_dark ? UiContract.Palette.TextSecondary : "#455875");
    private Color FgMuted => Color.Parse(_dark ? UiContract.Palette.TextMuted : "#64748B");
    private Color CardBg => Color.Parse(_dark ? "#AD131D31" : "#E8FFFFFF");

    private void ApplyThemePalette()
    {
        ThemeBtn.Content = _dark ? "☀" : "🌙";
        ToolTip.SetTip(ThemeBtn, _dark ? "Light theme" : "Dark theme");
        Orb.IsLightTheme = !_dark;
    }

    private static void ConfigurePageTransitions(params Control[] pages)
    {
        foreach (var page in pages)
        {
            page.Transitions =
            [
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() }
            ];
        }
    }

    private void RefreshAll()
    {
        HeaderTitle.Text = _main.CurrentNav.Key == "dashboard" ? "Saturn" : _main.CurrentTitle;

        var glowColor = _main.SidebarState switch
        {
            ConnectionState.Connected => Color.Parse("#3610D99B"),
            ConnectionState.Connecting or ConnectionState.Reconnecting => Color.Parse("#2EFBBF24"),
            ConnectionState.Error => Color.Parse("#2CFB7185"),
            _ => Color.Parse("#2C5B8DEF"),
        };
        if (glowColor != _lastGlowColor)
        {
            _lastGlowColor = glowColor;
            _ambientStop0.Color = glowColor;
        }

        RefreshDashboard();
        RefreshSettingsInfo();
        if (_activePageKey == "servers") RenderServers();
        else if (_activePageKey == "routing") RenderRules();
        else if (_activePageKey == "logs") RenderLogs();
    }

    private void RefreshSettingsInfo(bool forcePortSync = false)
    {
        _initializingToggles = true;
        try
        {
            var themeIdx = Math.Clamp(_main.Settings.ThemeIndex, 0, 2);
            if (ThemeCombo.SelectedIndex != themeIdx)
                ThemeCombo.SelectedIndex = themeIdx;

            StartupToggle.IsChecked = _main.Settings.LaunchAtStartup;
            ReconnectToggle.IsChecked = _main.Settings.AutoReconnect;
            SystemProxyToggle.IsChecked = _main.Settings.EnableSystemProxy;
            KillSwitchToggle.IsChecked = _main.Settings.KillSwitch;
            StealthToggle.IsChecked = _main.Settings.StealthMode;
            AutoRefreshSubsToggle.IsChecked = _main.Settings.AutoRefreshSubscriptions;

            var transportCount = _main.Settings.TransportOptions.Count;
            if (transportCount > 0)
            {
                var transportIdx = Math.Clamp(_main.Settings.DefaultTransportIndex, 0, transportCount - 1);
                if (DefaultTransportCombo.SelectedIndex != transportIdx)
                    DefaultTransportCombo.SelectedIndex = transportIdx;
            }

            if (forcePortSync || !ProxyPortBox.IsFocused)
                ProxyPortBox.Text = _main.Settings.Settings.ProxyPort.ToString();
            if (forcePortSync || !EnginePortBox.IsFocused)
                EnginePortBox.Text = _main.Settings.Settings.EngineSocksPort.ToString();

            EngineInfoText.Text = string.IsNullOrWhiteSpace(_main.Settings.EngineVersion)
                ? _main.Settings.EngineStatus
                : $"{_main.Settings.EngineStatus} · {_main.Settings.EngineVersion}";
            DownloadStatusText.Text = _main.Settings.DownloadStatus;
            DownloadStatusText.IsVisible = _main.Settings.IsDownloading || !string.IsNullOrWhiteSpace(_main.Settings.DownloadStatus);
            UpdateEngineBtn.IsEnabled = !_main.Settings.IsDownloading;
            VersionText.Text = _main.Settings.Version;
        }
        finally
        {
            _initializingToggles = false;
        }
    }

    private void RefreshDashboard()
    {
        var d = _main.Dashboard;
        Orb.State = d.State;
        Orb.HasProfile = d.HasProfile;
        Orb.IsLightTheme = !_dark;
        OrbGlyph.Text = !d.HasProfile ? "+" : d.State switch
        {
            ConnectionState.Connected => "✓",
            ConnectionState.Connecting or ConnectionState.Reconnecting => "↻",
            ConnectionState.Error => "!",
            _ => "⏻",
        };
        AutomationProperties.SetName(Orb, d.HasProfile ? d.FriendlyConnectLabel : UiContract.Texts.AddServer);

        TopCapsule.IsVisible = d.HasProfile;
        PasteQuickBtn.IsVisible = !d.HasProfile;
        TelemetryCapsule.IsVisible = d.IsConnected;

        HeroName.Text = d.CurrentName;
        HeroInitial.Text = d.CurrentInitial;
        StatusTitle.Text = d.HeroTitle;
        StatusHint.Text = d.HeroHint;
        StatDown.Text = $"↓ {d.SpeedDown}";
        StatUp.Text = $"↑ {d.SpeedUp}";
        StatPing.Text = $"• {d.LatencyText}";
        StatTime.Text = $"⏱ {d.SessionTime}";

        SetActive(ModeAppsBtn, d.IsProxyMode);
        SetActive(ModeAllBtn, !d.IsProxyMode);
    }

    private void RenderServers()
    {
        Interlocked.Exchange(ref _serversRenderPending, 0);
        ServersListPanel.Children.Clear();
        if (_main.Servers.IsEmpty)
        {
            var emptyBox = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(0, 48, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            emptyBox.Children.Add(new TextBlock
            {
                Text = $"{_main.Servers.EmptyTitle}\n{_main.Servers.EmptyHint}",
                Foreground = new SolidColorBrush(FgMuted),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            var emptyPasteBtn = new Button
            {
                Content = $"📋 {UiContract.Texts.PasteLink}",
                Padding = new Thickness(18, 10),
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.Parse(UiContract.Palette.Accent)),
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            AutomationProperties.SetName(emptyPasteBtn, UiContract.Texts.PasteLink);
            emptyPasteBtn.Click += (_, _) => _main.Servers.ImportClipboardCommand.Execute(null);
            emptyBox.Children.Add(emptyPasteBtn);
            ServersListPanel.Children.Add(emptyBox);
            return;
        }
        foreach (var item in _main.Servers.Items)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(item.IsConnected
                    ? Color.Parse(_dark ? "#10332C" : "#D9F7ED")
                    : item.IsActive
                        ? Color.Parse(_dark ? "#1B2E52" : "#E2ECFF")
                        : CardBg),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(12, 10),
            };
            var card = new StackPanel { Spacing = 8 };
            var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var avatar = new Border
            {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.Parse(item.IsConnected ? "#10D99B" : "#5B8DEF")),
                Child = new TextBlock
                {
                    Text = item.Initial, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            var infoStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(11, 0, 8, 0),
                Spacing = 1,
            };
            infoStack.Children.Add(new TextBlock
            {
                Text = item.Name, FontWeight = FontWeight.SemiBold, FontSize = 13.5,
                Foreground = new SolidColorBrush(FgPrimary),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            infoStack.Children.Add(new TextBlock
            {
                Text = item.HasSubscription ? $"{item.Host} · {item.LastRefreshText}" : item.Host,
                FontSize = 11,
                Foreground = new SolidColorBrush(FgMuted),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var ping = new TextBlock
            {
                Text = item.HasPing ? $"● {item.PingText}" : "",
                FontSize = 11, Foreground = new SolidColorBrush(FgSecondary),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(infoStack, 1);
            Grid.SetColumn(ping, 2);
            topGrid.Children.Add(avatar);
            topGrid.Children.Add(infoStack);
            topGrid.Children.Add(ping);

            var btnBg = new SolidColorBrush(Color.Parse(_dark ? "#212F4E" : "#DCE7F7"));
            var btnFg = new SolidColorBrush(FgPrimary);

            Button MakeActionBtn(string content, string tip, string a11yName)
            {
                var btn = new Button
                {
                    Content = content,
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(15),
                    Background = btnBg,
                    Foreground = btnFg,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(0),
                };
                ToolTip.SetTip(btn, tip);
                AutomationProperties.SetName(btn, a11yName);
                return btn;
            }

            var useBtn = MakeActionBtn("▶", "Select server", $"Select {item.Name}");
            var pingBtn = MakeActionBtn("⚡", "Ping server", $"Ping {item.Name}");
            var refreshBtn = MakeActionBtn("↻", "Refresh subscription", $"Refresh {item.Name}");
            var copyBtn = MakeActionBtn("⧉", "Copy link", $"Copy link for {item.Name}");
            var editBtn = MakeActionBtn("✎", "Edit server", $"Edit {item.Name}");
            var delBtn = new Button
            {
                Content = "✕",
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.Parse(_dark ? "#3D1C26" : "#FDE6EC")),
                Foreground = new SolidColorBrush(Color.Parse("#FB7185")),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(0),
            };
            ToolTip.SetTip(delBtn, "Delete server");
            AutomationProperties.SetName(delBtn, $"Delete {item.Name}");

            var captured = item;
            useBtn.Click += (_, _) => { _main.Servers.Select(captured); ShowPage("dashboard"); };
            pingBtn.Click += (_, _) => _main.Servers.PingCommand.Execute(captured);
            refreshBtn.Click += (_, _) => _main.Servers.RefreshCommand.Execute(captured);
            copyBtn.Click += (_, _) => _main.Servers.CopyLinkCommand.Execute(captured);
            editBtn.Click += (_, _) => _main.Servers.EditCommand.Execute(captured);
            delBtn.Click += (_, _) => _main.Servers.DeleteCommand.Execute(captured);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 6,
            };
            actions.Children.Add(useBtn);
            actions.Children.Add(pingBtn);
            actions.Children.Add(refreshBtn);
            actions.Children.Add(copyBtn);
            actions.Children.Add(editBtn);
            actions.Children.Add(delBtn);

            card.Children.Add(topGrid);
            card.Children.Add(actions);
            row.Child = card;
            ServersListPanel.Children.Add(row);
        }
    }

    private void RenderRules()
    {
        Interlocked.Exchange(ref _rulesRenderPending, 0);
        RulesListPanel.Children.Clear();
        SetActive(RouteVpnBtn, _main.Routing.FinalActionProxy);
        SetActive(RouteDirectBtn, _main.Routing.FinalActionDirect);
        foreach (var rule in _main.Routing.Rules)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(CardBg),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(12, 10),
            };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
            var toggle = new ToggleSwitch { IsChecked = rule.Enabled, Margin = new Thickness(0, 0, 10, 0) };
            AutomationProperties.SetName(toggle, $"Enable {rule.Name}");
            var captured = rule;
            toggle.IsCheckedChanged += (_, _) => captured.Enabled = toggle.IsChecked == true;
            var name = new TextBlock
            {
                Text = rule.Name, FontWeight = FontWeight.SemiBold, FontSize = 13,
                Foreground = new SolidColorBrush(FgPrimary), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var editBtn = new Button
            {
                Content = "✎", Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.Parse(_dark ? "#212F4E" : "#DCE7F7")),
                Foreground = new SolidColorBrush(FgPrimary),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            ToolTip.SetTip(editBtn, "Edit rule");
            AutomationProperties.SetName(editBtn, $"Edit {rule.Name}");
            editBtn.Click += (_, _) => _main.Routing.EditRuleCommand.Execute(captured);
            var icon = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Color.Parse(rule.Action switch
                {
                    RuleAction.Block => _dark ? "#3D1C26" : "#FDE6EC",
                    RuleAction.Direct => _dark ? "#10332C" : "#D9F7ED",
                    _ => _dark ? "#1B2E52" : "#E2ECFF"
                })),
                Child = new TextBlock
                {
                    Text = rule.Action switch { RuleAction.Block => "⊘", RuleAction.Direct => "🌐", _ => "🌙" },
                    FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(toggle, 0); Grid.SetColumn(name, 1); Grid.SetColumn(editBtn, 2); Grid.SetColumn(icon, 3);
            grid.Children.Add(toggle); grid.Children.Add(name); grid.Children.Add(editBtn); grid.Children.Add(icon);
            row.Child = grid;
            RulesListPanel.Children.Add(row);
        }
    }

    private void RenderLogs()
    {
        Interlocked.Exchange(ref _logsRenderPending, 0);
        _initializingLogs = true;
        try
        {
            var lvlIdx = Math.Clamp(_main.Logs.LevelIndex, 0, 4);
            if (LogsLevelCombo.SelectedIndex != lvlIdx)
                LogsLevelCombo.SelectedIndex = lvlIdx;
            if (!LogsSearchBox.IsFocused && (LogsSearchBox.Text ?? "") != _main.Logs.Search)
                LogsSearchBox.Text = _main.Logs.Search;
            LogsCountText.Text = _main.Logs.CountText;
        }
        finally
        {
            _initializingLogs = false;
        }

        LogsListPanel.Children.Clear();
        if (_main.Logs.Entries.Count == 0)
        {
            LogsListPanel.Children.Add(new TextBlock
            {
                Text = "No logs yet",
                Foreground = new SolidColorBrush(FgMuted),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0),
            });
            return;
        }
        foreach (var entry in _main.Logs.Entries.TakeLast(200))
        {
            var dotColor = entry.Level switch
            {
                LogLevel.Error => UiContract.Palette.Danger,
                LogLevel.Warn => UiContract.Palette.Warning,
                LogLevel.Info => UiContract.Palette.Success,
                _ => UiContract.Palette.TextMuted,
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Margin = new Thickness(0, 1) };
            var time = new TextBlock
            {
                Text = $"{entry.Timestamp:HH:mm:ss}",
                FontSize = 10.5,
                Foreground = new SolidColorBrush(FgMuted),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 8, 0),
            };
            var dot = new TextBlock
            {
                Text = "●",
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.Parse(dotColor)),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 8, 0),
            };
            var msg = new TextBlock
            {
                Text = $"[{entry.Source}] {entry.Message}",
                FontSize = 11,
                Foreground = new SolidColorBrush(FgSecondary),
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(time, 0);
            Grid.SetColumn(dot, 1);
            Grid.SetColumn(msg, 2);
            row.Children.Add(time);
            row.Children.Add(dot);
            row.Children.Add(msg);
            LogsListPanel.Children.Add(row);
        }
    }

    private void ShowPage(string key)
    {
        if (key == _activePageKey) return;
        _activePageKey = key;
        _main.Navigate(key);

        HomePage.IsVisible = key == "dashboard";
        ServersPage.IsVisible = key == "servers";
        RoutingPage.IsVisible = key == "routing";
        LogsPage.IsVisible = key == "logs";
        SettingsPage.IsVisible = key == "settings";

        Control target = key switch
        {
            "servers" => ServersPage,
            "routing" => RoutingPage,
            "logs" => LogsPage,
            "settings" => SettingsPage,
            _ => HomePage,
        };
        target.Opacity = 0;
        Dispatcher.UIThread.Post(() =>
        {
            target.Opacity = 1;
        }, DispatcherPriority.Render);

        var idx = Math.Max(0, Array.IndexOf(TabKeys, key));
        var offsetX = idx * 68.0;
        DockActivePill.RenderTransform = TransformOperations.Parse($"translateX({offsetX}px)");

        SetActive(NavHome, key == "dashboard");
        SetActive(NavServers, key == "servers");
        SetActive(NavRouting, key == "routing");
        SetActive(NavLogs, key == "logs");
        SetActive(NavSettings, key == "settings");
        RefreshAll();
    }

    private static void SetActive(Button b, bool active)
    {
        if (active) b.Classes.Add("active");
        else b.Classes.Remove("active");
    }

    private void NavHome_Click(object? s, RoutedEventArgs e) => ShowPage("dashboard");
    private void NavServers_Click(object? s, RoutedEventArgs e) => ShowPage("servers");
    private void NavRouting_Click(object? s, RoutedEventArgs e) => ShowPage("routing");
    private void NavLogs_Click(object? s, RoutedEventArgs e) => ShowPage("logs");
    private void NavSettings_Click(object? s, RoutedEventArgs e) => ShowPage("settings");

    private void Orb_Clicked(object? s, EventArgs e)
    {
        if (!_main.Dashboard.HasProfile) { ShowPage("servers"); return; }
        _main.Dashboard.ToggleConnectionCommand.Execute(null);
    }

    private void ModeApps_Click(object? s, RoutedEventArgs e) => _main.Dashboard.SetModeCommand.Execute(ConnectionMode.Proxy);
    private void ModeAll_Click(object? s, RoutedEventArgs e) => _main.Dashboard.SetModeCommand.Execute(ConnectionMode.Tun);
    private void AddServerManual_Click(object? s, RoutedEventArgs e) => _main.Servers.AddManualCommand.Execute(null);
    private void ImportServerConfig_Click(object? s, RoutedEventArgs e) => _main.Servers.AddFromTextCommand.Execute(null);
    private void PasteLink_Click(object? s, RoutedEventArgs e) => _main.Servers.ImportClipboardCommand.Execute(null);
    private void ServerSearch_Changed(object? s, TextChangedEventArgs e) => _main.Servers.SearchText = ServerSearchBox.Text ?? "";
    private void RouteAllVpn_Click(object? s, RoutedEventArgs e) { _main.Routing.FinalActionProxy = true; RenderRules(); }
    private void RouteSelected_Click(object? s, RoutedEventArgs e) { _main.Routing.FinalActionDirect = true; RenderRules(); }
    private void AddRule_Click(object? s, RoutedEventArgs e) => _main.Routing.AddRuleCommand.Execute(null);

    private void LogsLevel_Changed(object? s, SelectionChangedEventArgs e)
    {
        if (_initializingLogs) return;
        if (LogsLevelCombo.SelectedIndex is >= 0 and <= 4)
            _main.Logs.LevelIndex = LogsLevelCombo.SelectedIndex;
    }

    private void LogsSearch_Changed(object? s, TextChangedEventArgs e)
    {
        if (_initializingLogs) return;
        _main.Logs.Search = LogsSearchBox.Text ?? "";
    }

    private void CopyLogs_Click(object? s, RoutedEventArgs e)
    {
        _main.Logs.CopyVisibleCommand.Execute(null);
        ShowStatus("Logs copied to clipboard.");
    }

    private void ClearLogs_Click(object? s, RoutedEventArgs e)
    {
        _main.Logs.ClearCommand.Execute(null);
        RenderLogs();
    }

    private void ThemeCombo_Changed(object? s, SelectionChangedEventArgs e)
    {
        if (_initializingToggles) return;
        if (ThemeCombo.SelectedIndex is < 0 or > 2) return;
        _main.Settings.ThemeIndex = ThemeCombo.SelectedIndex;
        SyncEffectiveTheme();
        ApplyThemePalette();
        RefreshAll();
    }

    private void StartupToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.LaunchAtStartup = StartupToggle.IsChecked == true;
    }

    private void ReconnectToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.AutoReconnect = ReconnectToggle.IsChecked == true;
    }

    private void SystemProxyToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.EnableSystemProxy = SystemProxyToggle.IsChecked == true;
    }

    private void KillSwitchToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.KillSwitch = KillSwitchToggle.IsChecked == true;
    }

    private void StealthToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.StealthMode = StealthToggle.IsChecked == true;
    }

    private void DefaultTransport_Changed(object? s, SelectionChangedEventArgs e)
    {
        if (_initializingToggles) return;
        if (DefaultTransportCombo.SelectedIndex >= 0)
            _main.Settings.DefaultTransportIndex = DefaultTransportCombo.SelectedIndex;
    }

    private void AutoRefreshSubsToggle_Changed(object? s, RoutedEventArgs e)
    {
        if (_initializingToggles) return;
        _main.Settings.AutoRefreshSubscriptions = AutoRefreshSubsToggle.IsChecked == true;
    }

    private void ProxyPortBox_LostFocus(object? s, RoutedEventArgs e) => CommitProxyPort();

    private void EnginePortBox_LostFocus(object? s, RoutedEventArgs e) => CommitEnginePort();

    private void CommitProxyPort()
    {
        if (_initializingToggles) return;
        var raw = (ProxyPortBox.Text ?? "").Trim();
        if (int.TryParse(raw, out var port) && port is > 0 and <= 65535 && port != _main.Settings.Settings.EngineSocksPort)
        {
            _main.Settings.ProxyPortText = port.ToString();
            ProxyPortBox.Text = _main.Settings.Settings.ProxyPort.ToString();
        }
        else
        {
            ProxyPortBox.Text = _main.Settings.Settings.ProxyPort.ToString();
            ShowStatus("Proxy port must be 1–65535 and different from engine port.", warning: true);
        }
    }

    private void CommitEnginePort()
    {
        if (_initializingToggles) return;
        var raw = (EnginePortBox.Text ?? "").Trim();
        if (int.TryParse(raw, out var port) && port is > 0 and <= 65535 && port != _main.Settings.Settings.ProxyPort)
        {
            _main.Settings.EnginePortText = port.ToString();
            EnginePortBox.Text = _main.Settings.Settings.EngineSocksPort.ToString();
        }
        else
        {
            EnginePortBox.Text = _main.Settings.Settings.EngineSocksPort.ToString();
            ShowStatus("Engine port must be 1–65535 and different from proxy port.", warning: true);
        }
    }

    private void RefreshSubs_Click(object? s, RoutedEventArgs e) => _main.Settings.RefreshSubscriptionsCommand.Execute(null);
    private void OpenDataFolder_Click(object? s, RoutedEventArgs e) => _main.Settings.OpenDataFolderCommand.Execute(null);
    private void OpenConfigFolder_Click(object? s, RoutedEventArgs e) => _main.Settings.OpenConfigFolderCommand.Execute(null);
    private void OpenLogsFolder_Click(object? s, RoutedEventArgs e) => _main.Settings.OpenLogsFolderCommand.Execute(null);
    private void CheckEngine_Click(object? s, RoutedEventArgs e) => _main.Settings.CheckEngineCommand.Execute(null);
    private void LocateEngine_Click(object? s, RoutedEventArgs e) => _main.Settings.LocateEngineCommand.Execute(null);
    private void UpdateEngine_Click(object? s, RoutedEventArgs e) => _main.Settings.DownloadEngineCommand.Execute(null);
    private void ResetSettings_Click(object? s, RoutedEventArgs e) => _main.Settings.ResetSettingsCommand.Execute(null);

    private void ThemeBtn_Click(object? s, RoutedEventArgs e)
    {
        var nextDark = !_dark;
        _main.Settings.ThemeIndex = nextDark ? (int)AppTheme.Dark : (int)AppTheme.Light;
        SyncEffectiveTheme();
        ApplyThemePalette();
        RefreshAll();
    }
}
