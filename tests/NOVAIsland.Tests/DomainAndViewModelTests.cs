using NOVAIsland.Core.Enums;
using NOVAIsland.Core.Interfaces;
using NOVAIsland.Core.Models;
using NOVAIsland.Core.Protocol;
using NOVAIsland.Core.Services;
using NOVAIsland.Core.ViewModels;
using NSubstitute;
using System.Text;
using Xunit;

namespace NOVAIsland.Tests;

public sealed class DomainAndViewModelTests
{
    [Fact]
    public void LrcParser_ShouldParseSortedLinesWithOffsetAndMultiTags()
    {
        const string lrc = """
            [ar:Test Artist]
            [ti:Test Track]
            [offset:500]
            [00:10.50][00:30.00]Chorus line
            [00:05.00]Opening line
            """;

        var lines = LrcParser.ParseSynced(lrc);

        Assert.Equal(3, lines.Count);
        Assert.Equal("Opening line", lines[0].Text);
        Assert.Equal(4.5, lines[0].TimeSeconds, 2);
        Assert.Equal("Chorus line", lines[1].Text);
        Assert.Equal(10.0, lines[1].TimeSeconds, 2);
        Assert.Equal(29.5, lines[2].TimeSeconds, 2);

        Assert.Equal(1, LrcParser.FindActiveLineIndex(lines, 12.0));
    }

    [Fact]
    public void SensitiveContentDetector_ShouldIdentifySecretsAndExcludedApps()
    {
        Assert.True(SensitiveContentDetector.LooksSensitive("ghp_1234567890abcdef123456"));
        Assert.True(SensitiveContentDetector.LooksSensitive("-----BEGIN OPENSSH PRIVATE KEY-----"));
        Assert.False(SensitiveContentDetector.LooksSensitive("Regular copied sentence"));

        Assert.True(SensitiveContentDetector.IsExcludedApp("1Password", ["1Password.exe", "Bitwarden.exe"]));
        Assert.False(SensitiveContentDetector.IsExcludedApp("notepad.exe", ["1Password.exe"]));
        Assert.Equal(ClipboardItemType.Link, SensitiveContentDetector.ClassifyText("https://lrclib.net/api"));
    }

    [Fact]
    public void TimerViewModel_ShouldAdvancePomodoroAndRecordLaps()
    {
        var vm = new TimerViewModel();
        string? completedMessage = null;
        vm.TimerCompleted += (_, msg) => completedMessage = msg;

        vm.SetPomodoroPhase(PomodoroPhase.Focus);
        vm.PomodoroRemainingSeconds = 1;
        vm.IsPomodoroRunning = true;

        vm.TickOneSecond();

        Assert.False(vm.IsPomodoroRunning);
        Assert.Equal(1, vm.PomodoroSessionsCompleted);
        Assert.Equal(PomodoroPhase.ShortBreak, vm.PomodoroPhase);
        Assert.NotNull(completedMessage);

        vm.SelectTab(TimerTab.Stopwatch);
        vm.ToggleActiveTimer();
        vm.TickStopwatchTenth();
        vm.LapStopwatch();
        Assert.Single(vm.StopwatchLaps);
        Assert.Equal(1, vm.StopwatchLaps[0]);
    }

    [Fact]
    public async Task ClipboardViewModel_ShouldFilterPinAndSortCorrectly()
    {
        var repo = Substitute.For<IClipboardRepository>();
        var monitor = Substitute.For<IClipboardMonitorService>();

        var t0 = DateTimeOffset.UtcNow;
        repo.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new List<ClipboardItem>
        {
            new("1", ClipboardItemType.Text, "hello world", "Note", null, null, "Notepad", t0, Pinned: false),
            new("2", ClipboardItemType.Link, "https://example.com", "Docs", null, null, "Edge", t0.AddMinutes(-5), Pinned: true),
        });

        var vm = new ClipboardViewModel(repo, monitor);
        await vm.LoadAsync();

        Assert.Equal(2, vm.TotalCount);
        Assert.Equal(1, vm.PinnedCount);
        Assert.Equal("2", vm.FilteredItems[0].Id); // Pinned item comes first

