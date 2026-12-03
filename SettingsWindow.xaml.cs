using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using StarcraftCommand.Hardware;
using StarcraftCommand.Models;
using StarcraftCommand.Services;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;

namespace StarcraftCommand;

public partial class SettingsWindow : FluentWindow
{
    private const double ChartMinC = 30, ChartMaxC = 100, ChartMinRpm = 1000, ChartMaxRpm = 6500;
    private const int CurvePointCount = 5;

    private static readonly string[] PmLabels =
    [
        "STAPM limit (W)", "STAPM value (W)", "Fast PPT limit (W)", "Fast PPT value (W)",
        "Slow PPT limit (W)", "Slow PPT value (W)", "APU slow limit (W)", "APU slow value (W)",
        "TDC limit VDD (A)", "TDC value VDD (A)", "TDC limit SoC (A)", "TDC value SoC (A)",
        "EDC limit VDD (A)", "EDC value VDD (A)", "EDC limit SoC (A)", "EDC value SoC (A)",
        "Tctl limit (C)", "Tctl value (C)", "GFX temp limit (C)", "GFX temp value (C)",
        "SoC temp limit (C)", "SoC temp value (C)", "APU skin temp limit (C)", "APU skin temp value (C)",
        "dGPU skin temp limit (C)", "dGPU skin temp value (C)",
    ];

    private static readonly (byte Addr, string Name)[] EcFields =
    [
        (EcMap.Minl, "MINL  STAPM limit (W)"), (EcMap.Fppt, "FPPT  fast PPT (W)"), (EcMap.Sppt, "SPPT  slow PPT (W)"),
        (EcMap.Sapu, "SAPU  skin limit (C)"), (EcMap.Flags, "flags (b0 FANE, b3 FNSW)"), (EcMap.Frpm, "FRPM  fan RPM/100"),
        (EcMap.Fnmx, "FNMX  fan cap RPM/100"), (EcMap.Fwpm, "FWPM  manual target"), (EcMap.Profile, "profile (WMI numbering)"),
        (EcMap.Ctmp, "CTMP  CPU temp (C)"),
    ];

    private static readonly JsonSerializerOptions CloneOptions = new();

    private readonly HardwareService _hw;
    private readonly DispatcherTimer _profileSave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _curveSave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _failsafeSave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _switcherDelaySave = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Dictionary<string, Button> _iconButtons = [];
    private readonly List<(Slider Temp, Slider Rpm, TextBlock TempText, TextBlock RpmText)> _pointRows = [];
    private Profile? _edit;         // working copy of the selected profile
    private FanCurve? _curveEdit;   // working copy of the selected curve
    private bool _loading;

    public SettingsWindow(HardwareService hw)
    {
        _loading = true;
        InitializeComponent();
        _hw = hw;

        foreach (var b in Enum.GetValues<FirmwareBase>()) BaseCombo.Items.Add(Item(b.ToString(), b));
        foreach (var (text, mhz) in new[] { ("No limit", 0), ("1.7 GHz", 1700), ("1.4 GHz (slowest)", 1400) })
            FreqCombo.Items.Add(Item(text, mhz));
        CoresCombo.Items.Add(Item($"All {PowerPlan.CoreCount}", 0));
        foreach (var n in new[] { 6, 4, 2 }.Where(n => n < PowerPlan.CoreCount)) CoresCombo.Items.Add(Item(n.ToString(), n));
        foreach (var (text, mode) in new[] { ("Automatic (HP)", FanMode.Auto), ("Curve", FanMode.Curve), ("Fixed speed", FanMode.Fixed), ("Full speed", FanMode.Max) })
            FanModeCombo.Items.Add(Item(text, mode));
        BuildIconPicker();
        BuildPointRows();

        _profileSave.Tick += (_, _) => FlushProfile();
        _curveSave.Tick += (_, _) => FlushCurve();
        _failsafeSave.Tick += (_, _) =>
        {
            _failsafeSave.Stop();
            var v = (int)FailsafeSlider.Value;
            _hw.UpdateSettings(s => s.FailsafeC = v);
        };
        _switcherDelaySave.Tick += (_, _) =>
        {
            _switcherDelaySave.Stop();
            var v = (int)SwitcherDelaySlider.Value;
            _hw.UpdateSettings(s => s.SwitcherDelayMs = v);
        };

        FailsafeSlider.Value = hw.Settings.FailsafeC;
        TxtFailsafe.Text = $"{hw.Settings.FailsafeC} °C";
        SwitcherDelaySlider.Value = hw.Settings.SwitcherDelayMs;
        TxtSwitcherDelay.Text = $"{hw.Settings.SwitcherDelayMs / 1000.0:0.00} s";
        LoadStartupState();
        AiControlCheck.IsChecked = hw.ReadSettings(s => s.AllowAiControl);
        _loading = false;

        RefreshProfileList(hw.Settings.ActiveProfileId);
        RefreshCurveList(hw.Settings.FanCurves.FirstOrDefault()?.Id);

        // Keep the live temperature marker on the chart current
        Action<Telemetry> onUpdate = _ => Dispatcher.BeginInvoke(DrawCurve);
        _hw.Updated += onUpdate;
        Closed += (_, _) =>
        {
            _hw.Updated -= onUpdate;
            FlushProfile();
            FlushCurve();
            if (_failsafeSave.IsEnabled)
            {
                _failsafeSave.Stop();
                var v = (int)FailsafeSlider.Value;
                _hw.UpdateSettings(s => s.FailsafeC = v);
            }
            if (_switcherDelaySave.IsEnabled)
            {
                _switcherDelaySave.Stop();
                var v = (int)SwitcherDelaySlider.Value;
                _hw.UpdateSettings(s => s.SwitcherDelayMs = v);
            }
        };
        Loaded += (_, _) => RefreshDiagnostics();
    }

