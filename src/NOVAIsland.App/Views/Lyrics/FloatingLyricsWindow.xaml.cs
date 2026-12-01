using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NOVAIsland.Core.Services;
using NOVAIsland.Core.ViewModels;
using NativeWin32 = NOVAIsland.Infrastructure.Platform.Win32Interop;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;
using WinUIEx;

namespace NOVAIsland.App.Views.Lyrics;

public sealed partial class ResizeRegion : Grid
{
    public int HitTestCode { get; set; }

    public InputSystemCursorShape CursorShape
    {
        get => _cursorShape;
        set
        {
            _cursorShape = value;
            ProtectedCursor = InputSystemCursor.Create(value);
        }
    }

    private InputSystemCursorShape _cursorShape = InputSystemCursorShape.Arrow;

    public event EventHandler<PointerRoutedEventArgs>? ResizeStarted;
    public event EventHandler<PointerRoutedEventArgs>? ResizeMoved;
    public event EventHandler<PointerRoutedEventArgs>? ResizeEnded;

    public ResizeRegion()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        PointerPressed += (_, e) => ResizeStarted?.Invoke(this, e);
        PointerMoved += (_, e) => ResizeMoved?.Invoke(this, e);
        PointerReleased += (_, e) => ResizeEnded?.Invoke(this, e);
        PointerCaptureLost += (_, e) => ResizeEnded?.Invoke(this, e);
        PointerCanceled += (_, e) => ResizeEnded?.Invoke(this, e);
    }
}

public sealed partial class FloatingLyricsWindow : Window
{
    private const int DefaultSquareDip = 360;
    private const int MinSquareDip = 240;

    private readonly LyricsViewModel _lyrics;
    private readonly MusicViewModel _music;
    private readonly SettingsViewModel _settings;
    private readonly Services.ThemeManager _themeManager;
    private readonly List<TextBlock> _lineTextBlocks = [];
    private IntPtr _hwnd;
    private AppWindow? _appWindow;
    private NativeWin32.WndProcDelegate? _subProc;
    private IntPtr _prevWndProc;
    private string? _lastArtworkUri;
    private string _renderedLinesSignature = string.Empty;
    private bool _isClosed;
    private UIElement? _activeInteractionElement;
    private uint? _activePointerId;
    private int _activeHitTestCode;
    private NativeWin32.POINT _interactionStartCursor;
    private PixelRect _interactionStartRect;

    public FloatingLyricsWindow(
        LyricsViewModel lyrics,
        MusicViewModel music,
        SettingsViewModel settings,
        Services.ThemeManager themeManager)
    {
        InitializeComponent();
        _lyrics = lyrics;
        _music = music;
        _settings = settings;
        _themeManager = themeManager;

        SystemBackdrop = new TransparentTintBackdrop(Color.FromArgb(0, 0, 0, 0));
        Title = $"{_settings.ResolvedAppName} · Floating Lyrics";

        ConfigureWindowChrome();

        _lyrics.PropertyChanged += OnLyricsPropertyChanged;
        _music.PropertyChanged += OnMusicPropertyChanged;
        _settings.SettingsChanged += OnThemeOrSettingsChanged;
        _themeManager.ArtworkPaletteUpdated += OnThemeOrSettingsChanged;
        Closed += (_, _) =>
        {
            _isClosed = true;
            _lyrics.PropertyChanged -= OnLyricsPropertyChanged;
            _music.PropertyChanged -= OnMusicPropertyChanged;
            _settings.SettingsChanged -= OnThemeOrSettingsChanged;
            _themeManager.ArtworkPaletteUpdated -= OnThemeOrSettingsChanged;
        };

        ApplyThemeAndAppearance();
        RefreshHeaderAndTime();
        RefreshLyrics();
    }

    private void ConfigureWindowChrome()
    {
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        Services.WindowIconHelper.TryApply(_hwnd, _appWindow);

        try
        {
            _appWindow.IsShownInSwitchers = false;
        }
        catch { }

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
            presenter.IsAlwaysOnTop = _settings.Settings.General.AlwaysOnTop;
        }

        var style = NativeWin32.GetWindowLongPtr(_hwnd, NativeWin32.GWL_STYLE).ToInt64();
        style &= ~(NativeWin32.WS_CAPTION | NativeWin32.WS_THICKFRAME | NativeWin32.WS_MINIMIZEBOX | NativeWin32.WS_MAXIMIZEBOX | NativeWin32.WS_SYSMENU);
        style |= NativeWin32.WS_POPUP;
        NativeWin32.SetWindowLongPtr(_hwnd, NativeWin32.GWL_STYLE, new IntPtr(style));

