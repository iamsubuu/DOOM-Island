using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NOVAIsland.Core.Enums;
using NOVAIsland.Core.ViewModels;
using Windows.UI;

namespace NOVAIsland.App.Views.Island;

public sealed partial class MusicPanelView : UserControl
{
    private MusicViewModel? _music;
    private SystemViewModel? _system;
    private IslandViewModel? _island;
    private LyricsViewModel? _lyrics;
    private bool _updatingUi;
    private string? _lastArtworkUri;
    private DateTime _lastCalendarDate = DateTime.MinValue;
    private readonly List<TabChipEntry> _tabChips = [];

    private sealed record TabChipEntry(int TabId, Button Button, FontIcon Icon, TextBlock Text);

    public MusicPanelView()
    {
        InitializeComponent();
        UpdateClock();
    }

    public void Bind(MusicViewModel music, SystemViewModel system, IslandViewModel island, LyricsViewModel lyrics)
    {
        _music = music;
        _system = system;
        _island = island;
        _lyrics = lyrics;

        _music.PropertyChanged += (_, e) => DispatcherQueue.TryEnqueue(() =>
        {
            if (e.PropertyName == nameof(MusicViewModel.LivePositionSeconds))
            {
                RefreshTimelineOnly();
            }
            else
            {
                Refresh();
            }
        });
        _music.BrowserTabs.CollectionChanged += (_, _) => DispatcherQueue.TryEnqueue(Refresh);
        _system.PropertyChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshVolume);
        _lyrics.PropertyChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshGlance);
        Refresh();
        RefreshVolume();
        RefreshGlance();
    }

    public void UpdateSpectrum(ReadOnlySpan<float> bands) => Equalizer.UpdateSpectrum(bands);

    public void UpdateClock()
    {
        var now = DateTime.Now;
        ExactTimeText.Text = now.ToString("hh:mm:ss tt");
        if (now.Date != _lastCalendarDate)
        {
            BuildCalendarStrip(now);
        }
    }

    private void BuildCalendarStrip(DateTime? referenceNow = null)
    {
        var today = (referenceNow ?? DateTime.Now).Date;
        _lastCalendarDate = today;
        CalendarMonthText.Text = today.ToString("MMM d");
        WeekDaysStrip.Children.Clear();

        for (var offset = -2; offset <= 3; offset++)
        {
            var day = today.AddDays(offset);
            var isToday = offset == 0;

            var col = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
            col.Children.Add(new TextBlock
            {
                Text = day.ToString("ddd")[..2],
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 113, 113, 122))
            });
            col.Children.Add(new TextBlock
            {
                Text = day.Day.ToString("00"),
                FontSize = 11.5,
                FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = isToday
                    ? (Brush)Application.Current.Resources["NovaAccentBrush"]
                    : new SolidColorBrush(Color.FromArgb(255, 180, 184, 196))
            });
            WeekDaysStrip.Children.Add(col);
        }
    }

    private void RefreshGlance()
    {
        if (_lyrics is null) return;
        if (_lyrics.Lines.Count > 0 && _lyrics.ActiveLineIndex >= 0 && _lyrics.ActiveLineIndex < _lyrics.Lines.Count)
        {
            GlanceHeadlineText.Text = _lyrics.Lines[_lyrics.ActiveLineIndex].Text;
            GlanceSubtextText.Text = $"{_lyrics.Source} · Live synced lyrics";
        }
        else if (!string.IsNullOrWhiteSpace(_lyrics.TrackTitle))
        {
            GlanceHeadlineText.Text = _lyrics.TrackTitle;
            GlanceSubtextText.Text = _lyrics.IsLoading ? "Fetching LRCLIB lyrics..." : "Tap Live Lyrics to view";
        }
        else
        {
            GlanceHeadlineText.Text = DateTime.Now.ToString("dddd, MMM d");
            GlanceSubtextText.Text = "Chrome · Edge · Opera ready";
        }
    }

    private void RefreshTimelineOnly()
    {
        if (_music is null || _music.CurrentSession is null) return;
        _updatingUi = true;
        try
        {
            SeekSlider.Maximum = Math.Max(1, _music.CurrentSession.DurationSeconds);
            SeekSlider.Value = Math.Clamp(_music.LivePositionSeconds, 0, SeekSlider.Maximum);
            ElapsedTimeText.Text = _music.FormattedPosition;
            RemainingTimeText.Text = _music.FormattedDuration;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    public void Refresh()
    {
        UpdateClock();
        if (_music is null) return;
        _updatingUi = true;
        try
        {
            var session = _music.CurrentSession;
            Equalizer.IsActive = _music.IsPlaying;

            if (session is null)
            {
                if (_lastArtworkUri is not null)
                {
                    _lastArtworkUri = null;
                    AlbumArtwork.SourceUri = null;
                }
                SourceBadgeText.Text = _music.IsBrowserConnected
                    ? $"{_music.ConnectedBrowserName} · Ready"
                    : "Browser Media Disabled";
                TrackTitleText.Text = "No active browser media";
                TrackArtistText.Text = "Play in Chrome, Edge, or Opera";
                SeekSlider.Maximum = 100;
                SeekSlider.Value = 0;
                ElapsedTimeText.Text = "0:00";
                RemainingTimeText.Text = "0:00";
                PlayPauseIcon.Glyph = "\uE768";
            }
            else
            {
                if (!string.Equals(_lastArtworkUri, session.ArtworkUrl, StringComparison.Ordinal))
                {
                    _lastArtworkUri = session.ArtworkUrl;
                    AlbumArtwork.SourceUri = session.ArtworkUrl;
                }
                var host = string.IsNullOrWhiteSpace(session.UrlHost) ? session.Browser : session.UrlHost;
                SourceBadgeText.Text = $"{host} · {session.Browser}";
                TrackTitleText.Text = string.IsNullOrWhiteSpace(session.Title) ? session.TabTitle : session.Title;
                TrackArtistText.Text = string.IsNullOrWhiteSpace(session.Album)
                    ? session.Artist
                    : $"{session.Artist} · {session.Album}";

                SeekSlider.Maximum = Math.Max(1, session.DurationSeconds);
                SeekSlider.Value = Math.Clamp(_music.LivePositionSeconds, 0, SeekSlider.Maximum);
                ElapsedTimeText.Text = _music.FormattedPosition;
                RemainingTimeText.Text = _music.FormattedDuration;
                PlayPauseIcon.Glyph = _music.IsPlaying ? "\uE769" : "\uE768";

                PrevButton.IsEnabled = session.CanPrevious || session.CanSeek;
                NextButton.IsEnabled = session.CanNext;
                SeekSlider.IsEnabled = session.CanSeek;
            }

            if (!string.IsNullOrWhiteSpace(_music.LastCommandStatus))
            {
                CommandStatusText.Text = _music.LastCommandStatus;
                CommandStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                CommandStatusText.Visibility = Visibility.Collapsed;
            }

            RebuildTabsStrip();
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void RebuildTabsStrip()
    {
        if (_music is null) return;
        var tabsSnapshot = _music.BrowserTabs.ToList();
        BrowserTabsRow.Visibility = tabsSnapshot.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        var accentBrush = Application.Current.Resources.TryGetValue("NovaAccentBrush", out var res) && res is Brush b
            ? b
            : new SolidColorBrush(Colors.White);

        var sameOrder = _tabChips.Count == tabsSnapshot.Count &&
                        _tabChips.Zip(tabsSnapshot).All(p => p.First.TabId == p.Second.TabId);

        if (!sameOrder)
        {
            BrowserTabsStrip.Children.Clear();
            _tabChips.Clear();

            foreach (var tab in tabsSnapshot)
            {
                var icon = new FontIcon
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 9,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var text = new TextBlock
                {
                    MaxWidth = 185,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                row.Children.Add(icon);
                row.Children.Add(text);

                var targetTabId = tab.TabId;
                var btn = new Button
                {
                    Content = row,
                    Padding = new Thickness(9, 4, 9, 4),
                    CornerRadius = new CornerRadius(7),
                    FontSize = 11,
                    BorderThickness = new Thickness(1)
                };
                btn.Click += (_, _) => _music.SelectSession(targetTabId);
                btn.DoubleTapped += async (_, e) =>
                {
                    e.Handled = true;
                    _music.SelectSession(targetTabId);
                    await _music.FocusSourceTabAsync();
                };

                _tabChips.Add(new TabChipEntry(targetTabId, btn, icon, text));
                BrowserTabsStrip.Children.Add(btn);
            }
        }

        // Update chip text, icon, and active highlight in-place so buttons are never destroyed mid-click.
        for (var i = 0; i < tabsSnapshot.Count; i++)
        {
            var tab = tabsSnapshot[i];
            var chip = _tabChips[i];
            var active = _music.CurrentSession?.TabId == tab.TabId;
            var isPlaying = tab.PlaybackState == BrowserPlaybackState.Playing;
            var rawTitle = !string.IsNullOrWhiteSpace(tab.Title) ? tab.Title : tab.TabTitle;
            var sourceLabel = !string.IsNullOrWhiteSpace(tab.Browser) ? tab.Browser : tab.UrlHost;
            var label = string.IsNullOrWhiteSpace(rawTitle) ? sourceLabel : rawTitle;
            var chipText = string.IsNullOrWhiteSpace(rawTitle)
                ? sourceLabel
                : $"{label} · {ShortSourceName(sourceLabel)}";

            chip.Icon.Glyph = isPlaying ? "\uE768" : "\uE769";
            chip.Icon.Foreground = active ? accentBrush : new SolidColorBrush(Color.FromArgb(255, 161, 161, 170));
            chip.Text.Text = chipText;
            chip.Button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            chip.Button.BorderBrush = active ? accentBrush : new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
            chip.Button.Background = new SolidColorBrush(active ? Color.FromArgb(44, 255, 255, 255) : Color.FromArgb(14, 255, 255, 255));
            chip.Button.Foreground = new SolidColorBrush(active ? Colors.White : Color.FromArgb(255, 196, 196, 206));
            ToolTipService.SetToolTip(chip.Button, $"{label} ({sourceLabel}) — Click to control · Double-click to focus");
        }
    }

    private static string ShortSourceName(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "Media";
        if (source.Contains("Chrome", StringComparison.OrdinalIgnoreCase)) return "Chrome";
        if (source.Contains("Edge", StringComparison.OrdinalIgnoreCase)) return "Edge";
        if (source.Contains("Opera GX", StringComparison.OrdinalIgnoreCase)) return "Opera GX";
        if (source.Contains("Opera", StringComparison.OrdinalIgnoreCase)) return "Opera";
        return source;
    }

    private void RefreshVolume()
    {
        if (_system is null) return;
        _updatingUi = true;
        try
        {
            VolumeSlider.Value = _system.Metrics.IsMuted ? 0 : _system.Metrics.Volume;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_music is not null) await _music.TogglePlayPauseAsync();
    }

    private async void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (_music is not null) await _music.PreviousTrackAsync();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_music is not null) await _music.NextTrackAsync();
    }

    private async void OnFocusTabClick(object sender, RoutedEventArgs e)
    {
        if (_music is not null) await _music.FocusSourceTabAsync();
    }

    private async void OnSeekCompleted(object sender, PointerRoutedEventArgs e)
    {
        if (_music is not null) await _music.SeekAsync(SeekSlider.Value);
    }

    private async void OnVolumeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingUi || _system is null) return;
        var vol = (int)Math.Round(e.NewValue);
        await _system.SetVolumeAsync(vol, vol == 0);
    }

    private async void OnToggleMuteClick(object sender, RoutedEventArgs e)
    {
        if (_system is not null) await _system.ToggleMuteAsync();
    }

    private void OnOpenLyricsClick(object sender, RoutedEventArgs e)
    {
        _island?.SetMode(IslandMode.Lyrics);
    }

    private void OnOpenFullscreenLyricsClick(object sender, RoutedEventArgs e)
    {
        if (_lyrics is not null) _lyrics.IsFullscreenOpen = true;
    }
}
