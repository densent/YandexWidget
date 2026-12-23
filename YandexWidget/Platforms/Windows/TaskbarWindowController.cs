using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using YandexWidget.Services;
using YandexWidget.ViewModels;
using WinRT.Interop;

namespace YandexWidget.Platforms.Windows;

/// <summary>
/// Turns the MAUI window into a borderless, non-activating, tool-window overlay
/// and parks it in the free stretch of the Windows 11 taskbar between the last
/// application button and the notification area. The taskbar itself has no
/// public extension point, so the widget is drawn as a topmost overlay whose
/// background and top edge are sampled from the real taskbar pixels.
/// </summary>
internal static class TaskbarWindowController
{
    private const int ExpandedWidthDip = 496;
    private const int CompactWidthDip = 326;
    private const int MiniWidthDip = 96;
    private const int EdgeMarginDip = 8;

    private const uint AbsAutoHide = 0x00000001;
    private const uint AbmGetState = 0x00000004;

    private const int QunsBusy = 2;
    private const int QunsRunningD3dFullScreen = 3;
    private const int QunsPresentationMode = 4;

    private const int HoverDelayMs = 550;
    private const int HoverMoveTolerancePx = 5;
    private const int VkLButton = 0x01;

    private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan HoverTimerInterval = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan ZOrderGuardInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ZOrderBurstInterval = TimeSpan.FromMilliseconds(5);
    private const int ZOrderBurstTicks = 30;
    private static readonly TimeSpan OccupancyRefreshInterval = TimeSpan.FromMilliseconds(2500);

    private static IntPtr _hwnd;
    private static IntPtr _shellHwnd;
    private static DispatcherQueue? _dispatcher;
    private static DispatcherQueueTimer? _timer;
    private static DispatcherQueueTimer? _hoverTimer;
    private static DispatcherQueueTimer? _zOrderTimer;
    private static DispatcherQueueTimer? _zOrderBurstTimer;
    private static int _zOrderBurstTicks;
    private static TrayIcon? _trayIcon;
    private static IntPtr _foregroundHook;
    private static NativeMethods.WinEventProc? _foregroundHookProc;
    private static int _ensureAboveQueued;
    private static HoverTooltipWindow? _tooltipWindow;
    private static WidgetViewModel? _viewModel;

    private static bool _initialized;
    private static bool _cleanedUp;

    // User layout preference: false = wants the full widget, true = collapsed.
    private static bool _userCollapsed;
    private static bool _expandedFits;
    private static WidgetLayoutMode _currentMode = WidgetLayoutMode.Expanded;

    // Cached taskbar occupancy (in physical pixels).
    private static bool _hasOccupancy;
    private static int _lastAppRight;
    private static int _trayLeft;
    private static NativeMethods.RECT _occupancyTaskbar;
    private static long _lastOccupancyQuery;

    // Cached sampled colours.
    private static bool _hasTheme;
    private static bool _isLightTheme;
    private static Color _surfaceColor = Color.FromArgb("#1C1C1C");
    private static Color _borderColor = Color.FromArgb("#404040");

    // Placement state.
    private static bool _hasPlacement;
    private static NativeMethods.RECT _placement;
    private static NativeMethods.RECT _placementTaskbar;
    private static int _placementDpi = 96;
    private static bool _visible;
    private static bool _desiredVisible;
    private static bool _initialShowDone;

    // Hover tooltip state.
    private static long _hoverStart;
    private static string? _hoverKey;
    private static NativeMethods.POINT _hoverLast;