        var exStyle = NativeWin32.GetWindowLongPtr(_hwnd, NativeWin32.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeWin32.WS_EX_LAYERED | NativeWin32.WS_EX_TOOLWINDOW;
        NativeWin32.SetWindowLongPtr(_hwnd, NativeWin32.GWL_EXSTYLE, new IntPtr(exStyle));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            var pref = NativeWin32.DWMWCP_DONOTROUND;
            NativeWin32.DwmSetWindowAttribute(_hwnd, NativeWin32.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(uint));
        }

        _subProc = CustomWndProc;
        _prevWndProc = NativeWin32.SetWindowLongPtr(_hwnd, -4, Marshal.GetFunctionPointerForDelegate(_subProc));

        var scale = Math.Max(96u, NativeWin32.GetDpiForWindow(_hwnd)) / 96.0;
        var initialPx = (int)Math.Round(DefaultSquareDip * scale);
        var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        var work = displayArea.WorkArea;
        var margin = (int)Math.Round(24 * scale);
        var x = work.X + Math.Max(0, work.Width - initialPx - margin);
        var y = work.Y + Math.Max(0, work.Height - initialPx - margin);
        _appWindow.MoveAndResize(new RectInt32(x, y, initialPx, initialPx));
    }

    private IntPtr CustomWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == NativeWin32.WM_NCCALCSIZE && wParam != IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            if (msg == NativeWin32.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
            {
                var scale = Math.Max(96u, NativeWin32.GetDpiForWindow(hWnd)) / 96.0;
                var minPx = (int)Math.Round(MinSquareDip * scale);
                var mmi = Marshal.PtrToStructure<NativeWin32.MINMAXINFO>(lParam);
                mmi.ptMinTrackSize = new NativeWin32.POINT { X = minPx, Y = minPx };
                Marshal.StructureToPtr(mmi, lParam, false);
                return IntPtr.Zero;
            }
        }
        catch { }

        return NativeWin32.CallWindowProc(_prevWndProc, hWnd, msg, wParam, lParam);
    }

    private void OnLyricsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            if (e.PropertyName == nameof(LyricsViewModel.ActiveLineIndex))
            {
                UpdateLineHighlightsInPlace();
                ScrollActiveLineIntoCenter();
            }
            else
            {
                RefreshLyrics();
            }
        });
    }

    private void OnMusicPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            if (e.PropertyName == nameof(MusicViewModel.LivePositionSeconds))
            {
                ProgressText.Text = $"{_music.FormattedPosition} / {_music.FormattedDuration}";
            }
            else
            {
                RefreshHeaderAndTime();
            }
        });
    }

    private void OnThemeOrSettingsChanged(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed) return;
            ApplyThemeAndAppearance();
            UpdateLineHighlightsInPlace();
        });
    }

    public void ApplyThemeAndAppearance()
    {
        var s = _settings.Settings;
        var palette = _themeManager.ResolveIslandPalette(s.Appearance);
        RootGrid.RequestedTheme = _themeManager.ResolveElementTheme(s.Appearance.ColorMode);

        var radius = Math.Max(18, s.Appearance.CornerRadius);
        FloatingShell.CornerRadius = new CornerRadius(radius);

        AmbientStop0.Color = Color.FromArgb(palette.AmbientTopAlpha, palette.PrimaryAccent.R, palette.PrimaryAccent.G, palette.PrimaryAccent.B);
        AmbientStop1.Color = Color.FromArgb(palette.AmbientMidAlpha, palette.SecondaryAccent.R, palette.SecondaryAccent.G, palette.SecondaryAccent.B);
        GlassSheenTopStop.Color = Color.FromArgb(palette.GlossySheenAlpha, 255, 255, 255);
        GlassSheenMidStop.Color = Color.FromArgb((byte)(palette.GlossySheenAlpha / 4), 255, 255, 255);
        EnergySweepStartStop.Color = Color.FromArgb(0, palette.PrimaryAccent.R, palette.PrimaryAccent.G, palette.PrimaryAccent.B);
        EnergySweepMidStop.Color = Color.FromArgb(200, palette.PrimaryAccent.R, palette.PrimaryAccent.G, palette.PrimaryAccent.B);
        EnergySweepMid2Stop.Color = Color.FromArgb(200, palette.SecondaryAccent.R, palette.SecondaryAccent.G, palette.SecondaryAccent.B);
        EnergySweepEndStop.Color = Color.FromArgb(0, palette.SecondaryAccent.R, palette.SecondaryAccent.G, palette.SecondaryAccent.B);

        if (_appWindow?.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = s.General.AlwaysOnTop;
        }
    }

    private void RefreshHeaderAndTime()
    {
        var session = _music.CurrentSession;
        var nextArt = session?.ArtworkUrl;
        if (!string.Equals(_lastArtworkUri, nextArt, StringComparison.Ordinal))
        {
            _lastArtworkUri = nextArt;
            MiniArt.SourceUri = nextArt;
        }

        TitleText.Text = string.IsNullOrWhiteSpace(_lyrics.TrackTitle)
            ? (session is null ? "No Active Track" : (string.IsNullOrWhiteSpace(session.Title) ? session.TabTitle : session.Title))
            : _lyrics.TrackTitle;
        var artist = string.IsNullOrWhiteSpace(_lyrics.ArtistName) ? session?.Artist : _lyrics.ArtistName;
        var syncState = _lyrics.IsInstrumental ? "Instrumental" : _lyrics.IsSynced ? "Synced LRC" : "Plain Text";
        ArtistText.Text = string.IsNullOrWhiteSpace(artist) ? "Play browser media" : $"{artist} · {syncState}";

        ProgressText.Text = $"{_music.FormattedPosition} / {_music.FormattedDuration}";
        PlayIcon.Glyph = _music.IsPlaying ? "\uE769" : "\uE768";
    }

    private void RefreshLyrics()
    {
        RefreshHeaderAndTime();
        RebuildLinesIfChanged();
        UpdateLineHighlightsInPlace();
        ScrollActiveLineIntoCenter();
    }

    private void RebuildLinesIfChanged()
    {
        var sig = _lyrics.IsLoading
            ? "__loading__"
            : _lyrics.Lines.Count == 0
                ? $"__empty_{_lyrics.IsInstrumental}__"
                : $"{_lyrics.TrackTitle}|{_lyrics.Source}|{_lyrics.Lines.Count}|{_lyrics.Lines[0].Text}";

        if (string.Equals(_renderedLinesSignature, sig, StringComparison.Ordinal))
        {
            return;
        }

        _renderedLinesSignature = sig;
        LyricsLinesPanel.Children.Clear();
        _lineTextBlocks.Clear();

        if (_lyrics.IsLoading)
        {
            LyricsLinesPanel.Children.Add(new TextBlock
            {
                Text = "Fetching lyrics from LRCLIB...",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 161, 161, 170)),
                FontSize = 13,
                TextAlignment = TextAlignment.Center
            });
            return;
        }

        if (_lyrics.Lines.Count == 0)
        {
            LyricsLinesPanel.Children.Add(new TextBlock
            {
                Text = _lyrics.IsInstrumental ? "Instrumental track." : "No lyrics available for this track.",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 152, 166)),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            });
            return;
        }

        for (var i = 0; i < _lyrics.Lines.Count; i++)
        {
            var line = _lyrics.Lines[i];
            var tb = new TextBlock
            {
                Text = line.Text,
                TextWrapping = TextWrapping.Wrap
            };
            _lineTextBlocks.Add(tb);

            var btn = new Button
            {
                Content = tb,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 5, 8, 5)
            };

            var capturedTime = line.TimeSeconds;
            btn.Click += async (_, _) =>
            {
                if (_lyrics.IsSynced)
                {
                    await _music.SeekAsync(capturedTime);
                }
            };

            LyricsLinesPanel.Children.Add(btn);
        }
    }

    private void UpdateLineHighlightsInPlace()
    {
        if (_lineTextBlocks.Count == 0) return;

        var baseFontSize = _settings.Settings.Lyrics.FontSize;
        var activeFont = Application.Current.Resources.TryGetValue("NovaActiveFont", out var fontObj) && fontObj is FontFamily ff
            ? ff
            : null;
        var accent = (Brush)Application.Current.Resources["NovaAccentBrush"];
        var nearBrush = new SolidColorBrush(Color.FromArgb(255, 212, 216, 222));
        var farBrush = new SolidColorBrush(Color.FromArgb(255, 132, 138, 148));
        var activeBrush = new SolidColorBrush(Colors.White);

        for (var i = 0; i < _lineTextBlocks.Count; i++)
        {
            var tb = _lineTextBlocks[i];
            var isActive = i == _lyrics.ActiveLineIndex;
            var dist = Math.Abs(i - _lyrics.ActiveLineIndex);

            if (activeFont is not null)
            {
                tb.FontFamily = activeFont;
            }
            tb.FontSize = isActive ? Math.Max(14, baseFontSize + 1) : Math.Max(12, baseFontSize - 2);
            tb.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
            tb.Foreground = isActive ? activeBrush : dist == 1 ? nearBrush : farBrush;

            if (LyricsLinesPanel.Children[i] is Button btn)
            {
                btn.BorderThickness = isActive ? new Thickness(2.5, 0, 0, 0) : new Thickness(0);
                btn.BorderBrush = isActive ? accent : null;
            }
        }
    }

    private void ScrollActiveLineIntoCenter()
    {
        if (_lyrics.ActiveLineIndex < 0 || _lyrics.ActiveLineIndex >= LyricsLinesPanel.Children.Count)
        {
            return;
        }

        if (LyricsScrollViewer.ViewportHeight <= 0)
        {
            return;
        }

        if (LyricsLinesPanel.Children[_lyrics.ActiveLineIndex] is FrameworkElement fe)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed) return;
                try
                {
                    var pt = fe.TransformToVisual(LyricsLinesPanel).TransformPoint(new Point(0, 0));
                    var targetY = Math.Max(0, pt.Y - (LyricsScrollViewer.ViewportHeight / 2.0) + (fe.ActualHeight / 2.0));
                    LyricsScrollViewer.ChangeView(null, targetY, null, disableAnimation: !_settings.Settings.Lyrics.SmoothScroll);
                }
                catch { }
            });
        }
    }

    private void OnDragHeaderPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (FindAncestorButton(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        BeginPointerInteraction(DragHeader, e, FloatingWindowBoundsHelper.HitCaption);
    }

    private void OnDragHeaderPointerMoved(object sender, PointerRoutedEventArgs e) =>
        UpdatePointerInteraction(e);

    private void OnDragHeaderPointerReleased(object sender, PointerRoutedEventArgs e) =>
        EndPointerInteraction(e);

    private void OnResizeHandleStarted(object? sender, PointerRoutedEventArgs e)
    {
        if (sender is ResizeRegion region)
        {
            BeginPointerInteraction(region, e, region.HitTestCode);
        }
    }

    private void OnResizeHandleMoved(object? sender, PointerRoutedEventArgs e) =>
        UpdatePointerInteraction(e);

    private void OnResizeHandleEnded(object? sender, PointerRoutedEventArgs e) =>
        EndPointerInteraction(e);

    private void BeginPointerInteraction(UIElement target, PointerRoutedEventArgs e, int hitTestCode)
    {
        if (_hwnd == IntPtr.Zero || !e.GetCurrentPoint(target).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (!NativeWin32.GetCursorPos(out var cursor) || !NativeWin32.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        if (target.CapturePointer(e.Pointer))
        {
            _activeInteractionElement = target;
            _activePointerId = e.Pointer.PointerId;
            _activeHitTestCode = hitTestCode;
            _interactionStartCursor = cursor;
            _interactionStartRect = new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
            e.Handled = true;
        }
    }

    private void UpdatePointerInteraction(PointerRoutedEventArgs e)
    {
        if (_hwnd == IntPtr.Zero || _activePointerId != e.Pointer.PointerId)
        {
            return;
        }

        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            EndPointerInteraction(e);
            return;
        }

        if (!NativeWin32.GetCursorPos(out var cursor))
        {
            return;
        }

        var dx = cursor.X - _interactionStartCursor.X;
        var dy = cursor.Y - _interactionStartCursor.Y;

        if (_activeHitTestCode == FloatingWindowBoundsHelper.HitCaption)
        {
            NativeWin32.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                _interactionStartRect.Left + dx,
                _interactionStartRect.Top + dy,
                0,
                0,
                NativeWin32.SWP_NOSIZE | NativeWin32.SWP_NOZORDER | NativeWin32.SWP_NOACTIVATE);
        }
        else
        {
            var scale = Math.Max(96u, NativeWin32.GetDpiForWindow(_hwnd)) / 96.0;
            var minPx = (int)Math.Round(MinSquareDip * scale);
            var next = FloatingWindowBoundsHelper.ComputeResizedBounds(
                _interactionStartRect,
                _activeHitTestCode,
                dx,
                dy,
                minPx,
                minPx);
            NativeWin32.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                next.Left,
                next.Top,
                next.Width,
                next.Height,
                NativeWin32.SWP_NOZORDER | NativeWin32.SWP_NOACTIVATE);
        }

        e.Handled = true;
    }

    private void EndPointerInteraction(PointerRoutedEventArgs e)
    {
        if (_activePointerId != e.Pointer.PointerId)
        {
            return;
        }

        try
        {
            _activeInteractionElement?.ReleasePointerCapture(e.Pointer);
        }
        catch { }

        _activeInteractionElement = null;
        _activePointerId = null;
        _activeHitTestCode = 0;
        e.Handled = true;
    }

    private static Button? FindAncestorButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button btn) return btn;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private async void OnPrevClick(object sender, RoutedEventArgs e) => await _music.PreviousTrackAsync();

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e) => await _music.TogglePlayPauseAsync();

    private async void OnNextClick(object sender, RoutedEventArgs e) => await _music.NextTrackAsync();
}
