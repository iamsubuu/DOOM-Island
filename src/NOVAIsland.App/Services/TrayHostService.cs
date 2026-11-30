using System.Runtime.InteropServices;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using NOVAIsland.Core.Enums;
using NOVAIsland.Core.Interfaces;

namespace NOVAIsland.App.Services;

public sealed class TrayHostService : ITrayService, IDisposable
{
    private const int MaxInitRetryAttempts = 30;
    private TaskbarIcon? _trayIcon;
    private System.Drawing.Icon? _loadedTrayIcon;
    private IntPtr _hIcon;
    private DispatcherQueueTimer? _retryTimer;
    private int _retryAttempts;
    private string? _pendingAppName;

    public event EventHandler? OpenDashboardRequested;
    public event EventHandler? OpenSettingsRequested;
    public event EventHandler? OpenFullscreenLyricsRequested;
    public event EventHandler<IslandMode>? SwitchModeRequested;
    public event EventHandler? ToggleIslandVisibilityRequested;
    public event EventHandler? ExitRequested;

    public void Initialize(string appName)
    {
        _pendingAppName = appName;
        if (_trayIcon is not null)
        {
            UpdateTooltip(appName);
            StopRetryTimer();
            return;
        }

        if (TryInitializeCore(appName))
        {
            StopRetryTimer();
            return;
        }

        // At Windows logon (especially MSIX StartupTask), Explorer's Shell_TrayWnd may not be ready yet.
        StartRetryTimer();
    }

    public void EnsureInitialized()
    {
        if (string.IsNullOrWhiteSpace(_pendingAppName))
        {
            return;
        }

        if (_trayIcon is not null)
        {
            // Explorer restarted (TaskbarCreated): recreate the tray icon cleanly so it stays visible.
            DisposeTray();
        }

        Initialize(_pendingAppName);
    }

    private bool TryInitializeCore(string appName)
    {
        if (FindWindowW("Shell_TrayWnd", null) == IntPtr.Zero)
        {
            return false;
        }

        var trayIcon = LoadTrayIcon();
        if (trayIcon is null)
        {
            _hIcon = CreateGeneratedTrayIcon();
            trayIcon = _hIcon != IntPtr.Zero ? System.Drawing.Icon.FromHandle(_hIcon) : null;
        }
        else
        {
            _loadedTrayIcon = trayIcon;
        }

        var flyout = new MenuFlyout();

        AddItem(flyout, "Open Dashboard", () => OpenDashboardRequested?.Invoke(this, EventArgs.Empty));
        AddItem(flyout, "Settings", () => OpenSettingsRequested?.Invoke(this, EventArgs.Empty));
        AddItem(flyout, "Fullscreen Lyrics", () => OpenFullscreenLyricsRequested?.Invoke(this, EventArgs.Empty));
        flyout.Items.Add(new MenuFlyoutSeparator());
        AddItem(flyout, "Show / Hide Island", () => ToggleIslandVisibilityRequested?.Invoke(this, EventArgs.Empty));
        AddItem(flyout, "Compact Mode", () => SwitchModeRequested?.Invoke(this, IslandMode.Compact));
        AddItem(flyout, "Clipboard History", () => SwitchModeRequested?.Invoke(this, IslandMode.Clipboard));
        AddItem(flyout, "Timer & Pomodoro", () => SwitchModeRequested?.Invoke(this, IslandMode.Timer));
        flyout.Items.Add(new MenuFlyoutSeparator());
        AddItem(flyout, "Exit", () => ExitRequested?.Invoke(this, EventArgs.Empty));

        var deterministicId = H.NotifyIcon.Core.TrayIcon.CreateUniqueGuidFromString(
            $"DOOMIsland::{Environment.ProcessPath ?? appName}");

        if (!TryCreateTrayIcon(deterministicId, appName, flyout, trayIcon) &&
            !TryCreateTrayIcon(Guid.NewGuid(), appName, flyout, trayIcon))
        {
            DisposeTrayResourcesOnly();
            return false;
        }

        return true;
    }

    private void StartRetryTimer()
    {
        if (_retryTimer is not null)
        {
            return;
        }

        var dq = DispatcherQueue.GetForCurrentThread();
        if (dq is null)
        {
            return;
        }

        _retryAttempts = 0;
        _retryTimer = dq.CreateTimer();
        _retryTimer.Interval = TimeSpan.FromSeconds(2);
        _retryTimer.Tick += (_, _) =>
        {
            if (_trayIcon is not null || string.IsNullOrWhiteSpace(_pendingAppName) || ++_retryAttempts > MaxInitRetryAttempts)
            {
                StopRetryTimer();
                return;
            }

            if (TryInitializeCore(_pendingAppName))
            {
                StopRetryTimer();
            }
        };
        _retryTimer.Start();
    }

    private void StopRetryTimer()
    {
        if (_retryTimer is not null)
        {
            _retryTimer.Stop();
            _retryTimer = null;
        }
    }

    private bool TryCreateTrayIcon(Guid id, string appName, MenuFlyout flyout, System.Drawing.Icon? trayIcon)
    {
        var candidate = new TaskbarIcon
        {
            Id = id,
            ToolTipText = appName,
            ContextFlyout = flyout,
            ContextMenuMode = ContextMenuMode.PopupMenu,
            Icon = trayIcon
        };

        try
        {
            candidate.ForceCreate(enablesEfficiencyMode: false);
            _trayIcon = candidate;
            return true;
        }
        catch (InvalidOperationException)
        {
            candidate.Dispose();
            return false;
        }
    }

    public void UpdateTooltip(string text)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.ToolTipText = text;
        }
    }

    public void DisposeTray()
    {
        StopRetryTimer();
        DisposeTrayResourcesOnly();
    }

    private void DisposeTrayResourcesOnly()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        _loadedTrayIcon?.Dispose();
        _loadedTrayIcon = null;
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }

    private static System.Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "DOOMIsland.ico");
            if (File.Exists(iconPath))
            {
                return new System.Drawing.Icon(iconPath, new System.Drawing.Size(32, 32));
            }
        }
        catch { }

        return null;
    }

    public void Dispose() => DisposeTray();

    private static void AddItem(MenuFlyout flyout, string text, Action onClick)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => onClick();
        flyout.Items.Add(item);
    }

    private static IntPtr CreateGeneratedTrayIcon()
    {
        // 16x16 ARGB Dynamic Island pill icon via pure Win32 CreateIconIndirect
        const int size = 16;
        var pixels = new int[size * size];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var inBg = (x - 7.5) * (x - 7.5) + (y - 7.5) * (y - 7.5) <= 56;
                var inPill = x >= 4 && x <= 11 && y >= 6 && y <= 9;
                pixels[y * size + x] = inPill
                    ? unchecked((int)0xFF2EE58B)
                    : inBg
                        ? unchecked((int)0xFF06110B)
                        : 0x00000000;
            }
        }

        var hBitmap = CreateBitmap(size, size, 1, 32, pixels);
        var hMask = CreateBitmap(size, size, 1, 1, new byte[size * 4]);
        try
        {
            var info = new ICONINFO { fIcon = true, hbmColor = hBitmap, hbmMask = hMask };
            return CreateIconIndirect(ref info);
        }
        finally
        {
            DeleteObject(hBitmap);
            DeleteObject(hMask);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, int[] lpBits);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);
}