    private static ComboBoxItem Item(string text, object tag) => new() { Content = text, Tag = tag };

    private static void Select(ComboBox combo, object value) =>
        combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, value)) ?? combo.Items[0];

    private static T TagOf<T>(ComboBox combo) => (T)((ComboBoxItem)combo.SelectedItem).Tag;

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, CloneOptions), CloneOptions)!;

    // ================= Profile list =================

    private void RefreshProfileList(Guid? select)
    {
        _loading = true;
        ProfileList.Items.Clear();
        foreach (var p in _hw.Settings.Profiles)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new SymbolIcon { Symbol = MainWindow.ParseIcon(p.Icon), FontSize = 18, Margin = new Thickness(0, 0, 8, 0) });
            row.Children.Add(new TextBlock { Text = p.Name, VerticalAlignment = VerticalAlignment.Center });
            var tags = new List<string>();
            if (p.IsPreset) tags.Add("preset");
            if (p.Id == _hw.Settings.ActiveProfileId) tags.Add("active");
            if (!p.Visible) tags.Add("hidden");
            if (tags.Count > 0)
                row.Children.Add(new TextBlock { Text = $"  {string.Join(", ", tags)}", FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("TextFillColorTertiaryBrush") });
            ProfileList.Items.Add(new ListBoxItem { Content = row, Tag = p.Id, Opacity = p.Visible ? 1 : 0.55 });
        }
        _loading = false;
        ProfileList.SelectedItem = ProfileList.Items.Cast<ListBoxItem>().FirstOrDefault(i => (Guid)i.Tag == select)
                                   ?? ProfileList.Items.Cast<ListBoxItem>().FirstOrDefault();
        // The automation pickers list the same profiles
        RefreshAutoSwitch();
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ProfileList.SelectedItem is not ListBoxItem item) return;
        var id = (Guid)item.Tag;
        if (_edit?.Id == id) return;
        FlushProfile();
        if (_hw.Settings.FindProfile(id) is not { } p) return;
        _edit = Clone(p);
        LoadEditor();
    }

    private Guid SelectedProfileId => _edit?.Id ?? _hw.Settings.ActiveProfileId;

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        var p = new Profile { Name = "New profile", Base = FirmwareBase.Quiet };
        InsertAfterSelected(p);
    }

    private void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_edit is null) return;
        FlushProfile();
        var copy = Clone(_edit);
        copy.Id = Guid.NewGuid();
        copy.Name = $"{_edit.Name} copy";
        copy.IsPreset = false;
        copy.Visible = true;
        InsertAfterSelected(copy);
    }

    private void InsertAfterSelected(Profile p)
    {
        FlushProfile();
        var after = SelectedProfileId;
        _hw.UpdateSettings(s =>
        {
            var index = s.Profiles.FindIndex(x => x.Id == after);
            s.Profiles.Insert(index < 0 ? s.Profiles.Count : index + 1, p);
        });
        _edit = null;
        RefreshProfileList(p.Id);
    }

    private void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_edit is null || _edit.IsPreset) return;
        if (_edit.Id == _hw.Settings.ActiveProfileId)
        {
            MessageBox.Show(this, "This profile is active. Switch to another profile before deleting it.", "Starcraft Command");
            return;
        }
        if (MessageBox.Show(this, $"Delete '{_edit.Name}'?", "Starcraft Command", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;

        _profileSave.Stop();
        var id = _edit.Id;
        var index = _hw.Settings.Profiles.FindIndex(p => p.Id == id);
        _hw.UpdateSettings(s =>
        {
            s.Profiles.RemoveAll(p => p.Id == id);
            if (s.AutoSwitch.OnAc == id) s.AutoSwitch.OnAc = null;
            if (s.AutoSwitch.OnBattery == id) s.AutoSwitch.OnBattery = null;
        });
        _edit = null;
        var neighbour = _hw.Settings.Profiles[Math.Clamp(index, 0, _hw.Settings.Profiles.Count - 1)].Id;
        RefreshProfileList(neighbour);
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        if (_edit is null) return;
        FlushProfile();
        var id = _edit.Id;
        _hw.UpdateSettings(s =>
        {
            var i = s.Profiles.FindIndex(p => p.Id == id);
            var j = i + delta;
            if (i < 0 || j < 0 || j >= s.Profiles.Count) return;
            (s.Profiles[i], s.Profiles[j]) = (s.Profiles[j], s.Profiles[i]);
        });
        RefreshProfileList(id);
    }

    // ================= Profile editor =================

    private void BuildIconPicker()
    {
        foreach (var name in Defaults.Icons)
        {
            var b = new Button
            {
                Icon = new SymbolIcon { Symbol = MainWindow.ParseIcon(name), FontSize = 18 },
                Width = 40, Height = 36, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(0),
                ToolTip = name.Replace("24", ""), Appearance = ControlAppearance.Secondary,
            };
            b.Click += (_, _) =>
            {
                if (_edit is null || _edit.IsPreset) return;
                _edit.Icon = name;
                UpdateEditorState();
                ScheduleProfileSave();
            };
            _iconButtons[name] = b;
            IconPanel.Children.Add(b);
        }
    }

    private void LoadEditor()
    {
        if (_edit is null) return;
        _loading = true;
        var p = _edit;
        NameBox.Text = p.Name;
        DescriptionBox.Text = p.Description ?? "";
        VisibleCheck.IsChecked = p.Visible;
        Select(BaseCombo, p.Base);
        PowerCheck.IsChecked = p.Power.Custom;
        StapmSlider.Value = p.Power.StapmW;
        SlowSlider.Value = p.Power.SlowW;
        FastSlider.Value = p.Power.FastW;
        TempCheck.IsChecked = p.Temp.Custom;
        TctlSlider.Value = p.Temp.TctlC;
        BoostCheck.IsChecked = p.Cpu.Boost;
        Select(FreqCombo, p.Cpu.MaxMHz);
        EppCheck.IsChecked = p.Cpu.Epp is not null;
        EppSlider.Value = p.Cpu.Epp ?? 80;
        Select(CoresCombo, p.Cpu.Cores);
        Select(FanModeCombo, p.Fan.Mode);
        CurveCombo.Items.Clear();
        foreach (var c in _hw.Settings.FanCurves) CurveCombo.Items.Add(Item(c.Name, c.Id));
        Select(CurveCombo, p.Fan.CurveId ?? Defaults.DefaultCurve);
        FanFixedSlider.Value = p.Fan.FixedRpm;
        _loading = false;
        UpdateEditorState();
    }

    /// <summary>Copies control values into the working copy. Presets only accept Visible.</summary>
    private void ReadEditor()
    {
        if (_edit is null) return;
        var p = _edit;
        p.Visible = VisibleCheck.IsChecked == true;
        if (p.IsPreset) return;

        p.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Untitled" : NameBox.Text.Trim();
        p.Description = string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim();
        p.Base = TagOf<FirmwareBase>(BaseCombo);

        // The SMU needs fast >= slow >= STAPM; push the higher sliders up rather than rejecting
        var stapm = Math.Round(StapmSlider.Value, 1);
        var slow = Math.Max(Math.Round(SlowSlider.Value, 1), stapm);
        var fast = Math.Max(Math.Round(FastSlider.Value, 1), slow);
        p.Power = new PowerSetting { Custom = PowerCheck.IsChecked == true, StapmW = stapm, SlowW = slow, FastW = fast };
        p.Temp = new TempSetting { Custom = TempCheck.IsChecked == true, TctlC = (int)TctlSlider.Value };
        p.Cpu = new CpuOptions
        {
            Boost = BoostCheck.IsChecked == true,
            MaxMHz = TagOf<int>(FreqCombo),
            Epp = EppCheck.IsChecked == true ? (int)EppSlider.Value : null,
            Cores = TagOf<int>(CoresCombo),
        };
        p.Fan = new FanSetting
        {
            Mode = TagOf<FanMode>(FanModeCombo),
            CurveId = CurveCombo.SelectedItem is ComboBoxItem c ? (Guid)c.Tag : null,
            FixedRpm = (int)FanFixedSlider.Value,
        };

        if (SlowSlider.Value < slow || FastSlider.Value < fast)
        {
            _loading = true;
            SlowSlider.Value = slow;
            FastSlider.Value = fast;
            _loading = false;
        }
    }

    private void UpdateEditorState()
    {
        if (_edit is null) return;
        var p = _edit;
        var preset = p.IsPreset;
        var active = p.Id == _hw.Settings.ActiveProfileId;

        EditorIcon.Symbol = MainWindow.ParseIcon(p.Icon);
        NameBox.IsReadOnly = preset;
        DescriptionBox.IsReadOnly = preset;
        PresetPanel.Visibility = preset ? Visibility.Visible : Visibility.Collapsed;
        CustomPanel.Visibility = preset ? Visibility.Collapsed : Visibility.Visible;
        PresetNote.Text = preset
            ? $"Built-in HP mode, so it can only be shown or hidden. Plugged in: {ProfileText.Limits(Defaults.Firmware(p.Base, true))}. " +
              $"On battery: {ProfileText.Limits(Defaults.Firmware(p.Base, false))}."
            : "";
        DeleteProfileButton.IsEnabled = !preset;
        foreach (var (name, button) in _iconButtons)
            button.Appearance = name == p.Icon ? ControlAppearance.Primary : ControlAppearance.Secondary;

        PowerGrid.IsEnabled = PowerCheck.IsChecked == true;
        StapmText.Text = $"{StapmSlider.Value:0.0} W";
        SlowText.Text = $"{SlowSlider.Value:0.0} W (≈{SlowSlider.Value * 0.9:0.0} allowed)";
        FastText.Text = $"{FastSlider.Value:0.0} W (≈{FastSlider.Value * 0.9:0.0} allowed)";
        TempGrid.IsEnabled = TempCheck.IsChecked == true;
        TctlText.Text = $"{TctlSlider.Value:0} °C";
        EppSlider.IsEnabled = EppCheck.IsChecked == true;
        EppText.Text = EppCheck.IsChecked == true ? $"{EppSlider.Value:0} (0 = speed, 100 = battery)" : "your own setting";

        var mode = FanModeCombo.SelectedItem is ComboBoxItem m ? (FanMode)m.Tag : FanMode.Auto;
        CurveCombo.Visibility = mode == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;
        FanFixedSlider.Visibility = mode == FanMode.Fixed ? Visibility.Visible : Visibility.Collapsed;
        FanFixedText.Visibility = FanFixedSlider.Visibility;
        FanFixedText.Text = $"{FanFixedSlider.Value:0} RPM";
        FanDetailLabel.Text = mode switch { FanMode.Curve => "Curve", FanMode.Fixed => "Speed", _ => "" };

        ApplyNowButton.Visibility = active && !preset ? Visibility.Visible : Visibility.Collapsed;
        ApplyHint.Text = preset
            ? "Presets can only be shown or hidden."
            : active
                ? "This is the active profile. Fan changes apply at once; power, temperature and CPU changes need Apply now."
                : "Changes save automatically and take effect when you select this profile.";
    }

    private void Editor_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _edit is null) return;
        ReadEditor();
        UpdateEditorState();
        ScheduleProfileSave();
    }

    private void ScheduleProfileSave()
    {
        _profileSave.Stop();
        _profileSave.Start();
    }

    /// <summary>Commits the working copy (presets: Visible only) and refreshes the list row.</summary>
    private void FlushProfile()
    {
        if (!_profileSave.IsEnabled || _edit is null) return;
        _profileSave.Stop();
        var copy = Clone(_edit);
        _hw.UpdateSettings(s =>
        {
            var i = s.Profiles.FindIndex(p => p.Id == copy.Id);
            if (i < 0) return;
            if (s.Profiles[i].IsPreset) s.Profiles[i].Visible = copy.Visible;
            else s.Profiles[i] = copy;
        });
        RefreshProfileList(copy.Id);
    }

    private async void ApplyNow_Click(object sender, RoutedEventArgs e)
    {
        if (_edit is null) return;
        FlushProfile();
        var id = _edit.Id;
        ApplyNowButton.IsEnabled = false;
        ApplyHint.Text = "Applying…";
        try
        {
            await Task.Run(() => _hw.ApplyProfile(id));
            ApplyHint.Text = "Applied.";
        }
        catch (Exception ex)
        {
            ApplyHint.Text = $"Apply failed: {ex.Message}";
        }
        ApplyNowButton.IsEnabled = true;
    }

    // ================= Power source =================

    private void RefreshAutoSwitch()
    {
        var wasLoading = _loading;
        _loading = true;
        var rule = _hw.Settings.AutoSwitch;
        AutoSwitchCheck.IsChecked = rule.Enabled;
        foreach (var combo in new[] { AutoAcCombo, AutoBatteryCombo })
        {
            combo.Items.Clear();
            // Guid.Empty stands for "leave the profile alone" (null in settings)
            combo.Items.Add(Item("Don't change", Guid.Empty));
            foreach (var p in _hw.Settings.Profiles) combo.Items.Add(Item(p.Name, p.Id));
        }
        Select(AutoAcCombo, rule.OnAc ?? Guid.Empty);
        Select(AutoBatteryCombo, rule.OnBattery ?? Guid.Empty);
        _loading = wasLoading;
        UpdateAutoSwitchState();
    }

    private void AutoSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        static Guid? Pick(ComboBox c) => c.SelectedItem is ComboBoxItem { Tag: Guid g } && g != Guid.Empty ? g : null;
        // Read the controls here on the UI thread; UpdateSettings only gets plain values
        var rule = new PowerSourceSwitching
        {
            Enabled = AutoSwitchCheck.IsChecked == true,
            OnAc = Pick(AutoAcCombo),
            OnBattery = Pick(AutoBatteryCombo),
        };
        _hw.UpdateSettings(s => s.AutoSwitch = rule);
        UpdateAutoSwitchState();
    }

    private void UpdateAutoSwitchState()
    {
        var rule = _hw.Settings.AutoSwitch;
        AutoSwitchGrid.IsEnabled = rule.Enabled;
        var battery = rule.OnBattery is Guid id ? _hw.Settings.FindProfile(id) : null;
        AutoSwitchNote.Text = battery is { Base: FirmwareBase.Performance, Power.Custom: false }
            ? $"Note: on battery HP Performance gets Balanced's limits, so '{battery.Name}' won't be faster than Balanced there."
            : "";

        var sb = new StringBuilder();
        // Sustained = the lower of STAPM and slow PPT, as in ProfileText.Limits
        sb.AppendLine($"{"",-13}{"Plugged in",-30}On battery");
        sb.AppendLine($"{"",-13}{"sustained · bursts · surface",-30}");
        foreach (var b in Enum.GetValues<FirmwareBase>())
        {
            static string Cell(FirmwareLimits f) => $"{Math.Min(f.StapmW, f.SlowW),2:0} W · {f.FastW,2:0} W · {f.SkinC} °C";
            sb.AppendLine($"{b,-13}{Cell(Defaults.Firmware(b, true)),-30}{Cell(Defaults.Firmware(b, false))}");
        }
        FirmwareTable.Text = sb.ToString().TrimEnd();
    }

    // ================= Fan curves =================

    private void RefreshCurveList(Guid? select)
    {
        _loading = true;
        CurveList.ItemsSource = null;
        CurveList.ItemsSource = _hw.Settings.FanCurves.ToList();
        _loading = false;
        CurveList.SelectedItem = _hw.Settings.FanCurves.FirstOrDefault(c => c.Id == select) ?? _hw.Settings.FanCurves.FirstOrDefault();
    }

    private void CurveList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CurveList.SelectedItem is not FanCurve selected) return;
        if (_curveEdit?.Id == selected.Id) return;
        FlushCurve();
        _curveEdit = Clone(selected);
        // The editor has a fixed number of points
        while (_curveEdit.Points.Count < CurvePointCount)
            _curveEdit.Points.Add(new CurvePoint { TempC = Math.Min(95, (_curveEdit.Points.LastOrDefault()?.TempC ?? 50) + 5), Rpm = _curveEdit.Points.LastOrDefault()?.Rpm ?? EcMap.MaxRpm });
        _curveEdit.Points = _curveEdit.Points.OrderBy(p => p.TempC).Take(CurvePointCount).ToList();

        _loading = true;
        CurveNameBox.Text = _curveEdit.Name;
        for (var i = 0; i < CurvePointCount; i++)
        {
            _pointRows[i].Temp.Value = _curveEdit.Points[i].TempC;
            _pointRows[i].Rpm.Value = _curveEdit.Points[i].Rpm;
        }
        _loading = false;
        SyncPointsFromSliders();
        var users = _hw.Settings.Profiles.Where(p => p.Fan.Mode == FanMode.Curve && p.Fan.CurveId == _curveEdit.Id).Select(p => p.Name).ToList();
        CurveUsage.Text = users.Count > 0 ? $"Used by: {string.Join(", ", users)}" : "Not used by any profile yet.";
        DrawCurve();
    }

    private void BuildPointRows()
    {
        for (var i = 0; i < CurvePointCount; i++)
        {
            PointsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = $"Point {i + 1}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            var temp = new Slider { Minimum = 35, Maximum = 95, TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            var tempText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            var rpm = new Slider { Minimum = EcMap.MinRpm, Maximum = EcMap.MaxRpm, TickFrequency = 100, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            var rpmText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
            temp.ValueChanged += Point_Changed;
            rpm.ValueChanged += Point_Changed;

            foreach (var (el, col) in new (UIElement, int)[] { (label, 0), (temp, 1), (tempText, 2), (rpm, 3), (rpmText, 4) })
            {
                Grid.SetRow(el, i);
                Grid.SetColumn(el, col);
                PointsGrid.Children.Add(el);
            }
            _pointRows.Add((temp, rpm, tempText, rpmText));
        }
    }

    private void SyncPointsFromSliders()
    {
        if (_curveEdit is null) return;
        for (var i = 0; i < _pointRows.Count; i++)
        {
            var row = _pointRows[i];
            _curveEdit.Points[i].TempC = (int)row.Temp.Value;
            _curveEdit.Points[i].Rpm = (int)row.Rpm.Value;
            row.TempText.Text = $"{_curveEdit.Points[i].TempC} °C";
            row.RpmText.Text = $"{_curveEdit.Points[i].Rpm} RPM";
        }
    }

    private void Point_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _curveEdit is null) return;
        SyncPointsFromSliders();
        DrawCurve();
        ScheduleCurveSave();
    }

    private void CurveName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || _curveEdit is null) return;
        _curveEdit.Name = string.IsNullOrWhiteSpace(CurveNameBox.Text) ? "Untitled" : CurveNameBox.Text.Trim();
        ScheduleCurveSave();
    }

    private void ScheduleCurveSave()
    {
        _curveSave.Stop();
        _curveSave.Start();
    }

    private void FlushCurve()
    {
        if (!_curveSave.IsEnabled || _curveEdit is null) return;
        _curveSave.Stop();
        var copy = Clone(_curveEdit);
        copy.Points = copy.Points.OrderBy(p => p.TempC).ToList();
        _hw.UpdateSettings(s =>
        {
            var i = s.FanCurves.FindIndex(c => c.Id == copy.Id);
            if (i >= 0) s.FanCurves[i] = copy;
        });
        RefreshCurveList(copy.Id);
    }

    private void NewCurve_Click(object sender, RoutedEventArgs e)
    {
        var points = Defaults.Curves()[0].Points;
        AddCurve(new FanCurve { Name = "New curve", Points = points });
    }

    private void DuplicateCurve_Click(object sender, RoutedEventArgs e)
    {
        if (_curveEdit is null) return;
        FlushCurve();
        var copy = Clone(_curveEdit);
        copy.Id = Guid.NewGuid();
        copy.Name = $"{_curveEdit.Name} copy";
        AddCurve(copy);
    }

    private void AddCurve(FanCurve curve)
    {
        FlushCurve();
        _hw.UpdateSettings(s => s.FanCurves.Add(curve));
        _curveEdit = null;
        RefreshCurveList(curve.Id);
    }

    private void DeleteCurve_Click(object sender, RoutedEventArgs e)
    {
        if (_curveEdit is null) return;
        var id = _curveEdit.Id;
        var users = _hw.Settings.Profiles.Where(p => p.Fan.Mode == FanMode.Curve && p.Fan.CurveId == id).Select(p => p.Name).ToList();
        if (users.Count > 0)
        {
            MessageBox.Show(this, $"This curve is used by: {string.Join(", ", users)}. Change their fan setting first.", "Starcraft Command");
            return;
        }
        if (_hw.Settings.FanCurves.Count <= 1)
        {
            MessageBox.Show(this, "At least one curve must remain.", "Starcraft Command");
            return;
        }
        if (MessageBox.Show(this, $"Delete '{_curveEdit.Name}'?", "Starcraft Command", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _curveSave.Stop();
        _hw.UpdateSettings(s =>
        {
            s.FanCurves.RemoveAll(c => c.Id == id);
            foreach (var p in s.Profiles.Where(p => p.Fan.CurveId == id)) p.Fan.CurveId = null;
        });
        _curveEdit = null;
        RefreshCurveList(null);
    }

    private void Failsafe_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || TxtFailsafe is null) return;
        TxtFailsafe.Text = $"{e.NewValue:0} °C";
        DrawCurve();
        _failsafeSave.Stop();
        _failsafeSave.Start();
    }

    private void CurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawCurve();

    private void DrawCurve()
    {
        var c = CurveCanvas;
        var w = c.ActualWidth;
        var h = c.ActualHeight;
        if (w <= 0 || h <= 0 || _curveEdit is null) return;
        c.Children.Clear();

        double X(double t) => (t - ChartMinC) / (ChartMaxC - ChartMinC) * w;
        double Y(double r) => h - (r - ChartMinRpm) / (ChartMaxRpm - ChartMinRpm) * h;
        var grid = (Brush)FindResource("ControlStrokeColorDefaultBrush");
        var text = (Brush)FindResource("TextFillColorTertiaryBrush");
        var accent = (Brush)FindResource("AccentFillColorDefaultBrush");

        for (var t = 40; t <= 90; t += 10)
        {
            c.Children.Add(new Line { X1 = X(t), X2 = X(t), Y1 = 0, Y2 = h, Stroke = grid, StrokeThickness = 1 });
            AddLabel(c, $"{t}°", X(t) + 2, h - 14, text);
        }
        for (var r = 2000; r <= 6000; r += 1000)
        {
            c.Children.Add(new Line { X1 = 0, X2 = w, Y1 = Y(r), Y2 = Y(r), Stroke = grid, StrokeThickness = 1 });
            AddLabel(c, $"{r / 1000}k", 2, Y(r) - 14, text);
        }
        // Stall zone below the floor
        c.Children.Add(new Line { X1 = 0, X2 = w, Y1 = Y(EcMap.MinRpm), Y2 = Y(EcMap.MinRpm), Stroke = Brushes.IndianRed, StrokeDashArray = [4, 3] });
        AddLabel(c, "floor 1700", w - 70, Y(EcMap.MinRpm) + 1, Brushes.IndianRed);

        var sorted = _curveEdit.Points.OrderBy(p => p.TempC).ToList();
        var line = new Polyline { Stroke = accent, StrokeThickness = 2 };
        for (var t = ChartMinC; t <= ChartMaxC; t += 0.5)
        {
            var rpm = Math.Clamp(FanController.CurveRpm(sorted, t), EcMap.MinRpm, EcMap.MaxRpm);
            if (t >= FailsafeSlider.Value) rpm = EcMap.MaxRpm;
            line.Points.Add(new Point(X(t), Y(rpm)));
        }
        c.Children.Add(line);
        foreach (var p in sorted)
        {
            var dot = new Ellipse { Width = 8, Height = 8, Fill = accent };
            Canvas.SetLeft(dot, X(p.TempC) - 4);
            Canvas.SetTop(dot, Y(p.Rpm) - 4);
            c.Children.Add(dot);
        }

        if (_hw.Latest.CpuC is int now)
        {
            c.Children.Add(new Line { X1 = X(now), X2 = X(now), Y1 = 0, Y2 = h, Stroke = Brushes.Orange, StrokeThickness = 1.5, StrokeDashArray = [2, 2] });
            AddLabel(c, $"CPU {now}°", X(now) + 3, 2, Brushes.Orange);
        }
    }

    private static void AddLabel(Canvas c, string s, double x, double y, Brush brush)
    {
        var tb = new TextBlock { Text = s, FontSize = 10, Foreground = brush };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        c.Children.Add(tb);
    }

    // ================= General =================

    private void LoadStartupState()
    {
        try
        {
            StartupCheck.IsChecked = StartupTask.IsEnabled();
            var exe = StartupTask.CurrentExePath;
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var inProgramFiles = exe.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);
            StartupNote.Text = inProgramFiles
                ? $"Registers an elevated Windows Scheduled Task ({StartupTask.TaskName}) for {exe}."
                : $"Registers an elevated Windows Scheduled Task for {exe}. Installing to Program Files via install.ps1 first is recommended.";
        }
        catch (Exception ex)
        {
            StartupCheck.IsEnabled = false;
            StartupNote.Text = $"Could not query startup task: {ex.Message}";
        }
    }

    private void AiControlCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var allow = AiControlCheck.IsChecked == true;
        _hw.UpdateSettings(s => s.AllowAiControl = allow);
        AppLog.Write($"AI control {(allow ? "allowed" : "turned off")}");
    }

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enable = StartupCheck.IsChecked == true;
        try
        {
            StartupTask.SetEnabled(enable);
            LoadStartupState();
        }
        catch (Exception ex)
        {
            _loading = true;
            StartupCheck.IsChecked = !enable;
            _loading = false;
            StartupNote.Text = $"Failed to update startup task: {ex.Message}";
        }
    }

    private void SwitcherDelay_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || TxtSwitcherDelay is null) return;
        TxtSwitcherDelay.Text = $"{e.NewValue / 1000.0:0.00} s";
        _switcherDelaySave.Stop();
        _switcherDelaySave.Start();
    }

    // ================= Diagnostics =================

    private async void RefreshDiagnostics()
    {
        TxtDiagnostics.Text = "Reading…";
        try
        {
            TxtDiagnostics.Text = await Task.Run(BuildDiagnostics);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Diagnostics refresh failed: {ex.Message}");
            TxtDiagnostics.Text = $"Diagnostics unavailable: {ex.Message}";
        }
    }

    private string BuildDiagnostics()
    {
        var sb = new StringBuilder();
        var t = _hw.Latest;
        var fan = _hw.FanOverride;
        var (activeName, activeBase, activeFanDesc, autoEnabled, autoAcName, autoBatName, learned) = _hw.ReadSettings(s =>
        {
            string Target(Guid? id) => id is Guid g && s.FindProfile(g) is { } p ? p.Name : "no change";
            var a = s.ActiveProfile;
            var au = s.AutoSwitch;
            var fanDesc = fan is null ? $"profile: {ProfileText.Fan(a.Fan, s)}" : $"override: {ProfileText.Fan(fan, s)}";
            return (a.Name, a.Base, fanDesc, au.Enabled, Target(au.OnAc), Target(au.OnBattery),
                s.LearnedDefaults.OrderBy(kv => kv.Key).Select(kv => (kv.Key, kv.Value)).ToList());
        });

        sb.AppendLine($"Profile      {activeName} (base {activeBase}, EC mode {t.HpMode?.ToString() ?? "?"}), {(t.OnAc ? "AC" : "battery")}");
        sb.AppendLine($"Fan          {activeFanDesc}, manual={t.FanManual}, target={t.FanTargetRpm?.ToString() ?? "-"}, failsafe={t.FailsafeActive}");
        sb.AppendLine($"SMU          {_hw.SmuInfo ?? "-"}");
        if (_hw.EcError is not null) sb.AppendLine($"EC error     {_hw.EcError}");
        if (_hw.SmuError is not null) sb.AppendLine($"SMU error    {_hw.SmuError}");
        sb.AppendLine($"Settings     {AppLog.Folder}");
        sb.AppendLine();

        sb.AppendLine($"Auto-switch  {(autoEnabled ? $"AC -> {autoAcName}, battery -> {autoBatName}{(t.AutoSwitchPaused ? " (paused by a manual choice)" : "")}" : "off")}");
        sb.AppendLine();

        sb.AppendLine("Learned firmware defaults (enforced values; the measured table is used where none is learned)");
        if (learned.Count == 0) sb.AppendLine("  (none yet: each HP base is learned after 8 s active without custom power limits)");
        foreach (var (key, d) in learned)
            sb.AppendLine($"  {key,-16} STAPM {d.StapmW,5:0.0}  slow {d.SlowW,5:0.0}  fast {d.FastW,5:0.0} W   {d.Learned:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"  Tctl is the firmware's {Defaults.FirmwareTctlC} °C in every mode (not learned; restored when no custom Tctl is active)");
        sb.AppendLine();

        sb.AppendLine("EC registers");
        var ec = _hw.ReadEcBytes(EcFields.Select(f => f.Addr));
        foreach (var (addr, name) in EcFields)
            sb.AppendLine($"  0x{addr:X2}  {name,-28} {(ec[addr] is byte v ? $"0x{v:X2}  ({v})" : "??")}");
        sb.AppendLine();

        sb.AppendLine("SMU PM table (Renoir 0x370005)");
        if (t.Pm is { } pm)
            for (var i = 0; i < PmLabels.Length && i < pm.Raw.Count; i++)
                sb.AppendLine($"  0x{i * 4:X2}  {PmLabels[i],-26} {pm.Raw[i],8:0.0}");
        else sb.AppendLine("  (not available)");
        return sb.ToString();
    }

    private void RefreshDiagnostics_Click(object sender, RoutedEventArgs e) => RefreshDiagnostics();

    private async void ReleaseFan_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => _hw.SetFanOverride(new FanSetting { Mode = FanMode.Auto }));
        RefreshDiagnostics();
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        if (!AppLog.EnsureSafeFolder()) return;
        var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(AppLog.Folder);
        Process.Start(psi);
    }
}
