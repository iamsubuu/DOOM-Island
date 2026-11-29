using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NOVAIsland.Core.Models;
using NOVAIsland.Core.ViewModels;
using Windows.UI;

namespace NOVAIsland.App.Views.Island;

public sealed partial class SystemPanelView : UserControl
{
    private SystemViewModel? _vm;
    private bool _updatingUi;
    private bool _switchingAudioDevice;
    private readonly List<AudioDeviceChipEntry> _deviceChips = [];

    private sealed record AudioDeviceChipEntry(string DeviceId, string DeviceName, Button Button, TextBlock Label);

    public SystemPanelView()
    {
        InitializeComponent();
    }

    public void Bind(SystemViewModel vm)
    {
        _vm = vm;
        _vm.PropertyChanged += (_, _) => DispatcherQueue.TryEnqueue(Refresh);
        Refresh();
    }

    private void Refresh()
    {
        if (_vm is null) return;
        _updatingUi = true;
        try
        {
            var m = _vm.Metrics;
            WifiValueText.Text = m.WifiConnected ? m.WifiNetwork : "Disconnected";
            BatteryPctText.Text = m.HasBattery ? $"{m.BatteryLevel}%" : "AC Power";
            BatteryStateText.Text = !m.HasBattery ? "Desktop" : m.IsCharging ? "Charging" : "On Battery";
            MicStateText.Text = m.MicMuted ? "Muted" : m.MicActive ? "In Use" : "Ready";
            CamStateText.Text = m.CameraActive ? "In Use" : "Standby";

            VolumeSlider.Value = m.IsMuted ? 0 : m.Volume;
            VolumePctText.Text = $"{(m.IsMuted ? 0 : m.Volume)}%";

            BrightnessSlider.IsEnabled = m.BrightnessSupported;
            BrightnessSlider.Value = m.Brightness;
            BrightnessPctText.Text = m.BrightnessSupported ? $"{m.Brightness}%" : "N/A";

            CpuPctText.Text = $"{m.CpuUsage}%";
            CpuBar.Value = m.CpuUsage;
            RamText.Text = SystemViewModel.FormatMemorySummary(m.RamUsedGb, m.RamTotalGb);
            RamBar.Value = m.RamUsage;

            RefreshAudioDevices(m.AudioDevices, m.ActiveAudioDeviceId);
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void RefreshAudioDevices(IReadOnlyList<AudioDevice> devices, string? activeDeviceId)
    {
        var sameOrder = _deviceChips.Count == devices.Count &&
                        _deviceChips.Zip(devices).All(p =>
                            string.Equals(p.First.DeviceId, p.Second.Id, StringComparison.Ordinal) &&
                            string.Equals(p.First.DeviceName, p.Second.Name, StringComparison.Ordinal));

        if (!sameOrder)
        {
            AudioDevicesGrid.Children.Clear();
            AudioDevicesGrid.RowDefinitions.Clear();
            _deviceChips.Clear();

            var rowCount = (devices.Count + 1) / 2;
            for (var r = 0; r < rowCount; r++)
            {
                AudioDevicesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (var i = 0; i < devices.Count; i++)
            {
                var dev = devices[i];
                var label = new TextBlock
                {
                    Text = dev.Name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var btn = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    FontSize = 11.5,
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1)
                };
                ToolTipService.SetToolTip(btn, dev.Name);

                var id = dev.Id;
                btn.Click += async (_, _) => await OnAudioDeviceClickAsync(id);

                Grid.SetRow(btn, i / 2);
                Grid.SetColumn(btn, i % 2);
                AudioDevicesGrid.Children.Add(btn);
                _deviceChips.Add(new AudioDeviceChipEntry(dev.Id, dev.Name, btn, label));
            }
        }

        // Update active highlight in place only when state changes so buttons are never destroyed or repainted on idle polls.
        foreach (var chip in _deviceChips)
        {
            var selected = string.Equals(chip.DeviceId, activeDeviceId, StringComparison.Ordinal);
            if (chip.Button.Tag is bool prevSelected && prevSelected == selected)
            {
                continue;
            }

            chip.Button.Tag = selected;
            chip.Button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            chip.Button.Background = new SolidColorBrush(selected ? Color.FromArgb(34, 255, 255, 255) : Color.FromArgb(10, 255, 255, 255));
            chip.Button.Foreground = new SolidColorBrush(selected ? Colors.White : Color.FromArgb(255, 172, 172, 184));
            chip.Button.BorderBrush = new SolidColorBrush(selected ? Color.FromArgb(64, 255, 255, 255) : Color.FromArgb(20, 255, 255, 255));
        }
    }

    private async Task OnAudioDeviceClickAsync(string deviceId)
    {
        if (_vm is null || _switchingAudioDevice)
        {
            return;
        }

        _switchingAudioDevice = true;
        try
        {
            if (await _vm.SelectAudioDeviceAsync(deviceId))
            {
                await _vm.RefreshAsync();
            }
        }
        finally
        {
            _switchingAudioDevice = false;
        }
    }

    private async void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingUi || _vm is null) return;
        var val = (int)Math.Round(e.NewValue);
        VolumePctText.Text = $"{val}%";
        await _vm.SetVolumeAsync(val, val == 0);
    }

    private async void OnBrightnessChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingUi || _vm is null || !BrightnessSlider.IsEnabled) return;
        var val = (int)Math.Round(e.NewValue);
        BrightnessPctText.Text = $"{val}%";
        await _vm.SetBrightnessAsync(val);
    }

    private async void OnToggleMuteClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            await _vm.ToggleMuteAsync();
            await _vm.RefreshAsync();
        }
    }

    private async void OnToggleMicClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            await _vm.ToggleMicMuteAsync();
            await _vm.RefreshAsync();
        }
    }
}
