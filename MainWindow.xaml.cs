using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using StarcraftCommand.Hardware;
using StarcraftCommand.Models;
using StarcraftCommand.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace StarcraftCommand;

public partial class MainWindow : FluentWindow
{
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public const string ShowMessageName = "STARCRAFT_COMMAND_SHOW_MSG";
    public static readonly uint WmShowWidget = RegisterWindowMessage(ShowMessageName);
    public const string ExitMessageName = "STARCRAFT_COMMAND_EXIT_MSG";
    public static readonly uint WmExitApp = RegisterWindowMessage(ExitMessageName);

    private const int HistoryLength = 60;

    private readonly HardwareService _hw;
    private readonly HotkeyListener _hotkeyListener = new();
    private readonly NativeTrayIcon _trayIcon;
    private readonly AiBridge _aiBridge;
    private readonly Dictionary<Guid, Button> _profileButtons = [];
    private readonly Queue<double?> _cpuHistory = new(), _fanHistory = new(), _powerHistory = new(), _skinHistory = new();
    private readonly DispatcherTimer _fixedDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _autoHideTimer = new();

    // HP-key switcher: first press shows the current profile, each further press/arrow moves the highlight,
    // and the highlighted profile is applied once input stops for a moment
    private static readonly TimeSpan FirstPressWait = TimeSpan.FromSeconds(3);
    private TimeSpan MoveWait => TimeSpan.FromMilliseconds(Math.Clamp(_hw.Settings.SwitcherDelayMs, 500, 5000));
    private static readonly TimeSpan HideAfterApply = TimeSpan.FromSeconds(1.5);
    private const int VkReturn = 0x0D, VkEscape = 0x1B, VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28;
    private readonly DispatcherTimer _commitTimer = new();
    private KeyboardHook? _keyHook;
    private bool _switching;
    private Guid _candidate;

    // Click-outside-to-dismiss (see MouseHook for why Deactivated isn't enough)
    private static readonly TimeSpan TrayReopenGuard = TimeSpan.FromMilliseconds(400);
    private MouseHook? _mouseHook;
    private DateTime _lastOutsideHide;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    private SettingsWindow? _settingsWindow;
    private string _tileSignature = "";
    private bool _isPinned;
    private bool _busy;
    // Optimistic UI: the chosen tile lights up at once; a choice made mid-switch is queued (newest wins)
    private Guid? _pendingId;
    private Guid? _queuedId;
    private bool _suppressSlider;
    private string? _lastError;

    public MainWindow(HardwareService hw)
    {
        InitializeComponent();
        _hw = hw;
        Application.Current.MainWindow = this;

        SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);

        _trayIcon = new NativeTrayIcon(this);
        _trayIcon.LeftClicked += () => Dispatcher.Invoke(ToggleVisibility);
        _trayIcon.RightClicked += () => Dispatcher.Invoke(() =>
        {
            BuildTrayMenu();
            TrayMenu.Placement = PlacementMode.MousePoint;
            TrayMenu.IsOpen = true;
        });