    public static void Initialize(Microsoft.UI.Xaml.Window window)
    {
        if (_initialized)
            return;

        _initialized = true;
        WidgetLog.Write("Initialize start");

        try
        {
            _hwnd = WindowNative.GetWindowHandle(window);
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("WinUI window has no HWND yet.");

            WidgetLog.Write($"HWND=0x{_hwnd.ToInt64():X}");

            _dispatcher = window.DispatcherQueue;
            _viewModel = MauiProgram.Services?.GetService<WidgetViewModel>();
            if (_viewModel is null)
                throw new InvalidOperationException("WidgetViewModel is not registered.");

            _viewModel.LayoutToggleRequested += OnLayoutToggleRequested;
            window.Closed += OnWindowClosed;
            window.Activated += OnWindowActivated;

            ConfigureNativeWindow(_hwnd);

            // Do the first placement/theme pass immediately, before WinUI's
            // activation finishes, so the widget does not flash at a default
            // position or with the wrong background.
            Refresh();

            _timer = window.DispatcherQueue.CreateTimer();
            _timer.Interval = TimerInterval;
            _timer.IsRepeating = true;
            _timer.Tick += OnTimerTick;
            _timer.Start();

            InstallForegroundHook();
            StartZOrderGuard(window.DispatcherQueue);

            TryCreateTrayIcon();
            TryCreateTooltip(window.DispatcherQueue);
            WidgetLog.Write("Initialize done");
        }
        catch (Exception ex)
        {
            WidgetLog.Error("TaskbarWindowController.Initialize failed", ex);
        }
    }