        vm.SetFilter(ClipboardFilterKind.Text);
        Assert.Single(vm.FilteredItems);
        Assert.Equal("1", vm.FilteredItems[0].Id);
    }

    [Fact]
    public void SpringPhysicsConfigMapper_ShouldRespectReduceMotion()
    {
        var instant = SpringPhysicsConfigMapper.FromPreset(AnimationPreset.Fluid, 1.0, reduceMotion: true);
        Assert.True(instant.Instant);

        var snappy = SpringPhysicsConfigMapper.FromPreset(AnimationPreset.Snappy, 1.5, reduceMotion: false);
        Assert.False(snappy.Instant);
        Assert.True(snappy.Period < TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public async Task SystemViewModel_SelectAudioDeviceAsync_ShouldUpdateActiveDeviceOnlyOnSuccess()
    {
        var service = Substitute.For<ISystemMonitorService>();
        var initial = new SystemMetrics(
            BatteryLevel: 100,
            HasBattery: false,
            IsCharging: true,
            Volume: 20,
            IsMuted: false,
            Brightness: 100,
            BrightnessSupported: false,
            WifiConnected: true,
            WifiNetwork: "Wi-Fi",
            WifiSignal: 4,
            MicActive: false,
            MicMuted: false,
            CameraActive: false,
            CpuUsage: 15,
            RamUsage: 50,
            RamUsedGb: 4.0,
            RamTotalGb: 8.0,
            ActiveAudioDeviceId: "dev-1",
            AudioDevices:
            [
                new AudioDevice("dev-1", "Speakers", AudioDeviceKind.Speakers, "48 kHz"),
                new AudioDevice("dev-2", "HDMI", AudioDeviceKind.Speakers, "48 kHz")
            ]);
        service.CaptureMetricsAsync(Arg.Any<CancellationToken>()).Returns(initial);
        service.SetDefaultAudioDeviceAsync("dev-2", Arg.Any<CancellationToken>()).Returns(true);
        service.SetDefaultAudioDeviceAsync("dev-missing", Arg.Any<CancellationToken>()).Returns(false);

        var vm = new SystemViewModel(service);
        await vm.RefreshAsync();

        Assert.False(await vm.SelectAudioDeviceAsync(null));
        Assert.False(await vm.SelectAudioDeviceAsync("dev-missing"));
        Assert.Equal("dev-1", vm.Metrics.ActiveAudioDeviceId);

        Assert.True(await vm.SelectAudioDeviceAsync("dev-2"));
        Assert.Equal("dev-2", vm.Metrics.ActiveAudioDeviceId);
        Assert.Equal("6.1 / 8 GB", SystemViewModel.FormatMemorySummary(6.1, 8.0));
        Assert.Equal("5.6 / 8 GB", SystemViewModel.FormatMemorySummary(5.6, 8.0));
        Assert.Equal("6.0 / 16 GB", SystemViewModel.FormatMemorySummary(6.0, 16.0));
    }

    [Fact]
    public void LyricsViewModel_IsFloatingOpen_ShouldRaisePropertyChanged()
    {
        var lyricsService = Substitute.For<ILyricsService>();
        var bridge = Substitute.For<IBrowserMediaBridge>();
        var music = new MusicViewModel(bridge);
        var lyrics = new LyricsViewModel(lyricsService, music);

        var changedProps = new List<string?>();
        lyrics.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        Assert.False(lyrics.IsFloatingOpen);
        lyrics.IsFloatingOpen = true;
        Assert.True(lyrics.IsFloatingOpen);
        lyrics.IsFloatingOpen = false;
        Assert.False(lyrics.IsFloatingOpen);
        Assert.Contains(nameof(LyricsViewModel.IsFloatingOpen), changedProps);
    }

    [Fact]
    public void FloatingWindowBoundsHelper_ShouldResizeEdgesAndClampToMinSize()
    {
        var start = new PixelRect(100, 100, 460, 460); // 360x360

        // Bottom-right expand
        var br = FloatingWindowBoundsHelper.ComputeResizedBounds(start, FloatingWindowBoundsHelper.HitBottomRight, 40, 20, 240, 240);
        Assert.Equal(new PixelRect(100, 100, 500, 480), br);

        // Top-left shrink past minimum clamps cleanly to 240x240 anchored at bottom-right
        var tlClamped = FloatingWindowBoundsHelper.ComputeResizedBounds(start, FloatingWindowBoundsHelper.HitTopLeft, 200, 200, 240, 240);
        Assert.Equal(new PixelRect(220, 220, 460, 460), tlClamped);
        Assert.Equal(240, tlClamped.Width);
        Assert.Equal(240, tlClamped.Height);

        // Top-right expand
        var tr = FloatingWindowBoundsHelper.ComputeResizedBounds(start, FloatingWindowBoundsHelper.HitTopRight, 30, -25, 240, 240);
        Assert.Equal(new PixelRect(100, 75, 490, 460), tr);
    }
}
