using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Arctis7PlusWidget.Services;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Forms = System.Windows.Forms;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using ProgressBar = System.Windows.Controls.ProgressBar;

namespace Arctis7PlusWidget;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush AccentBrush = new(Color.FromRgb(255, 85, 0));
    private static readonly SolidColorBrush TabBrush = new(Color.FromRgb(34, 40, 54));
    private static readonly SolidColorBrush TabTextBrush = new(Color.FromRgb(214, 220, 232));
    private static readonly SolidColorBrush BatteryRedBrush = new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush BatteryAmberBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BatteryGreenBrush = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush SignalActiveBrush = new(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush SignalDimBrush = new(Color.FromRgb(42, 49, 66));
    private static readonly SolidColorBrush BadgeRedBrush = new(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush BadgeRedBackgroundBrush = new(Color.FromRgb(59, 24, 24));
    private static readonly SolidColorBrush BadgeAmberBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BadgeAmberBackgroundBrush = new(Color.FromRgb(59, 45, 20));
    private static readonly SolidColorBrush BadgeGreenBrush = new(Color.FromRgb(74, 222, 128));
    private static readonly SolidColorBrush BadgeGreenBackgroundBrush = new(Color.FromRgb(29, 51, 38));

    private readonly ArctisHidService _hid = new();
    private readonly AudioTelemetryService _audio = new();
    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _throughputHistory = new();
    private readonly Slider[] _eqSliders = new Slider[10];
    private readonly TextBlock[] _eqValueLabels = new TextBlock[10];

    private Forms.NotifyIcon? _trayIcon;
    private int _tickCount;
    private int _activeTab;
    private bool _hidPollInFlight;
    private bool _isUpdatingUi;
    private bool _isCompact;
    private bool _isOutputMuted;
    private bool _isMicMuted;

    private static string CustomEqPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Arctis7PlusWidget",
        "custom-eq.json");

    public MainWindow()
    {
        InitializeComponent();
        BuildEqualizerSliders();
        SetupTrayIcon();
        SwitchTab(0);

        for (int i = 0; i < 40; i++) _throughputHistory.Enqueue(0);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += Timer_Tick;
        _timer.Start();

        Loaded += async (_, _) => await SyncSettingsFromHeadsetAsync();
        Closing += (_, _) =>
        {
            _timer.Stop();
            _trayIcon?.Dispose();
            _hid.Dispose();
            _audio.Dispose();
        };
    }

    private void BuildEqualizerSliders()
    {
        string[] labels = ["32", "64", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];
        for (int i = 0; i < 10; i++)
        {
            EqBandsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var panel = new Grid();
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var valTxt = new TextBlock
            {
                Text = "0.0",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 9.5,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2)
            };
            Grid.SetRow(valTxt, 0);

            int bandIdx = i;
            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = -12.0,
                Maximum = 12.0,
                TickFrequency = 0.5,
                IsSnapToTickEnabled = true,
                Value = 0.0,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 2)
            };
            slider.ValueChanged += (_, e) =>
            {
                _eqValueLabels[bandIdx].Text = e.NewValue >= 0 ? $"+{e.NewValue:0.0}" : $"{e.NewValue:0.0}";
            };
            Grid.SetRow(slider, 1);

            var freqTxt = new TextBlock
            {
                Text = labels[i],
                Foreground = new SolidColorBrush(Color.FromRgb(125, 136, 161)),
                FontSize = 9.5,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            Grid.SetRow(freqTxt, 2);

            panel.Children.Add(valTxt);
            panel.Children.Add(slider);
            panel.Children.Add(freqTxt);
            Grid.SetColumn(panel, i);
            EqBandsGrid.Children.Add(panel);

            _eqSliders[i] = slider;
            _eqValueLabels[i] = valTxt;
        }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Arctis 7+ Widget",
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show Widget", null, (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
        menu.Items.Add("Exit", null, (_, _) => Close());
        _trayIcon.ContextMenuStrip = menu;
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        if (_activeTab == 0 || _activeTab == 1)
        {
            bool pollSessions = _activeTab == 1 && _tickCount % 5 == 0;
            UpdateAudioTelemetry(pollSessions);
        }

        _tickCount++;
        if (_tickCount % 10 == 0 && !_hidPollInFlight)
        {
            _hidPollInFlight = true;
            try
            {
                var status = await Task.Run(() => _hid.ReadStatus());
                ApplyHidStatus(status);
            }
            finally
            {
                _hidPollInFlight = false;
            }
        }
    }

    private void UpdateAudioTelemetry(bool pollSessions)
    {
        var t = _audio.Sample(includeSessions: pollSessions);

        // Top throughput card
        FormatText.Text = $"{t.SampleRateHz / 1000.0:0.#}kHz·{t.BitsPerSample}b";
        ThroughputText.Text = t.ActiveAudioKbps > 0
            ? $"{t.ActiveAudioKbps:0} kbps"
            : "0 kbps (Idle)";

        _throughputHistory.Enqueue(t.ActiveAudioKbps);
        while (_throughputHistory.Count > 40) _throughputHistory.Dequeue();
        RenderSparkline(t.MaxAudioKbps > 0 ? t.MaxAudioKbps : 2304.0);

        // Stereo & Mic meters (Telemetry tab)
        EndpointNameText.Text = t.OutputEndpointName;
        LeftPeakBar.Value = t.OutputLeftPeak * 100.0;
        RightPeakBar.Value = t.OutputRightPeak * 100.0;
        MicPeakBar2.Value = t.MicPeak * 100.0;

        LeftDbText.Text = $"{t.OutputDbFs:0.0} dB";
        RightDbText.Text = $"{(t.OutputRightPeak > 0.000015f ? Math.Max(-96.0, 20.0 * Math.Log10(t.OutputRightPeak)) : -96.0):0.0} dB";
        MicDbText.Text = $"{t.MicDbFs:0.0} dB";

        AudioFormatDetailText.Text = $"Format: {t.SampleRateHz} Hz · {t.BitsPerSample}-bit · {t.Channels}ch";
        PeakBitrateText.Text = $"Peak Rate: {t.PeakAudioKbps:0} kbps";
        TotalStreamedText.Text = $"Session Data: {t.TotalStreamedMb:0.00} MB";

        _isUpdatingUi = true;
        try
        {
            if (!OutputVolSlider.IsMouseCaptureWithin)
            {
                OutputVolSlider.Value = t.OutputVolumePercent;
                OutputVolText.Text = $"{t.OutputVolumePercent}% ({t.OutputVolumeDb:0.#}dB)";
            }
            if (!MicVolSlider.IsMouseCaptureWithin)
            {
                MicVolSlider.Value = t.MicVolumePercent;
                MicVolText.Text = $"{t.MicVolumePercent}% ({t.MicVolumeDb:0.#}dB)";
            }
            _isOutputMuted = t.IsOutputMuted;
            _isMicMuted = t.IsMicMuted;
            MuteOutBtn.Content = t.IsOutputMuted ? "🔇" : "🔊";
            MuteMicBtn.Content = t.IsMicMuted ? "🚫" : "🎙";
        }
        finally
        {
            _isUpdatingUi = false;
        }

        if (pollSessions)
        {
            RenderAppSessions(t.ActiveSessions);
        }
    }

    private void RenderAppSessions(IReadOnlyList<AppAudioSession> sessions)
    {
        AppSessionsPanel.Children.Clear();
        if (sessions.Count == 0)
        {
            AppSessionsPanel.Children.Add(new TextBlock
            {
                Text = "No active audio apps on this endpoint",
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                FontSize = 10.5
            });
            return;
        }

        foreach (var s in sessions)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var namePanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            namePanel.Children.Add(new TextBlock
            {
                Text = s.ProcessName,
                Foreground = s.IsActive ? Brushes.White : new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            namePanel.Children.Add(new ProgressBar
            {
                Height = 2,
                Minimum = 0,
                Maximum = 100,
                Value = s.PeakLevel * 100.0,
                Background = new SolidColorBrush(Color.FromRgb(35, 41, 56)),
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 2, 6, 0)
            });
            Grid.SetColumn(namePanel, 0);

            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                Value = s.VolumePercent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0)
            };
            var pctTxt = new TextBlock
            {
                Text = $"{s.VolumePercent}%",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            uint pid = s.ProcessId;
            slider.ValueChanged += (_, e) =>
            {
                int val = (int)Math.Round(e.NewValue);
                pctTxt.Text = $"{val}%";
                _audio.SetSessionVolume(pid, val);
            };
            Grid.SetColumn(slider, 1);
            Grid.SetColumn(pctTxt, 2);

            bool muted = s.IsMuted;
            var muteBtn = new Button
            {
                Style = (Style)FindResource("PillButton"),
                Content = muted ? "🔇" : "🔊",
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(5, 0, 0, 0),
                FontSize = 10
            };
            muteBtn.Click += (_, _) =>
            {
                muted = !muted;
                _audio.SetSessionMuted(pid, muted);
                muteBtn.Content = muted ? "🔇" : "🔊";
            };
            Grid.SetColumn(muteBtn, 3);

            row.Children.Add(namePanel);
            row.Children.Add(slider);
            row.Children.Add(pctTxt);
            row.Children.Add(muteBtn);
            AppSessionsPanel.Children.Add(row);
        }
    }

    private void RenderSparkline(double maxScale)
    {
        double w = SparklineCanvas.ActualWidth > 10 ? SparklineCanvas.ActualWidth : 120;
        double h = SparklineCanvas.ActualHeight > 4 ? SparklineCanvas.ActualHeight : 22;
        var pts = new PointCollection();
        int count = _throughputHistory.Count;
        int idx = 0;
        foreach (double val in _throughputHistory)
        {
            double x = count > 1 ? (idx * w / (count - 1)) : w;
            double norm = Math.Clamp(val / maxScale, 0, 1);
            double y = h - 2 - (norm * (h - 4));
            pts.Add(new Point(x, y));
            idx++;
        }
        Sparkline.Points = pts;
    }

    private void ApplyHidStatus(ArctisStatus s)
    {
        PortFirmwareText.Text = $"USB: {s.UsbLocationInfo}  ·  FW: {s.FirmwareVersion}";
        RawB0Text.Text = s.RawB0Hex;
        HidPathText.Text = string.IsNullOrEmpty(s.DevicePath) ? "--" : s.DevicePath;

        RttRangeText.Text = $"Min/Avg/Max: {s.RttMinMs:0.00} / {s.RttAvgMs:0.00} / {s.RttMaxMs:0.00} ms";
        PacketsText.Text = $"Pkts Tx/Rx/Drop: {s.PacketsSent} / {s.PacketsReceived} / {s.PacketsDropped}";
        HidBpsDetailText.Text = $"HID Bandwidth: {s.HidThroughputBytesPerSec:0} B/s";

        if (!s.DongleConnected)
        {
            SetBadge("DONGLE MISSING", "#EF4444", "#3B1818");
            BatteryPercentText.Text = "--%";
            BatteryStepText.Text = "";
            BatteryBar.Value = 0;
            BatteryStateText.Text = "No USB dongle";
            BatteryEstText.Text = "Est: --";
            LinkQualityText.Text = "0%";
            RttText.Text = "RTT: -- ms";
            JitterText.Text = "Jitter: -- ms";
            UpdateSignalBars(0);
            HidRateText.Text = "HID: 0 B/s";
            if (_trayIcon is not null) _trayIcon.Text = "Arctis 7+: Dongle Missing";
            return;
        }

        if (!s.HeadsetOnline)
        {
            SetBadge("HEADSET OFF", "#F59E0B", "#3B2D14");
            BatteryPercentText.Text = "--%";
            BatteryStepText.Text = "";
            BatteryBar.Value = 0;
            BatteryStateText.Text = "Headset powered off";
            BatteryEstText.Text = "Est: --";
            LinkQualityText.Text = "Standby";
            RttText.Text = $"RTT: {s.RttMs:0.00} ms";
            JitterText.Text = $"Jitter: {s.JitterMs:0.00} ms";
            UpdateSignalBars(1);
        }
        else
        {
            SetBadge("WIRELESS ON", "#4ADE80", "#1D3326");
            BatteryPercentText.Text = $"{s.BatteryPercent}%";
            BatteryStepText.Text = $"(L{s.BatteryStep}/4)";
            BatteryBar.Value = s.BatteryPercent;
            BatteryBar.Foreground = s.BatteryPercent switch
            {
                <= 25 => BatteryRedBrush,
                <= 50 => BatteryAmberBrush,
                _ => BatteryGreenBrush
            };
            BatteryStateText.Text = s.IsCharging ? "⚡ Charging" : "On Battery";
            BatteryEstText.Text = s.IsCharging ? "Charging via USB" : $"Est: ~{s.EstimatedHoursRemaining:0.#}h left";

            LinkQualityText.Text = $"{s.LinkReliabilityPercent:0.#}%";
            RttText.Text = $"RTT: {s.RttMs:0.00} ms";
            JitterText.Text = $"Jitter: {s.JitterMs:0.00} ms";
            int bars = s.LinkReliabilityPercent >= 95 ? 4 : s.LinkReliabilityPercent >= 75 ? 3 : 2;
            UpdateSignalBars(bars);

            if (_trayIcon is not null)
                _trayIcon.Text = $"Arctis 7+: {s.BatteryPercent}% {(s.IsCharging ? "(Charging)" : $"(~{s.EstimatedHoursRemaining:0.#}h)")}";
        }

        HidRateText.Text = $"HID: {s.HidThroughputBytesPerSec:0} B/s";

        int total = s.ChatMixGamePercent + s.ChatMixChatPercent;
        double ratio = total > 0 ? (s.ChatMixGamePercent * 100.0 / total) : 50.0;
        ChatMixBar.Value = ratio;
        ChatMixText.Text = $"G {s.ChatMixGamePercent} · C {s.ChatMixChatPercent}";
    }

    private void SetBadge(string text, string fgHex, string bgHex)
    {
        StatusBadgeText.Text = text;
        SolidColorBrush foreground = fgHex switch
        {
            "#EF4444" => BadgeRedBrush,
            "#F59E0B" => BadgeAmberBrush,
            _ => BadgeGreenBrush
        };
        SolidColorBrush background = bgHex switch
        {
            "#3B1818" => BadgeRedBackgroundBrush,
            "#3B2D14" => BadgeAmberBackgroundBrush,
            _ => BadgeGreenBackgroundBrush
        };
        StatusBadgeText.Foreground = foreground;
        StatusDot.Fill = foreground;
        StatusBadge.Background = background;
    }

    private void UpdateSignalBars(int activeBars)
    {
        SigBar1.Fill = activeBars >= 1 ? SignalActiveBrush : SignalDimBrush;
        SigBar2.Fill = activeBars >= 2 ? SignalActiveBrush : SignalDimBrush;
        SigBar3.Fill = activeBars >= 3 ? SignalActiveBrush : SignalDimBrush;
        SigBar4.Fill = activeBars >= 4 ? SignalActiveBrush : SignalDimBrush;
    }

    private async Task SyncSettingsFromHeadsetAsync()
    {
        var settings = await Task.Run(() => _hid.ReadAudioSettings());
        if (settings is null) return;

        Raw20Text.Text = settings.Raw20Hex;
        _isUpdatingUi = true;
        try
        {
            for (int i = 0; i < 10; i++)
            {
                _eqSliders[i].Value = settings.EqualizerBandsDb[i];
            }
            HighlightSidetoneButton(settings.SidetoneLevel);
            InactiveSlider.Value = settings.InactiveMinutes;
            InactiveText.Text = settings.InactiveMinutes == 0 ? "Never" : $"{settings.InactiveMinutes} min";
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SwitchTab(int tabIndex)
    {
        _activeTab = tabIndex;
        PanelTelemetry.Visibility = tabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelMixer.Visibility = tabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelEq.Visibility = tabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelRaw.Visibility = tabIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        Button[] tabs = [TabTelemetryBtn, TabMixerBtn, TabEqBtn, TabRawBtn];
        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Background = i == tabIndex
                ? AccentBrush
                : TabBrush;
            tabs[i].Foreground = i == tabIndex
                ? Brushes.White
                : TabTextBrush;
        }

        if (tabIndex == 1)
        {
            UpdateAudioTelemetry(pollSessions: true);
        }
    }

    private void TabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            SwitchTab(idx);
        }
    }

    private void HighlightSidetoneButton(int level)
    {
        Button[] btns = [SideOffBtn, SideLowBtn, SideMedBtn, SideHighBtn];
        for (int i = 0; i < btns.Length; i++)
        {
            btns[i].Background = i == level
                ? AccentBrush
                : TabBrush;
            btns[i].Foreground = i == level
                ? Brushes.White
                : TabTextBrush;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinButton.Foreground = Topmost
            ? AccentBrush
            : new SolidColorBrush(Color.FromRgb(142, 152, 176));
    }

    private void CompactButton_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = !_isCompact;
        ExpandedBody.Visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;
        CompactButton.Content = _isCompact ? "▸" : "▾";
    }

    private void TrayButton_Click(object sender, RoutedEventArgs e) => Hide();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void OutputVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || !IsLoaded || OutputVolText is null) return;
        int pct = (int)Math.Round(e.NewValue);
        OutputVolText.Text = $"{pct}%";
        _audio.SetOutputVolume(pct);
    }

    private void MicVolSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || !IsLoaded || MicVolText is null) return;
        int pct = (int)Math.Round(e.NewValue);
        MicVolText.Text = $"{pct}%";
        _audio.SetMicVolume(pct);
    }

    private void MuteOutBtn_Click(object sender, RoutedEventArgs e)
    {
        _isOutputMuted = !_isOutputMuted;
        _audio.SetOutputMuted(_isOutputMuted);
        MuteOutBtn.Content = _isOutputMuted ? "🔇" : "🔊";
    }

    private void MuteMicBtn_Click(object sender, RoutedEventArgs e)
    {
        _isMicMuted = !_isMicMuted;
        _audio.SetMicMuted(_isMicMuted);
        MuteMicBtn.Content = _isMicMuted ? "🚫" : "🎙";
    }

    private async void SidetoneBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int level))
        {
            HighlightSidetoneButton(level);
            await Task.Run(() => _hid.SetSidetone(level));
        }
    }

    private void InactiveSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || InactiveText is null) return;
        int min = (int)Math.Round(e.NewValue);
        InactiveText.Text = min == 0 ? "Never" : $"{min} min";
    }

    private async void ApplyInactive_Click(object sender, RoutedEventArgs e)
    {
        int min = (int)Math.Round(InactiveSlider.Value);
        await Task.Run(() => _hid.SetInactiveTime(min));
    }

    private void PresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string name && ArctisHidService.EqPresets.TryGetValue(name, out var bands))
        {
            for (int i = 0; i < 10; i++)
            {
                _eqSliders[i].Value = bands[i];
            }
        }
    }

    private void SaveCustomEq_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CustomEqPath)!);
            double[] bands = _eqSliders.Select(s => s.Value).ToArray();
            File.WriteAllText(CustomEqPath, JsonSerializer.Serialize(bands));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Windows.MessageBox.Show(this, $"Could not save the custom EQ profile:\n{ex.Message}",
                "Save failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadCustomEq_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(CustomEqPath)) return;
            var bands = JsonSerializer.Deserialize<double[]>(File.ReadAllText(CustomEqPath));
            if (bands is { Length: 10 })
            {
                for (int i = 0; i < 10; i++) _eqSliders[i].Value = bands[i];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Windows.MessageBox.Show(this, $"Could not load the custom EQ profile:\n{ex.Message}",
                "Load failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SyncEq_Click(object sender, RoutedEventArgs e)
    {
        await SyncSettingsFromHeadsetAsync();
    }

    private async void ApplyEq_Click(object sender, RoutedEventArgs e)
    {
        double[] bands = _eqSliders.Select(s => s.Value).ToArray();
        await Task.Run(() => _hid.SetEqualizer(bands));
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || RootBorder is null || OpacityText is null) return;
        RootBorder.Opacity = e.NewValue;
        OpacityText.Text = $"{(int)Math.Round(e.NewValue * 100)}%";
    }
}