    private static void InstallForegroundHook()
    {
        try
        {
            _foregroundHookProc = OnForegroundChanged;
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EventSystemForeground,
                NativeMethods.EventSystemForeground,
                IntPtr.Zero,
                _foregroundHookProc,
                0,
                0,
                NativeMethods.WineventOutofcontext | NativeMethods.WineventSkipownprocess);

            if (_foregroundHook == IntPtr.Zero)
                WidgetLog.Write("Foreground WinEvent hook unavailable; z-order guard timer will cover it");
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Foreground WinEvent hook failed", ex);
        }
    }

    private static void StartZOrderGuard(DispatcherQueue dispatcher)
    {
        // Clicking a taskbar button activates the taskbar, which is topmost as
        // well and briefly rises above the overlay. The WinEvent hook above
        // restores z-order at once; this cheap hit-test fallback catches any
        // z-order change that does not come with a foreground transition.
        _zOrderTimer = dispatcher.CreateTimer();
        _zOrderTimer.Interval = ZOrderGuardInterval;
        _zOrderTimer.IsRepeating = true;
        _zOrderTimer.Tick += OnZOrderGuardTick;
        _zOrderTimer.Start();

        // Short burst started by a foreground change. The taskbar often raises
        // itself several milliseconds after it becomes foreground, so a single
        // re-raise inside the WinEvent callback can be too early.
        _zOrderBurstTimer = dispatcher.CreateTimer();
        _zOrderBurstTimer.Interval = ZOrderBurstInterval;
        _zOrderBurstTimer.IsRepeating = true;
        _zOrderBurstTimer.Tick += OnZOrderBurstTick;
    }

    private static void OnForegroundChanged(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hWnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_cleanedUp || _dispatcher is null)
            return;

        // Clicking a taskbar button first activates Shell_TrayWnd and then the
        // target app (about 40 ms later). Both passes of this hook, plus the
        // short burst below, cover that window instead of waiting up to 800 ms
        // for the full layout timer and flashing the taskbar over the widget.
        try
        {
            EnsureAboveTaskbar();
        }
        catch
        {
            // ignored: the queued pass and burst retry
        }

        QueueEnsureAboveTaskbar();
        StartZOrderBurst();
    }

    private static void StartZOrderBurst()
    {
        if (_zOrderBurstTimer is null)
            return;

        _zOrderBurstTicks = ZOrderBurstTicks;
        _zOrderBurstTimer.Stop();
        _zOrderBurstTimer.Start();
    }

    private static void OnZOrderBurstTick(DispatcherQueueTimer sender, object args)
    {
        if (_cleanedUp || !_desiredVisible || !_visible || --_zOrderBurstTicks <= 0)
        {
            sender.Stop();
            return;
        }

        try
        {
            EnsureAboveTaskbar();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Z-order burst failed", ex);
            sender.Stop();
        }
    }

    private static void QueueEnsureAboveTaskbar()
    {
        if (_cleanedUp || _dispatcher is null)
            return;

        // A burst of foreground events can arrive in quick succession; one
        // pending pass is enough because it checks the current z-order from
        // scratch.
        if (Interlocked.Exchange(ref _ensureAboveQueued, 1) != 0)
            return;

        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.High, () =>
            {
                Interlocked.Exchange(ref _ensureAboveQueued, 0);
                if (!_cleanedUp)
                    EnsureAboveTaskbar();
            }))
        {
            Interlocked.Exchange(ref _ensureAboveQueued, 0);
        }
    }

    private static void OnZOrderGuardTick(DispatcherQueueTimer sender, object args)
    {
        if (_cleanedUp || !_desiredVisible || !_visible)
            return;

        try
        {
            EnsureAboveTaskbar();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Z-order guard failed", ex);
        }
    }

    private static void TryCreateTrayIcon()
    {
        try
        {
            _trayIcon = new TrayIcon(
                () => YandexMusicLauncher.OpenOrActivate(),
                ToggleLayout,
                () => _currentMode == WidgetLayoutMode.Expanded,
                () => _currentMode == WidgetLayoutMode.Expanded || _expandedFits,
                AutoStartManager.IsEnabled,
                ToggleAutoStart,
                ExitApplication,
                () => !_isLightTheme);
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Tray icon creation failed", ex);
        }
    }

    private static void TryCreateTooltip(DispatcherQueue dispatcher)
    {
        try
        {
            _tooltipWindow = new HoverTooltipWindow();

            _hoverTimer = dispatcher.CreateTimer();
            _hoverTimer.Interval = HoverTimerInterval;
            _hoverTimer.IsRepeating = true;
            _hoverTimer.Tick += OnHoverTick;
            _hoverTimer.Start();
        }
        catch (Exception ex)
        {
            _tooltipWindow?.Dispose();
            _tooltipWindow = null;
            WidgetLog.Error("Hover tooltip creation failed", ex);
        }
    }

    private static void ConfigureNativeWindow(IntPtr hwnd)
    {
        // WS_POPUP without caption/thick frame/menu: a bare client area.
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlStyle).ToInt64();
        style &= ~(NativeMethods.WsCaption
            | NativeMethods.WsThickframe
            | NativeMethods.WsMinimizebox
            | NativeMethods.WsMaximizebox
            | NativeMethods.WsSysmenu);
        style |= NativeMethods.WsPopup;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlStyle, new IntPtr(style));

        // Tool window (not in Alt+Tab or the taskbar), non-activating, topmost.
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        exStyle &= ~(NativeMethods.WsExAppwindow
            | NativeMethods.WsExWindowedge
            | NativeMethods.WsExClientedge
            | NativeMethods.WsExDlgmodalframe);
        exStyle |= NativeMethods.WsExToolwindow
            | NativeMethods.WsExTopmost
            | NativeMethods.WsExNoactivate;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GwlExStyle, new IntPtr(exStyle));

        // No rounded corners, no shadow/border accents from DWM.
        var corner = NativeMethods.DwmwcpDoNotRound;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaWindowCornerPreference, ref corner, sizeof(int));
        var noBorder = NativeMethods.DwmwaColorNone;
        NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DwmwaBorderColor, ref noBorder, sizeof(int));
        var transitions = 1;
        NativeMethods.DwmSetWindowAttribute(hwnd, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref transitions, sizeof(int));

        NativeMethods.SetWindowPos(
            hwnd,
            NativeMethods.HwndTopmost,
            0, 0, 0, 0,
            NativeMethods.SwpNomove | NativeMethods.SwpNosize | NativeMethods.SwpNoactivate | NativeMethods.SwpFramechanged);
    }

    private static void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        // MAUI calls Window.Activate() after OnWindowCreated; if our computed
        // state is hidden (auto-hide taskbar, fullscreen app, no room), undo
        // that activation immediately.
        if (!_desiredVisible)
        {
            if (_hwnd != IntPtr.Zero)
                NativeMethods.ShowWindow(_hwnd, NativeMethods.SwHide);
            _visible = false;
            return;
        }

        // MAUI finishes configuring the WinUI window after OnWindowCreated,
        // which re-adds frame styles and clears topmost. Restore our overlay
        // chrome and z-order once activation has settled.
        ConfigureNativeWindow(_hwnd);

        // Reassert placement when we are re-shown/activated (e.g. after an
        // auto-hide taskbar returns or explorer restarts).
        if (_hasPlacement && _hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HwndTopmost,
                _placement.Left, _placement.Top, _placement.Width, _placement.Height,
                NativeMethods.SwpNoactivate);
            EnsureAboveTaskbar();
        }
    }

    private static void OnTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (!_cleanedUp && _hwnd != IntPtr.Zero)
        {
            try
            {
                Refresh();
            }
            catch (Exception ex)
            {
                WidgetLog.Error("Timer refresh failed", ex);
            }
        }
    }

    private static void Refresh()
    {
        if (_hwnd == IntPtr.Zero || _viewModel is null)
            return;

        if (!NativeMethods.IsWindow(_hwnd) || _cleanedUp)
            return;

        // Explorer restarts recreate Shell_TrayWnd, so resolve it every tick.
        _shellHwnd = NativeMethods.FindWindowW("Shell_TrayWnd", null);
        if (_shellHwnd == IntPtr.Zero
            || !NativeMethods.IsWindowVisible(_shellHwnd)
            || !NativeMethods.GetWindowRect(_shellHwnd, out var taskbar)
            || taskbar.Width <= 0
            || taskbar.Height <= 0
            || taskbar.Width <= taskbar.Height) // vertical taskbar: no horizontal slot
        {
            SetHidden($"taskbar unavailable shell=0x{_shellHwnd.ToInt64():X}");
            return;
        }

        var autoHide = IsAutoHideEnabled();
        var quiet = IsFullscreenOrQuiet();
        if (autoHide || quiet)
        {
            SetHidden($"autoHideOrFullscreen autoHide={autoHide} quiet={quiet}");
            return;
        }

        var dpi = NativeMethods.GetDpiForWindow(_shellHwnd);
        if (dpi == 0)
            dpi = 96;
        dpi = Math.Clamp(dpi, 96u, 480u);
        var scale = dpi / 96.0;

        int Px(int dip) => (int)Math.Round(dip * scale);

        var now = Stopwatch.GetTimestamp();
        var taskbarChanged = !RectsEqual(taskbar, _occupancyTaskbar);
        if (!_hasOccupancy || taskbarChanged || Elapsed(now, _lastOccupancyQuery) >= OccupancyRefreshInterval)
        {
            _lastOccupancyQuery = now;

            var occupancy = TaskbarOccupancy.TryQuery(_shellHwnd, taskbar);
            if (occupancy is not null
                && occupancy.TrayLeft > occupancy.LastAppRight
                && occupancy.LastAppRight >= taskbar.Left
                && occupancy.TrayLeft <= taskbar.Right)
            {
                if (occupancy.LastAppRight != _lastAppRight || occupancy.TrayLeft != _trayLeft)
                    WidgetLog.Write($"Occupancy {_lastAppRight}..{_trayLeft} -> {occupancy.LastAppRight}..{occupancy.TrayLeft}");
                _lastAppRight = occupancy.LastAppRight;
                _trayLeft = occupancy.TrayLeft;
                _occupancyTaskbar = taskbar;
                _hasOccupancy = true;
            }
            else if (!_hasOccupancy || taskbarChanged)
            {
                // Fallback if UI Automation is unavailable: use classic tray
                // child rect for the right bound and the taskbar start for the
                // left bound. UIA will be retried on the next interval.
                if (TryFallbackOccupancy(_shellHwnd, taskbar, out var fallbackAppRight, out var fallbackTrayLeft))
                {
                    _lastAppRight = fallbackAppRight;
                    _trayLeft = fallbackTrayLeft;
                    _occupancyTaskbar = taskbar;
                    _hasOccupancy = true;
                }
                else
                {
                    _hasOccupancy = false;
                    _expandedFits = false;
                    SetHidden("no occupancy fallback");
                    return;
                }
            }
        }

        var edgeMargin = Px(EdgeMarginDip);
        var leftLimit = _lastAppRight + edgeMargin;
        var rightLimit = _trayLeft - edgeMargin;
        var freeWidth = rightLimit - leftLimit;

        var expandedWidth = Px(ExpandedWidthDip);
        var compactWidth = Px(CompactWidthDip);
        var miniWidth = Px(MiniWidthDip);

        _expandedFits = freeWidth >= expandedWidth;

        WidgetLayoutMode mode;
        int width;
        if (!_userCollapsed && _expandedFits)
        {
            mode = WidgetLayoutMode.Expanded;
            width = expandedWidth;
        }
        else if (freeWidth >= compactWidth)
        {
            mode = WidgetLayoutMode.Compact;
            width = compactWidth;
        }
        else if (freeWidth >= miniWidth)
        {
            mode = WidgetLayoutMode.Mini;
            width = miniWidth;
        }
        else
        {
            _expandedFits = false;
            SetHidden($"no room freeWidth={freeWidth} apps={_lastAppRight} tray={_trayLeft} taskbar={taskbar.Left}..{taskbar.Right}");
            return;
        }

        var left = rightLimit - width;
        var top = taskbar.Top;
        var height = taskbar.Height;

        // Sample the real taskbar surface and its top border at a point in the
        // gap that is never covered by the widget itself (we always keep at
        // least EdgeMarginDip of free space to the left of the widget).
        var sampleX = _lastAppRight + Math.Max(2, edgeMargin / 2);
        sampleX = Math.Clamp(sampleX, taskbar.Left + 1, taskbar.Right - 1);
        var sampleY = taskbar.Bottom - Math.Max(4, taskbar.Height / 8);
        if (TrySampleTaskbarColors(taskbar.Left, taskbar.Top, sampleX, sampleY, out var isLight, out var surface, out var border))
        {
            ApplyTheme(isLight, surface, border);
        }

        ApplyMode(mode);

        var placement = new NativeMethods.RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
        _placementTaskbar = taskbar;
        _placementDpi = (int)dpi;

        if (!_hasPlacement || !RectsEqual(placement, _placement))
        {
            ResetHover();
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HwndTopmost,
                placement.Left, placement.Top, placement.Width, placement.Height,
                NativeMethods.SwpNoactivate | (_hasPlacement ? 0u : NativeMethods.SwpFramechanged));
            _placement = placement;
            _hasPlacement = true;
            WidgetLog.Write($"Placement mode={mode} rect={placement.Left},{placement.Top},{placement.Width}x{placement.Height} taskbar={_lastAppRight}..{_trayLeft} dpi={dpi}");
        }

        _desiredVisible = true;
        EnsureAboveTaskbar();

        if (!_visible || !_initialShowDone || !NativeMethods.IsWindowVisible(_hwnd))
        {
            WidgetLog.Write($"Show mode={mode} rect={placement.Left},{placement.Top},{placement.Width}x{placement.Height} taskbar={_lastAppRight}..{_trayLeft} wasVisible={_visible} wasShown={_initialShowDone} nativeVisible={NativeMethods.IsWindowVisible(_hwnd)}");
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SwShowNoActivate);
            _initialShowDone = true;
            _visible = true;
        }
    }

    private static void EnsureAboveTaskbar()
    {
        if (_hwnd == IntPtr.Zero || !_hasPlacement || _placement.Width <= 0 || _placement.Height <= 0)
            return;

        // Look at what is actually on top at the centre of our slot. Only
        // raise ourselves above the taskbar; if a shell flyout (Start, quick
        // settings, notification centre, tooltip...) is above us, leave it
        // there and the widget will not paint over it. Once the flyout closes
        // the hit test lands on Shell_TrayWnd again and we raise.
        var probe = new NativeMethods.POINT
        {
            X = _placement.Left + _placement.Width / 2,
            Y = _placement.Top + _placement.Height / 2,
        };

        var hit = NativeMethods.WindowFromPoint(probe);
        if (hit == IntPtr.Zero)
            return;

        var root = NativeMethods.GetAncestor(hit, NativeMethods.GaRoot);
        if (root == _hwnd)
            return;

        if (root != _shellHwnd)
            return;

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HwndTopmost,
            0, 0, 0, 0,
            NativeMethods.SwpNomove | NativeMethods.SwpNosize | NativeMethods.SwpNoactivate);
    }

    private static void OnHoverTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            HoverTickCore();
        }
        catch (Exception ex)
        {
            WidgetLog.Error("Hover tick failed", ex);
            ResetHover();
        }
    }

    private static void HoverTickCore()
    {
        if (_cleanedUp || _tooltipWindow is null || _viewModel is null)
            return;

        if (!_desiredVisible || !_visible || !_hasPlacement || _hwnd == IntPtr.Zero)
        {
            ResetHover();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            ResetHover();
            return;
        }

        // Hide immediately while clicking, and stay hidden until the pointer
        // rests again.
        if ((NativeMethods.GetAsyncKeyState(VkLButton) & 0x8000) != 0)
        {
            ResetHover();
            return;
        }

        if (cursor.X < _placement.Left || cursor.X >= _placement.Right
            || cursor.Y < _placement.Top || cursor.Y >= _placement.Bottom)
        {
            ResetHover();
            return;
        }

        // Ignore hover when another window (Start, notification centre, a
        // menu...) is covering the widget at the pointer.
        var hit = NativeMethods.WindowFromPoint(cursor);
        if (hit == IntPtr.Zero || NativeMethods.GetAncestor(hit, NativeMethods.GaRoot) != _hwnd)
        {
            ResetHover();
            return;
        }

        var target = HitTestHover(cursor.X - _placement.Left, cursor.Y - _placement.Top);
        if (target.Key.Length == 0)
        {
            ResetHover();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var moved = Math.Abs(cursor.X - _hoverLast.X) > HoverMoveTolerancePx
            || Math.Abs(cursor.Y - _hoverLast.Y) > HoverMoveTolerancePx;

        if (_hoverStart == 0
            || !string.Equals(target.Key, _hoverKey, StringComparison.Ordinal)
            || moved)
        {
            _hoverStart = now;
            _hoverKey = target.Key;
            _hoverLast = cursor;
            _tooltipWindow.Hide();
            return;
        }

        if ((now - _hoverStart) * 1000.0 / Stopwatch.Frequency < HoverDelayMs)
            return;

        var (line1, line2) = BuildHoverText(target);
        if (line1.Length == 0)
        {
            _tooltipWindow.Hide();
            return;
        }

        _tooltipWindow.Show(line1, line2, _isLightTheme, _placementDpi, cursor.X, _placementTaskbar);
    }

    private static HoverTarget HitTestHover(int localX, int localY)
    {
        var dipX = localX * 96.0 / Math.Max(96, _placementDpi);

        switch (_currentMode)
        {
            case WidgetLayoutMode.Expanded:
                if (dipX < 256) return TrackTarget;
                if (dipX < 284) return new HoverTarget("prev", true);
                if (dipX < 316) return new HoverTarget("play", true);
                if (dipX < 344) return new HoverTarget("next", true);
                if (dipX < 460) return TrackTarget; // waveform and margins
                if (dipX < 488) return new HoverTarget("chevron", true);
                return default;

            case WidgetLayoutMode.Compact:
                if (dipX < 256) return TrackTarget;
                if (dipX < 288) return new HoverTarget("play", true);
                if (dipX >= 290 && dipX < 318 && _expandedFits)
                    return new HoverTarget("chevron", true);
                return default;

            case WidgetLayoutMode.Mini:
                if (dipX < 56) return TrackTarget;
                if (dipX < 88) return new HoverTarget("play", true);
                return default;

            default:
                return default;
        }
    }

    private static (string Line1, string Line2) BuildHoverText(HoverTarget target)
    {
        if (_viewModel is null)
            return (string.Empty, string.Empty);

        if (target.IsAction)
        {
            var label = target.Key switch
            {
                "prev" => "Предыдущий трек",
                "next" => "Следующий трек",
                "play" => _viewModel.HasTrack
                    ? (_viewModel.IsPlaying ? "Пауза" : "Воспроизвести")
                    : "Открыть Яндекс Музыку",
                "chevron" => _currentMode == WidgetLayoutMode.Expanded ? "Свернуть виджет" : "Развернуть виджет",
                _ => string.Empty,
            };

            return (label, string.Empty);
        }

        var tooltip = _viewModel.Tooltip ?? string.Empty;
        var newline = tooltip.IndexOf('\n');
        return newline < 0
            ? (tooltip, string.Empty)
            : (tooltip[..newline], tooltip[(newline + 1)..]);
    }

    private static void ResetHover()
    {
        _hoverStart = 0;
        _hoverKey = null;
        _tooltipWindow?.Hide();
    }

    private static readonly HoverTarget TrackTarget = new("track", false);

    private readonly record struct HoverTarget(string Key, bool IsAction);

    private static void ApplyMode(WidgetLayoutMode mode)
    {
        if (_currentMode == mode)
            return;

        _currentMode = mode;
        _viewModel?.SetLayoutMode(mode, _expandedFits);
    }

    private static void ApplyTheme(bool isLight, Color surface, Color border)
    {
        if (_hasTheme && _isLightTheme == isLight && _surfaceColor.Equals(surface) && _borderColor.Equals(border))
            return;

        _hasTheme = true;
        _isLightTheme = isLight;
        _surfaceColor = surface;
        _borderColor = border;
        _viewModel?.ApplyTheme(isLight, surface, border);
    }

    private static bool TrySampleTaskbarColors(int taskbarLeft, int taskbarTop, int sampleX, int sampleY, out bool isLight, out Color surface, out Color border)
    {
        isLight = false;
        surface = _surfaceColor;
        border = _borderColor;

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;

        try
        {
            var background = NativeMethods.GetPixel(screenDc, sampleX, sampleY);
            var topLine = NativeMethods.GetPixel(screenDc, sampleX, taskbarTop);
            if (background == NativeMethods.ClrInvalid)
                return false;

            surface = FromColorRef(background);
            isLight = Luminance(surface) > 0.52f;

            if (topLine != NativeMethods.ClrInvalid)
            {
                border = FromColorRef(topLine);
            }
            else
            {
                border = isLight ? Color.FromArgb("#D6D6D6") : Color.FromArgb("#404040");
            }

            // If the sampled top row happens to match the surface (e.g. a
            // taskbar without a highlight line on some builds), fall back to
            // a subtle contrast colour.
            if (ColorDistance(border, surface) < 0.015f)
                border = isLight ? Color.FromArgb("#D0D0D0") : Color.FromArgb("#3A3A3A");

            if (!surface.Equals(_surfaceColor) || !border.Equals(_borderColor))
                WidgetLog.Write($"Sample ({sampleX},{sampleY}) bg=0x{background:X6} top=0x{topLine:X6} -> surface={surface.ToHex()} border={border.ToHex()} light={isLight}");

            return true;
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static Color FromColorRef(uint colorRef)
    {
        return Color.FromRgb((byte)(colorRef & 0xFF), (byte)((colorRef >> 8) & 0xFF), (byte)((colorRef >> 16) & 0xFF));
    }

    private static float Luminance(Color color)
    {
        return 0.2126f * color.Red + 0.7152f * color.Green + 0.0722f * color.Blue;
    }

    private static float ColorDistance(Color a, Color b)
    {
        var dr = a.Red - b.Red;
        var dg = a.Green - b.Green;
        var db = a.Blue - b.Blue;
        return MathF.Sqrt(dr * dr + dg * dg + db * db);
    }

    private static bool TryFallbackOccupancy(IntPtr shellHwnd, NativeMethods.RECT taskbar, out int lastAppRight, out int trayLeft)
    {
        lastAppRight = taskbar.Left;
        trayLeft = taskbar.Right;

        var tray = NativeMethods.FindWindowExW(shellHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero
            && NativeMethods.GetWindowRect(tray, out var trayRect)
            && trayRect.Width > 0
            && trayRect.Left > taskbar.Left
            && trayRect.Left <= taskbar.Right)
        {
            trayLeft = trayRect.Left;
            return trayLeft - lastAppRight > 0;
        }

        return false;
    }

    private static bool IsAutoHideEnabled()
    {
        var data = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
        };
        var state = NativeMethods.SHAppBarMessage(AbmGetState, ref data);
        return ((ulong)state & AbsAutoHide) != 0;
    }

    private static bool IsFullscreenOrQuiet()
    {
        if (NativeMethods.SHQueryUserNotificationState(out var state) != 0)
            return false;

        return state is QunsBusy or QunsRunningD3dFullScreen or QunsPresentationMode;
    }

    private static void SetHidden(string reason = "unspecified")
    {
        if (_desiredVisible || _visible)
            WidgetLog.Write($"Hide: {reason}");
        _desiredVisible = false;
        ResetHover();

        if (_visible || _initialShowDone)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SwHide);
            _visible = false;
        }
    }

    private static void OnLayoutToggleRequested()
    {
        ToggleLayout();
    }

    private static void ToggleLayout()
    {
        if (_viewModel is null)
            return;

        if (_currentMode == WidgetLayoutMode.Expanded)
        {
            _userCollapsed = true;
        }
        else if (_expandedFits)
        {
            _userCollapsed = false;
        }
        else
        {
            // No room to expand; keep the current compact representation.
            return;
        }

        Refresh();
    }

    private static void ToggleAutoStart()
    {
        AutoStartManager.Toggle();
    }

    private static void ExitApplication()
    {
        _timer?.Stop();
        Cleanup();
        _dispatcher?.TryEnqueue(() => Microsoft.Maui.Controls.Application.Current?.Quit());
    }

    private static void OnWindowClosed(object sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        Cleanup();
    }

    private static void Cleanup()
    {
        if (_cleanedUp)
            return;

        _cleanedUp = true;
        _visible = false;

        try
        {
            _timer?.Stop();
            _hoverTimer?.Stop();
            _hoverTimer = null;
            _zOrderTimer?.Stop();
            _zOrderTimer = null;
            _zOrderBurstTimer?.Stop();
            _zOrderBurstTimer = null;
            if (_foregroundHook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
                _foregroundHookProc = null;
            }
        }
        catch
        {
            // ignored on shutdown
        }

        ResetHover();
        _tooltipWindow?.Dispose();
        _tooltipWindow = null;

        _trayIcon?.Dispose();
        _trayIcon = null;

        if (_viewModel is not null)
        {
            _viewModel.LayoutToggleRequested -= OnLayoutToggleRequested;
            _viewModel.Dispose();
            _viewModel = null;
        }
    }

    private static TimeSpan Elapsed(long now, long since)
    {
        return TimeSpan.FromSeconds((now - since) / (double)Stopwatch.Frequency);
    }

    private static bool RectsEqual(NativeMethods.RECT a, NativeMethods.RECT b)
    {
        return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
    }
}