        // Running the exe again posts this message so the existing instance shows its flyout
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);

        _aiBridge = new AiBridge(hw, message => Dispatcher.BeginInvoke(() => _trayIcon.ShowNotification("Starcraft Command", message)));
        _aiBridge.Start();

        _hotkeyListener.HotkeyTriggered += () => Dispatcher.Invoke(OnHpKey);
        _hotkeyListener.Start();
        _commitTimer.Tick += (_, _) => CommitSwitcher();
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPinned && !_switching) Hide();
        };
        IsVisibleChanged += (_, _) => UpdateMouseHook();

        _fixedDebounce.Tick += (_, _) =>
        {
            _fixedDebounce.Stop();
            // Read the slider here on the UI thread; WPF controls can't be touched from the worker
            var rpm = (int)FixedSlider.Value;
            RunHardware(() => _hw.SetFanOverride(new FanSetting { Mode = FanMode.Fixed, FixedRpm = rpm }));
        };

        _hw.Updated += t => Dispatcher.BeginInvoke(() => Render(t));
        SizeChanged += (_, _) => PositionFlyout();
        Closing += (_, e) => { e.Cancel = true; Hide(); };
        // While switching, the flyout usually can't take focus, so deactivation means nothing
        Deactivated += (_, _) => { if (!_isPinned && !_switching && IsVisible) Hide(); };

        Render(_hw.Latest with { ProfileId = _hw.Settings.ActiveProfileId }, appendHistory: false);
        ShowFlyout();
    }

    private IEnumerable<Profile> VisibleProfiles => _hw.Settings.Profiles.Where(p => p.Visible);

    /// <summary>Rebuilds the tiles only when the visible profiles, their names or icons, or the power source have changed.</summary>
    private void SyncProfileTiles(bool onAc)
    {
        // The power source is part of it because preset tooltips describe AC or battery limits
        var signature = onAc + "|" + string.Join("|", VisibleProfiles.Select(p => $"{p.Id}:{p.Name}:{p.Icon}:{p.Description}"));
        if (signature == _tileSignature) return;
        _tileSignature = signature;

        ProfileGrid.Children.Clear();
        _profileButtons.Clear();
        foreach (var p in VisibleProfiles)
        {
            var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new SymbolIcon { Symbol = ParseIcon(p.Icon), FontSize = 20, HorizontalAlignment = HorizontalAlignment.Center });
            content.Children.Add(new TextBlock { Text = p.Name, FontSize = 12, Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var id = p.Id;
            var button = new Button
            {
                Content = content,
                Height = 58,
                Margin = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Appearance = ControlAppearance.Secondary,
                ToolTip = ProfileText.Tooltip(p, _hw.Settings, onAc),
            };
            button.Click += (_, _) =>
            {
                // A click always applies at once, even mid-switch
                if (_switching) EndSwitcher();
                ApplyProfile(id);
            };
            _profileButtons[id] = button;
            ProfileGrid.Children.Add(button);
        }
    }

    public static SymbolRegular ParseIcon(string name) =>
        Enum.TryParse<SymbolRegular>(name, out var icon) ? icon : SymbolRegular.Star24;

    private void BuildTrayMenu()
    {
        TrayMenu.Items.Clear();
        TrayMenu.Items.Add(new MenuItem { Header = "Starcraft Command", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        TrayMenu.Items.Add(new Separator());
        foreach (var p in VisibleProfiles)
        {
            var id = p.Id;
            var item = new MenuItem { Header = p.Name, IsCheckable = true, IsChecked = id == _hw.Settings.ActiveProfileId };
            item.Click += (_, _) => ApplyProfile(id);
            TrayMenu.Items.Add(item);
        }
        TrayMenu.Items.Add(new Separator());
        AddMenu("Fan: follow profile", () => SetOverride(null), _hw.FanOverride is null);
        AddMenu("Fan: automatic", () => SetOverride(new FanSetting { Mode = FanMode.Auto }), _hw.FanOverride?.Mode == FanMode.Auto);
        AddMenu("Fan: full speed", () => SetOverride(new FanSetting { Mode = FanMode.Max }), _hw.FanOverride?.Mode == FanMode.Max);
        TrayMenu.Items.Add(new Separator());
        AddMenu("Open", ShowFlyout);
        AddMenu("Settings…", OpenSettings);
        // Exiting hands the fan back to the laptop (App.OnExit)
        AddMenu("Exit", Exit);

        void AddMenu(string header, Action onClick, bool isChecked = false)
        {
            var item = new MenuItem { Header = header, IsCheckable = isChecked, IsChecked = isChecked };
            item.Click += (_, _) => onClick();
            TrayMenu.Items.Add(item);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmShowWidget)
        {
            Dispatcher.Invoke(ShowFlyout);
            handled = true;
        }
        else if (msg == WmExitApp)
        {
            Dispatcher.BeginInvoke(Exit);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void ShowFlyout()
    {
        Show();
        PositionFlyout();
        Activate();
        Focus();
    }

    private void ToggleVisibility()
    {
        if (IsVisible) Hide();
        // Clicking the tray icon to close counts as an outside click first; don't immediately reopen
        else if (DateTime.Now - _lastOutsideHide > TrayReopenGuard) ShowFlyout();
    }

    /// <summary>The mouse hook exists only while the flyout is visible.</summary>
    private void UpdateMouseHook()
    {
        if (IsVisible && _mouseHook is null)
        {
            try { _mouseHook = new MouseHook(OnMouseDown); }
            catch (Exception e) { AppLog.Write($"Mouse hook unavailable: {e.Message}"); }
        }
        else if (!IsVisible)
        {
            _mouseHook?.Dispose();
            _mouseHook = null;
        }
    }

    /// <summary>Runs inside the hook callback, so it only checks the position and defers any work.</summary>
    private void OnMouseDown(int x, int y)
    {
        if (_isPinned || !IsVisible) return;
        if (!GetWindowRect(new WindowInteropHelper(this).Handle, out var r)) return;
        if (x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom) return;
        Dispatcher.BeginInvoke(() =>
        {
            _lastOutsideHide = DateTime.Now;
            if (_switching) CancelSwitcher();
            else Hide();
        });
    }

    private void PositionFlyout()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 12;
        Top = workArea.Bottom - ActualHeight - 12;
    }

    // ---------- Rendering ----------

    private void Render(Telemetry t, bool appendHistory = true)
    {
        if (appendHistory)
        {
            Push(_cpuHistory, t.CpuC);
            Push(_fanHistory, t.FanRpm);
            Push(_powerHistory, t.Pm?.FastValue);
            Push(_skinHistory, t.Pm?.SkinValue);
        }

        TxtCpu.Text = t.CpuC is int c ? $"{c}°" : "–";
        TxtFan.Text = t.FanRpm is int r ? (r >= 1000 ? $"{r / 1000.0:0.0}k" : $"{r}") : "–";
        TxtFanCaption.Text = t.FanManual ? "FAN (SET)" : "FAN";
        TxtPower.Text = t.Pm is { } pmv ? $"{pmv.FastValue:0.0}W" : "–";
        TxtSkin.Text = t.Pm is { } pms ? $"{pms.SkinValue:0}°" : "–";
        DrawSpark(SparkCpu, CanvasCpu, _cpuHistory, 30, 100);
        DrawSpark(SparkFan, CanvasFan, _fanHistory, 0, EcMap.MaxRpm);
        DrawSpark(SparkPower, CanvasPower, _powerHistory, 0, 55);
        DrawSpark(SparkSkin, CanvasSkin, _skinHistory, 25, 50);

        SyncProfileTiles(t.OnAc);
        var profile = _hw.Settings.FindProfile(t.ProfileId) ?? _hw.Settings.ActiveProfile;
        UpdateTileStates(DisplayedActive);
        var summary = _pendingId is Guid pending && _hw.Settings.FindProfile(pending) is { } target
            ? $"Applying {target.Name}…"
            : $"{profile.Name}: {ProfileText.Describe(profile, _hw.Settings, t.OnAc)}";
        var summaryTip = _pendingId is not null ? summary : ProfileText.Tooltip(profile, _hw.Settings, t.OnAc);
        if (TxtProfileSummary.Text != summary || !Equals(TxtProfileSummary.ToolTip, summaryTip))
        {
            TxtProfileSummary.Text = summary;
            TxtProfileSummary.ToolTip = summaryTip;
        }
        // Sustained is the lower of STAPM and slow PPT (both running averages); the technical view is the tooltip
        if (t.Pm is { } pm)
        {
            TxtEnforced.Text = $"Now allowed: {Math.Min(pm.StapmLimit, pm.SlowLimit):0} W, bursts {pm.FastLimit:0} W · " +
                               $"CPU {pm.TctlLimit:0}° · surface {pm.SkinLimit:0}°";
            TxtEnforced.ToolTip = $"What the processor (SMU) is enforcing right now:\nSTAPM {pm.StapmLimit:0.0} W, slow PPT {pm.SlowLimit:0.0} W, " +
                                  $"fast PPT {pm.FastLimit:0.0} W\nTctl {pm.TctlLimit:0} °C, skin (STT) limit {pm.SkinLimit:0} °C";
        }
        else
        {
            TxtEnforced.Text = t.SmuError is null ? "Reading limits…" : "Power limits unavailable";
            TxtEnforced.ToolTip = t.SmuError;
        }

        RenderFan(t, profile);
        RenderFooter(t, profile);

        _trayIcon.UpdateTooltip($"Starcraft · {profile.Name}" +
            (t.CpuC is int tc ? $" · {tc} °C" : "") +
            (t.FanRpm is int tr ? $" · {tr} RPM" : "") +
            (t.Pm is { } tp ? $" · {tp.FastValue:0.0} W" : ""));
    }

    private void RenderFan(Telemetry t, Profile profile)
    {
        var ov = _hw.FanOverride;
        var selected = ov is null ? "Profile" : ov.Mode.ToString();
        foreach (Button b in FanGrid.Children)
            b.Appearance = (string)b.Tag == selected ? ControlAppearance.Primary : ControlAppearance.Secondary;

        // The slider row always takes its space (see the XAML); it's only live in Fixed
        FixedPanel.IsEnabled = ov?.Mode == FanMode.Fixed;
        FixedPanel.Opacity = FixedPanel.IsEnabled ? 1 : 0.45;
        if (ov?.Mode == FanMode.Fixed && !FixedSlider.IsMouseCaptureWithin && !_fixedDebounce.IsEnabled)
        {
            _suppressSlider = true;
            FixedSlider.Value = ov.FixedRpm;
            _suppressSlider = false;
        }
        TxtFixed.Text = $"{FixedSlider.Value:0} RPM";

        var effective = ov ?? profile.Fan;
        var what = ov is null
            ? $"{profile.Name}: {ProfileText.Fan(profile.Fan, _hw.Settings)}"
            : $"Temporary: {ProfileText.Fan(ov, _hw.Settings)} until you change profile";
        TxtFanStatus.Text = true switch
        {
            _ when t.EcError is not null => "Fan control unavailable.",
            _ when t.FailsafeActive => "CPU is very hot: fan at full speed until it cools down.",
            _ when effective.Mode == FanMode.Auto => $"{what}. The laptop runs the fan.",
            // Manual mode: the EC reports our target, not the real speed (EC_MAP.md), so say "aiming for"
            _ => $"{what}. Aiming for {t.FanTargetRpm ?? 0} RPM, changing gradually.",
        };
    }

    /// <summary>The status bar shows one notice, most important first, so notices never stack up and resize the flyout.</summary>
    private void RenderFooter(Telemetry t, Profile profile)
    {
        var manual = (_hw.FanOverride ?? profile.Fan).Mode != FanMode.Auto;
        var auto = _hw.Settings.AutoSwitch;
        string Target(Guid? id) => id is Guid g && _hw.Settings.FindProfile(g) is { } p ? p.Name : "no change";
        var source = t.OnAc ? "plugged in" : "on battery";
        (SymbolRegular icon, string text, bool reapply) = true switch
        {
            _ when _lastError is not null => (SymbolRegular.ErrorCircle24, _lastError, false),
            _ when t.EcError is not null => (SymbolRegular.ErrorCircle24, "Fan control unavailable. Is PawnIO installed?", false),
            _ when t.SmuDrift => (SymbolRegular.Warning24, "HP's firmware reset this profile's power settings.", true),
            _ when t.FanControlRunning && manual =>
                (SymbolRegular.Warning24, "Fan Control is also running. Remove its HP fan plugin so they don't fight.", false),
            // HP only raises Performance's limits on AC; custom power limits replace the firmware's anyway
            _ when profile.Base == FirmwareBase.Performance && !profile.Power.Custom && !t.OnAc && _pendingId is null =>
                (SymbolRegular.Battery524, "On battery, Performance is no faster than Balanced. Plug in for more power.", false),
            _ when t.AutoSwitchPaused =>
                (SymbolRegular.PauseCircle24, $"Auto-switch is paused because you picked a profile. It resumes when you {(t.OnAc ? "unplug" : "plug in")}.", false),
            _ when auto.Enabled =>
                (t.OnAc ? SymbolRegular.PlugConnected24 : SymbolRegular.Battery524,
                 $"Auto-switch: {Target(auto.OnAc)} when plugged in, {Target(auto.OnBattery)} on battery", false),
            _ => (SymbolRegular.KeyboardLayoutFloat24, $"HP key switches profiles · {source}", false),
        };
        FooterIcon.Symbol = icon;
        TxtFooter.Text = text;
        TxtFooter.ToolTip = text;
        FooterAction.Visibility = reapply ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void Push(Queue<double?> q, double? v)
    {
        q.Enqueue(v);
        while (q.Count > HistoryLength) q.Dequeue();
    }

    private static void DrawSpark(Polyline line, Canvas canvas, Queue<double?> values, double min, double max)
    {
        var w = canvas.ActualWidth;
        var h = canvas.ActualHeight;
        var points = new PointCollection();
        if (w > 0)
        {
            var i = 0;
            foreach (var v in values)
            {
                if (v is double d)
                {
                    var x = w * i / (HistoryLength - 1);
                    var y = h - Math.Clamp((d - min) / (max - min), 0, 1) * h;
                    points.Add(new Point(x, y));
                }
                i++;
            }
        }
        line.Points = points;
    }

    // ---------- Commands ----------

    /// <summary>Runs a hardware command off the UI thread and reports failures in the footer.</summary>
    private async void RunHardware(Action action, Action? done = null)
    {
        try
        {
            await Task.Run(action);
            _lastError = null;
        }
        catch (Exception e)
        {
            _lastError = e.Message;
            AppLog.Write($"Command failed: {e.Message}");
        }
        done?.Invoke();
        Render(_hw.Latest with { ProfileId = _hw.Settings.ActiveProfileId }, appendHistory: false);
    }

    /// <summary>What the tiles show as active: a switch in progress counts, so feedback is immediate.</summary>
    private Guid DisplayedActive => _pendingId ?? _hw.Settings.ActiveProfileId;

    private void ApplyProfile(Guid id)
    {
        _pendingId = id;
        UpdateTileStates(id);
        if (_hw.Settings.FindProfile(id) is { } target) TxtProfileSummary.Text = $"Applying {target.Name}…";

        // Mid-switch: remember only the newest choice and apply it when the current switch finishes
        if (_busy)
        {
            _queuedId = id;
            return;
        }
        _busy = true;
        RunHardware(() => _hw.ApplyProfile(id), () =>
        {
            _busy = false;
            _pendingId = null;
            if (_queuedId is Guid next)
            {
                _queuedId = null;
                if (next != _hw.Settings.ActiveProfileId) ApplyProfile(next);
            }
        });
    }

    // ---------- HP-key switcher ----------

    /// <summary>Active profile: filled accent tile. Switcher highlight: a ring, so both show when they coincide.</summary>
    private void UpdateTileStates(Guid activeId)
    {
        foreach (var (id, button) in _profileButtons)
        {
            button.Appearance = id == activeId ? ControlAppearance.Primary : ControlAppearance.Secondary;
            if (_switching && id == _candidate)
            {
                button.BorderBrush = (Brush)FindResource("TextFillColorPrimaryBrush");
                button.BorderThickness = new Thickness(2);
            }
            else
            {
                button.ClearValue(BorderBrushProperty);
                button.ClearValue(BorderThicknessProperty);
            }
        }
        // One line either way; Hidden (not Collapsed) keeps the bar's space so the flyout doesn't move
        ProfileHeader.Text = _switching ? "PROFILE  ·  HP key or ← → to move  ·  Enter  ·  Esc" : "PROFILE";
        SwitchProgress.Visibility = _switching ? Visibility.Visible : Visibility.Hidden;
    }

    private List<Guid> VisibleIds() => VisibleProfiles.Select(p => p.Id).ToList();

    private void OnHpKey()
    {
        if (_switching) MoveCandidate(1, wrap: true);
        else StartSwitcher();
    }

    private void StartSwitcher()
    {
        var ids = VisibleIds();
        if (ids.Count == 0) return;
        _switching = true;
        _candidate = ids.Contains(DisplayedActive) ? DisplayedActive : ids[0];
        _autoHideTimer.Stop();
        ShowFlyout();
        try
        {
            _keyHook ??= new KeyboardHook(OnSwitcherKey);
        }
        catch (Exception e)
        {
            // Without the hook the HP key still works; only the arrow keys are lost
            AppLog.Write($"Keyboard hook unavailable: {e.Message}");
        }
        RestartCountdown(FirstPressWait);
        UpdateTileStates(DisplayedActive);
    }

    /// <summary>Moves the highlight. HP key and ←/→ wrap around; ↑/↓ jump a row and stop at the ends.</summary>
    private void MoveCandidate(int delta, bool wrap)
    {
        var ids = VisibleIds();
        if (ids.Count == 0) return;
        var index = Math.Max(0, ids.IndexOf(_candidate));
        var next = wrap ? ((index + delta) % ids.Count + ids.Count) % ids.Count : Math.Clamp(index + delta, 0, ids.Count - 1);
        _candidate = ids[next];
        RestartCountdown(MoveWait);
        UpdateTileStates(DisplayedActive);
    }

    /// <summary>Called from the keyboard hook on the UI thread; returns true to swallow the key.</summary>
    private bool OnSwitcherKey(int vk)
    {
        if (!_switching) return false;
        var columns = ProfileGrid is UniformGrid g && g.Columns > 0 ? g.Columns : 3;
        switch (vk)
        {
            case VkLeft: MoveCandidate(-1, wrap: true); break;
            case VkRight: MoveCandidate(1, wrap: true); break;
            case VkUp: MoveCandidate(-columns, wrap: false); break;
            case VkDown: MoveCandidate(columns, wrap: false); break;
            case VkReturn: CommitSwitcher(); break;
            case VkEscape: CancelSwitcher(); break;
            default: return false;
        }
        return true;
    }

    private void RestartCountdown(TimeSpan wait)
    {
        _commitTimer.Stop();
        _commitTimer.Interval = wait;
        _commitTimer.Start();
        SwitchProgress.BeginAnimation(RangeBase.ValueProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 100, wait));
    }

    private void CommitSwitcher()
    {
        var target = _candidate;
        EndSwitcher();
        if (target != DisplayedActive) ApplyProfile(target);
        // Stay long enough to see the new values settle, unless pinned or hovered
        _autoHideTimer.Interval = HideAfterApply;
        _autoHideTimer.Start();
    }

    private void CancelSwitcher()
    {
        EndSwitcher();
        if (!_isPinned) Hide();
    }

    private void EndSwitcher()
    {
        _switching = false;
        _commitTimer.Stop();
        SwitchProgress.BeginAnimation(RangeBase.ValueProperty, null);
        _keyHook?.Dispose();
        _keyHook = null;
        UpdateTileStates(DisplayedActive);
    }

    private void SetOverride(FanSetting? fan) => RunHardware(() => _hw.SetFanOverride(fan));

    private void FanMode_Click(object sender, RoutedEventArgs e)
    {
        // Read the Tag here on the UI thread; WPF controls can't be touched from the worker
        var tag = (string)((FrameworkElement)sender).Tag;
        var profileFan = _hw.Settings.ActiveProfile.Fan;
        SetOverride(tag switch
        {
            "Profile" => null,
            "Fixed" => new FanSetting { Mode = FanMode.Fixed, FixedRpm = _hw.FanOverride?.FixedRpm ?? profileFan.FixedRpm },
            _ => new FanSetting { Mode = Enum.Parse<FanMode>(tag) },
        });
    }

    private void FixedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtFixed is null || _suppressSlider) return;
        TxtFixed.Text = $"{e.NewValue:0} RPM";
        _fixedDebounce.Stop();
        _fixedDebounce.Start();
    }

    private void ReapplyButton_Click(object sender, RoutedEventArgs e) => RunHardware(_hw.ReapplySmu);

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_hw);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        PinButton.Appearance = _isPinned ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Hide();

    private void Exit()
    {
        _aiBridge.Dispose();
        _trayIcon.Dispose();
        _hotkeyListener.Dispose();
        _keyHook?.Dispose();
        _mouseHook?.Dispose();
        // App.OnExit releases the fan
        Application.Current.Shutdown();
    }
}
