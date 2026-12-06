using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.App;

internal readonly record struct EmbeddedTaskbarNativeBounds(int Left, int Top, int Width, int Height);

internal readonly record struct EmbeddedTaskbarDisplayTarget(bool UsesPrimaryTaskbar, string? Id)
{
    public static EmbeddedTaskbarDisplayTarget Create(DisplayMonitor? targetDisplay) =>
        new(targetDisplay is null, targetDisplay?.Id);

    public bool Matches(DisplayMonitor? targetDisplay) =>
        UsesPrimaryTaskbar == (targetDisplay is null) &&
        string.Equals(Id, targetDisplay?.Id, StringComparison.OrdinalIgnoreCase);
}

internal enum EmbeddedTaskbarAttachResult
{
    Unavailable,
    Attached,
    AttachedPositionPending,
    WindowReplacementRequired
}

internal static class EmbeddedTaskbarEmbeddingPolicy
{
    public static EmbeddedTaskbarAttachResult FromPositionResult(bool positioned) =>
        positioned
            ? EmbeddedTaskbarAttachResult.Attached
            : EmbeddedTaskbarAttachResult.AttachedPositionPending;

    public static bool ShouldKeepEmbedded(EmbeddedTaskbarAttachResult result) =>
        result is EmbeddedTaskbarAttachResult.Attached or EmbeddedTaskbarAttachResult.AttachedPositionPending;

    public static bool ShouldKeepExistingAttachment(
        bool sameWindow,
        bool sameTargetDisplay,
        bool parentIsValid) =>
        sameWindow && sameTargetDisplay && parentIsValid;

    // A re-parent of an established embedding to another taskbar cannot revive the
    // invalidated DWM composition surface of the same HWND (verified with native
    // probes), so the host must replace the window instead of re-parenting in place.
    public static bool RequiresWindowReplacement(
        EmbeddedTaskbarDisplayTarget? attachedTarget,
        DisplayMonitor? targetDisplay,
        bool nativeAttachmentChanged = false) =>
        attachedTarget is { } attached && (nativeAttachmentChanged || !attached.Matches(targetDisplay));
}

internal static class EmbeddedTaskbarLayoutCalculator
{
    public static long CalculateIntersectionArea(NativeRect first, NativeRect second)
    {
        var width = Math.Max(0, Math.Min(first.Right, second.Right) - Math.Max(first.Left, second.Left));
        var height = Math.Max(0, Math.Min(first.Bottom, second.Bottom) - Math.Max(first.Top, second.Top));
        return (long)width * height;
    }

    public static double CalculateHorizontalLeft(
        double taskbarWidth,
        double windowWidth,
        LyricsHorizontalAnchor anchor,
        double offset)
    {
        return anchor switch
        {
            LyricsHorizontalAnchor.Left => offset,
            LyricsHorizontalAnchor.Center => (taskbarWidth - windowWidth) / 2.0 + offset,
            _ => taskbarWidth - windowWidth + offset
        };
    }

    public static double CalculateVerticalTop(double taskbarHeight, double windowHeight, double offset, bool alignTop = false)
    {
        return alignTop ? offset : (taskbarHeight - windowHeight) / 2.0 + offset;
    }

    public static double ClampHorizontalLeft(
        double left,
        double taskbarWidth,
        double windowWidth)
    {
        var maximumLeft = Math.Max(0, taskbarWidth - windowWidth);
        return Math.Clamp(left, 0, maximumLeft);
    }

    public static double ClampVerticalTop(
        double top,
        double taskbarHeight,
        double windowHeight)
    {
        var maximumTop = Math.Max(0, taskbarHeight - windowHeight);
        return Math.Clamp(top, 0, maximumTop);
    }

    public static EmbeddedTaskbarNativeBounds ToTaskbarClientBounds(
        double clientLeft,
        double clientTop,
        double width,
        double height,
        double pixelsPerDip)
    {
        pixelsPerDip = double.IsFinite(pixelsPerDip) && pixelsPerDip > 0 ? pixelsPerDip : 1;
        return new EmbeddedTaskbarNativeBounds(
            AlignPhysicalPixel(clientLeft, pixelsPerDip),
            AlignPhysicalPixel(clientTop, pixelsPerDip),
            Math.Max(1, AlignPhysicalPixel(width, pixelsPerDip)),
            Math.Max(1, AlignPhysicalPixel(height, pixelsPerDip)));
    }

    public static bool NeedsNativeBoundsUpdate(
        EmbeddedTaskbarNativeBounds? previousBounds,
        EmbeddedTaskbarNativeBounds targetBounds) =>
        previousBounds is null || previousBounds.Value != targetBounds;

    private static int AlignPhysicalPixel(double value, double pixelsPerDip) =>
        checked((int)Math.Round(value * pixelsPerDip, MidpointRounding.AwayFromZero));
}

internal sealed class EmbeddedTaskbarAnchor : IDisposable
{
    private const int GwlExStyle = -20;
    private const uint GetAncestorParent = 1;
    private const long WsExNoActivate = 0x08000000L;
    private const long WsExToolWindow = 0x00000080L;

    private IntPtr _windowHandle;
    private IntPtr _taskbarHandle;
    private IntPtr _parentHandle;
    private EmbeddedTaskbarDisplayTarget? _attachedDisplayTarget;
    private bool _hiddenByFullscreen;
    private bool _disposed;
    private string? _lastAttachDiagnostic;
    private readonly TaskbarOccupiedSpaceProvider _occupiedSpace;
    private readonly TaskbarChangeObserver _changeObserver;
    private int _spaceRefreshQueued;
    private double _positionPixelsPerDip;
    private DispatcherTimer? _spaceRefreshTimer;
    private DispatcherTimer? _eventRefreshTimer;
    private Window? _positionWindow;
    private AppSettings? _positionSettings;
    private DisplayMonitor? _positionDisplay;
    private string? _lastSpaceDiagnostic;

    // Windows 11 native two-phase taskbar Cubic-Out glide + anti-bounce close lock
    private const double GlideDurationSeconds = 0.215;
    private const double ShellCloseShrinkHoldSeconds = 0.115;
    private const double GlideMaxAnimatedDistancePixels = 900.0;
    private int _shellBurstRemainingSteps;
    private long _lastShellDestroyTick;
    private long _closeGuardUntilTick;
    private int _closeGuardOriginPrimary;
    private int _closeGuardTargetPrimary;
    private bool _closeGuardVertical;
    private bool _hasCommittedPosition;
    private bool _isGliding;
    private long _glideStartTimestamp;
    private double _glideDelaySeconds;
    private double _glideDurationSeconds;
    private double _glideStartLeft;
    private double _glideStartTop;
    private double _glideStartWidth;
    private double _glideStartHeight;
    private double _glideCurrentLeft;
    private double _glideCurrentTop;
    private double _glideCurrentWidth;
    private double _glideCurrentHeight;
    private int _glideTargetLeft;
    private int _glideTargetTop;
    private int _glideTargetWidth;
    private int _glideTargetHeight;
    private int _glideLastCommittedLeft;
    private int _glideLastCommittedTop;
    private int _glideLastCommittedWidth;
    private int _glideLastCommittedHeight;

    public EmbeddedTaskbarAnchor() : this(new TaskbarOccupiedSpaceProvider()) { }

    internal EmbeddedTaskbarAnchor(TaskbarOccupiedSpaceProvider occupiedSpace)
    {
        _occupiedSpace = occupiedSpace;
        _changeObserver = new TaskbarChangeObserver(OnTaskbarChanged, _occupiedSpace.Invalidate);
        _occupiedSpace.SnapshotAvailable += OnSnapshotAvailable;
    }

    public bool IsAttached => _windowHandle != IntPtr.Zero && _parentHandle != IntPtr.Zero;

    public event EventHandler? AttachmentLost;

    public bool IsAttachedToDifferentTarget(DisplayMonitor? targetDisplay) =>
        EmbeddedTaskbarEmbeddingPolicy.RequiresWindowReplacement(_attachedDisplayTarget, targetDisplay);

    public EmbeddedTaskbarAttachResult Attach(Window window, AppSettings settings, DisplayMonitor? targetDisplay)
    {
        if (_disposed)
        {
            return EmbeddedTaskbarAttachResult.Unavailable;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            ReportAttachOutcome(
                EmbeddedTaskbarAttachResult.Unavailable,
                $"NoWindowHandle Target={DescribeTarget(targetDisplay)}");
            return EmbeddedTaskbarAttachResult.Unavailable;
        }

        var taskbar = FindTaskbar(targetDisplay, out var taskbarDiagnostic);
        if (taskbar == IntPtr.Zero)
        {
            var keptAttachment = KeepExistingAttachmentIfValid(window, hwnd, settings, targetDisplay);
            ReportAttachOutcome(keptAttachment, $"NoTaskbarForTarget {taskbarDiagnostic}");
            return keptAttachment;
        }

        var parent = IsWindows11() ? taskbar : FindTaskbarContainer(taskbar);
        if (parent == IntPtr.Zero)
        {
            parent = taskbar;
        }

        // Use top-level overlay anchored to taskbar screen coordinates instead of cross-process SetParent.
        // Cross-process WS_CHILD + WS_EX_LAYERED WPF windows are not composited reliably by Windows 11 DWM.
        if (_windowHandle != hwnd || _taskbarHandle != taskbar)
        {
            Detach();
            _windowHandle = hwnd;
            _taskbarHandle = taskbar;
            _parentHandle = parent;
            ApplyOverlayWindowStyle(hwnd);
        }
        else
        {
            _parentHandle = parent;
        }

        window.Topmost = true;
        _attachedDisplayTarget = EmbeddedTaskbarDisplayTarget.Create(targetDisplay);

        MonitorAvailableSpace(window, settings, targetDisplay);

        var attachResult = EmbeddedTaskbarEmbeddingPolicy.FromPositionResult(
            Position(hwnd, parent, window, settings, targetDisplay));
        ReportAttachOutcome(attachResult, $"OverlayPositioned Target={DescribeTarget(targetDisplay)}");
        return attachResult;
    }

    public void Detach(bool keepHidden = false)
    {
        StopGlideAnimation();
        var owningWindow = _positionWindow;
        var wasHiddenByFullscreen = _hiddenByFullscreen;
        _spaceRefreshTimer?.Stop();
        _eventRefreshTimer?.Stop();
        _changeObserver.Detach();
        _occupiedSpace.SetEventMonitoring(false);
        _occupiedSpace.Invalidate();
        _positionWindow = null;
        _positionSettings = null;
        _positionDisplay = null;
        _positionPixelsPerDip = 0;
        if (_windowHandle != IntPtr.Zero && IsWindow(_windowHandle))
        {
            if (keepHidden) TaskbarNativeMethods.ShowWindow(_windowHandle, 0);
            RestoreTopLevelStyles(_windowHandle, keepHidden);
            if (!keepHidden && (wasHiddenByFullscreen || (owningWindow?.IsVisible == true && !IsWindowVisible(_windowHandle))))
            {
                _ = TaskbarNativeMethods.SetWindowPos(
                    _windowHandle,
                    IntPtr.Zero,
                    0,
                    0,
                    0,
                    0,
                    TaskbarNativeMethods.SWP_NOMOVE |
                    TaskbarNativeMethods.SWP_NOSIZE |
                    TaskbarNativeMethods.SWP_NOZORDER |
                    TaskbarNativeMethods.SWP_NOACTIVATE |
                    TaskbarNativeMethods.SWP_SHOWWINDOW);
            }
        }

        _windowHandle = IntPtr.Zero;
        _taskbarHandle = IntPtr.Zero;
        _parentHandle = IntPtr.Zero;
        _attachedDisplayTarget = null;
        _hiddenByFullscreen = false;
        _hasCommittedPosition = false;
        _closeGuardUntilTick = 0;
        _lastShellDestroyTick = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _occupiedSpace.SnapshotAvailable -= OnSnapshotAvailable;
        Detach(keepHidden: true);
        if (_spaceRefreshTimer is not null) _spaceRefreshTimer.Tick -= OnSpaceRefreshTick;
        if (_eventRefreshTimer is not null) _eventRefreshTimer.Tick -= OnEventRefreshTick;
        _occupiedSpace.Dispose();
        _changeObserver.Dispose();
        _disposed = true;
    }

    private void MonitorAvailableSpace(Window window, AppSettings settings, DisplayMonitor? display)
    {
        var pixelsPerDip = display?.PixelsPerDip ?? TaskbarPlacementService.GetPixelsPerDip(window);
        if (_positionDisplay?.Id != display?.Id || _positionPixelsPerDip != pixelsPerDip)
            _occupiedSpace.Invalidate();
        _positionPixelsPerDip = pixelsPerDip;
        _positionWindow = window;
        _positionSettings = settings;
        _positionDisplay = display;
        if (!settings.TaskbarAvoidanceEnabled) _changeObserver.Detach();
        _occupiedSpace.SetEventMonitoring(settings.TaskbarAvoidanceEnabled && _changeObserver.UpdateTarget(_taskbarHandle));
        if (_eventRefreshTimer is null)
        {
            _eventRefreshTimer = new DispatcherTimer(DispatcherPriority.Normal, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(45)
            };
            _eventRefreshTimer.Tick += OnEventRefreshTick;
        }
        if (_spaceRefreshTimer is null)
        {
            _spaceRefreshTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _spaceRefreshTimer.Tick += OnSpaceRefreshTick;
        }
        _spaceRefreshTimer.Start();
        if (!settings.TaskbarAvoidanceEnabled)
        {
            _eventRefreshTimer.Stop();
        }
    }

    private void OnSpaceRefreshTick(object? sender, EventArgs e) => RefreshAvailableSpace();

    // The reader publishes from a worker. Apply fresh geometry on the owning
    // dispatcher instead of keeping it unused until the next 500 ms timer tick.
    private void OnSnapshotAvailable(object? sender, EventArgs e)
    {
        var dispatcher = Volatile.Read(ref _positionWindow)?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
        if (Interlocked.Exchange(ref _spaceRefreshQueued, 1) != 0) return;
        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            Interlocked.Exchange(ref _spaceRefreshQueued, 0);
            RefreshAvailableSpace();
        }));
    }

    internal void NotifyShellWindowChanged(bool isWindowDestroyed)
    {
        if (_disposed || _windowHandle == IntPtr.Zero || _parentHandle == IntPtr.Zero)
        {
            return;
        }

        if (isWindowDestroyed)
        {
            _lastShellDestroyTick = Environment.TickCount64;
        }
        else
        {
            // A new window opened: cancel any close-left anti-bounce guard so we yield right immediately
            _closeGuardUntilTick = 0;
            _lastShellDestroyTick = 0;
        }

        _occupiedSpace.NotifyShellWindowChange(isWindowDestroyed);
        _shellBurstRemainingSteps = 4;
        RefreshAvailableSpace();
        if (_eventRefreshTimer is not null)
        {
            _eventRefreshTimer.Interval = TimeSpan.FromMilliseconds(40);
            _eventRefreshTimer.Stop();
            _eventRefreshTimer.Start();
        }
    }

    private void OnTaskbarChanged()
    {
        _occupiedSpace.NotifyChanged();
        if (_eventRefreshTimer is { IsEnabled: false })
        {
            _eventRefreshTimer.Interval = TimeSpan.FromMilliseconds(45);
            _eventRefreshTimer.Start();
        }
    }

    private void OnEventRefreshTick(object? sender, EventArgs e)
    {
        if (_shellBurstRemainingSteps > 0)
        {
            _shellBurstRemainingSteps--;
            if (_eventRefreshTimer is not null)
            {
                _eventRefreshTimer.Interval = _shellBurstRemainingSteps switch
                {
                    3 => TimeSpan.FromMilliseconds(45),
                    2 => TimeSpan.FromMilliseconds(65),
                    1 => TimeSpan.FromMilliseconds(95),
                    _ => TimeSpan.FromMilliseconds(45)
                };
            }
            if (_shellBurstRemainingSteps == 0)
            {
                _eventRefreshTimer?.Stop();
            }
        }
        else
        {
            _eventRefreshTimer?.Stop();
        }

        RefreshAvailableSpace();
    }

    internal void InvalidateTaskbarTarget()
    {
        _changeObserver.Detach();
        _occupiedSpace.SetEventMonitoring(false);
        _occupiedSpace.Invalidate();
    }

    private void RefreshAvailableSpace()
    {
        if (!_disposed && _parentHandle != IntPtr.Zero &&
            (!IsWindow(_parentHandle) || !IsWindow(_windowHandle)))
        {
            _spaceRefreshTimer?.Stop();
            _eventRefreshTimer?.Stop();
            InvalidateTaskbarTarget();
            AttachmentLost?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (!_disposed && _positionWindow is { } window && (window.IsVisible || _hiddenByFullscreen) &&
            _positionSettings is { } settings &&
            _windowHandle != IntPtr.Zero && _parentHandle != IntPtr.Zero && IsWindow(_parentHandle))
            Position(_windowHandle, _parentHandle, window, settings, _positionDisplay);
    }

    internal bool Position(
        IntPtr hwnd,
        IntPtr parent,
        Window window,
        AppSettings settings,
        DisplayMonitor? targetDisplay)
    {
        if (!GetWindowRect(parent, out var parentRect))
        {
            return false;
        }

        var pixelsPerDip = targetDisplay?.PixelsPerDip ?? TaskbarPlacementService.GetPixelsPerDip(window);
        var taskbarWidth = (parentRect.Right - parentRect.Left) / pixelsPerDip;
        var taskbarHeight = (parentRect.Bottom - parentRect.Top) / pixelsPerDip;
        var taskbar = new TaskbarBounds(0, 0, taskbarWidth, taskbarHeight);
        var (width, height, clientLeft, clientTop) = EmbeddedTaskbarPosition.Calculate(settings, taskbar, pixelsPerDip);
        if (settings.TaskbarAvoidanceEnabled)
        {
            // Query Explorer's taskbar tree, but fit the lyrics inside its actual embedding host.
            var occupied = _occupiedSpace.GetOccupiedBounds(_taskbarHandle == IntPtr.Zero ? parent : _taskbarHandle, new Rect(
                parentRect.Left, parentRect.Top,
                parentRect.Right - parentRect.Left, parentRect.Bottom - parentRect.Top));
            var logical = occupied is null ? null : TaskbarOccupiedSpaceProvider.ToLogicalBounds(
                occupied, taskbar.IsVertical ? parentRect.Top : parentRect.Left, pixelsPerDip);
            if (logical is not null && TaskbarFreeSpaceLayout.TryPlace(
                    taskbar.IsVertical ? taskbarHeight : taskbarWidth,
                    taskbar.IsVertical ? height : width,
                    taskbar.IsVertical ? clientTop : clientLeft,
                    logical, out var available))
            {
                if (taskbar.IsVertical)
                {
                    clientTop = available.Start;
                    height = available.Length;
                }
                else
                {
                    clientLeft = available.Start;
                    width = available.Length;
                }
                ReportSpaceDiagnostic($"Left={clientLeft:F1} Top={clientTop:F1} Width={width:F1} Height={height:F1} Scale={pixelsPerDip:F2}");
            }
            else
            {
                // Unknown or insufficient space uses the same configured bounds as
                // disabling avoidance; keep polling so valid free space can recover.
                ReportSpaceDiagnostic(logical is null ? "BoundsUnavailableFallback" : "NoFreeSpaceFallback");
            }
        }
        else ReportSpaceDiagnostic("AvoidanceDisabled");

        if (window.Width != width)
        {
            window.Width = width;
        }

        if (window.Height != height)
        {
            window.Height = height;
        }

        clientLeft = EmbeddedTaskbarLayoutCalculator.ClampHorizontalLeft(
            clientLeft,
            taskbarWidth,
            width);
        clientTop = EmbeddedTaskbarLayoutCalculator.ClampVerticalTop(
            clientTop,
            taskbarHeight,
            height);

        var bounds = EmbeddedTaskbarLayoutCalculator.ToTaskbarClientBounds(
            clientLeft,
            clientTop,
            width,
            height,
            pixelsPerDip);

        if (!window.IsVisible && !_hiddenByFullscreen)
        {
            return true;
        }

        var screenLeft = parentRect.Left + bounds.Left;
        var screenTop = parentRect.Top + bounds.Top;
        var hiddenByFullscreen = !IsWindowVisible(parent) || IsMonitorOccludedByFullscreen(parent, targetDisplay);
        if (hiddenByFullscreen)
        {
            StopGlideAnimation();
            _hiddenByFullscreen = true;
            _ = TaskbarNativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                screenLeft,
                screenTop,
                bounds.Width,
                bounds.Height,
                TaskbarNativeMethods.SWP_NOZORDER | TaskbarNativeMethods.SWP_NOACTIVATE | 0x0080 /* SWP_HIDEWINDOW */);
            return true;
        }

        var restoreFromFullscreen = _hiddenByFullscreen;
        _hiddenByFullscreen = false;

        var needsShow = restoreFromFullscreen || (window.IsVisible && !IsWindowVisible(hwnd));
        var needsTopmostRaise = IsBehindTaskbar(hwnd, parent);

        var currentScreenRect = GetWindowRect(hwnd, out var currentRect)
            ? currentRect
            : new TaskbarNativeMethods.NativeRect(screenLeft, screenTop, screenLeft + bounds.Width, screenTop + bounds.Height);
        var currentWidth = Math.Max(1, currentScreenRect.Right - currentScreenRect.Left);
        var currentHeight = Math.Max(1, currentScreenRect.Bottom - currentScreenRect.Top);

        // Anti-bounce monotonic guard: when an app closes on Windows 11, Explorer first reports the
        // final smaller coordinate (e.g. 327 DIP), then ~150ms later reports intermediate visual
        // slide coordinates (e.g. 368.5 -> 338.5 -> 330.5 -> 327). Lock onto the destination so
        // the lyrics widget never bounces right and left.
        var nowTick = Environment.TickCount64;
        var isVertical = taskbar.IsVertical;
        var candidatePrimary = isVertical ? screenTop : screenLeft;
        var activeReferencePrimary = _isGliding
            ? (isVertical ? _glideTargetTop : _glideTargetLeft)
            : (isVertical ? currentScreenRect.Top : currentScreenRect.Left);

        if (nowTick < _closeGuardUntilTick && _closeGuardVertical == isVertical)
        {
            if (candidatePrimary > _closeGuardOriginPrimary + 6)
            {
                // Genuine expansion past pre-close origin (e.g. a new app opened): release guard
                _closeGuardUntilTick = 0;
            }
            else if (candidatePrimary < _closeGuardTargetPrimary - 4)
            {
                // Another app also closed: extend destination further left/up
                _closeGuardTargetPrimary = candidatePrimary;
                _closeGuardUntilTick = nowTick + 650;
            }
            else if (candidatePrimary > _closeGuardTargetPrimary)
            {
                // Suppress transient intermediate XAML animation bounce-back reading!
                if (isVertical) screenTop = _closeGuardTargetPrimary;
                else screenLeft = _closeGuardTargetPrimary;
            }
        }
        else if (_hasCommittedPosition && !needsShow && candidatePrimary < activeReferencePrimary - 4)
        {
            _closeGuardVertical = isVertical;
            _closeGuardOriginPrimary = isVertical ? currentScreenRect.Top : currentScreenRect.Left;
            _closeGuardTargetPrimary = candidatePrimary;
            _closeGuardUntilTick = nowTick + 650;
        }

        if (_isGliding &&
            _glideTargetLeft == screenLeft &&
            _glideTargetTop == screenTop &&
            _glideTargetWidth == bounds.Width &&
            _glideTargetHeight == bounds.Height)
        {
            if (needsShow || needsTopmostRaise)
            {
                uint raiseFlags = TaskbarNativeMethods.SWP_NOACTIVATE |
                    TaskbarNativeMethods.SWP_NOMOVE |
                    TaskbarNativeMethods.SWP_NOSIZE;
                if (needsShow) raiseFlags |= 0x0040;
                _ = TaskbarNativeMethods.SetWindowPos(
                    hwnd,
                    new IntPtr(-1) /* HWND_TOPMOST */,
                    0, 0, 0, 0,
                    raiseFlags);
            }
            return true;
        }

        var needsBoundsUpdate =
            currentScreenRect.Left != screenLeft ||
            currentScreenRect.Top != screenTop ||
            currentWidth != bounds.Width ||
            currentHeight != bounds.Height;

        if (!needsBoundsUpdate && !needsShow && !needsTopmostRaise)
        {
            _hasCommittedPosition = true;
            return true;
        }

        var deltaDistance = Math.Max(
            Math.Max(Math.Abs(screenLeft - currentScreenRect.Left), Math.Abs(screenTop - currentScreenRect.Top)),
            Math.Max(Math.Abs(bounds.Width - currentWidth), Math.Abs(bounds.Height - currentHeight)));

        if (_hasCommittedPosition &&
            !needsShow &&
            needsBoundsUpdate &&
            SystemParameters.ClientAreaAnimation &&
            deltaDistance > 1 &&
            deltaDistance <= GlideMaxAnimatedDistancePixels)
        {
            var isClosingShift = (isVertical ? screenTop : screenLeft) < (isVertical ? currentScreenRect.Top : currentScreenRect.Left);
            var recentDestroy = isClosingShift && !_isGliding && (nowTick - _lastShellDestroyTick) <= 180;
            StartOrRetargetGlideAnimation(
                currentScreenRect.Left,
                currentScreenRect.Top,
                currentWidth,
                currentHeight,
                screenLeft,
                screenTop,
                bounds.Width,
                bounds.Height,
                delaySeconds: recentDestroy ? ShellCloseShrinkHoldSeconds : 0.0,
                durationSeconds: isClosingShift ? GlideDurationSeconds : 0.195,
                needsTopmostRaise);
            return true;
        }

        StopGlideAnimation();
        uint flags = TaskbarNativeMethods.SWP_NOACTIVATE;
        if (needsShow) flags |= 0x0040; // SWP_SHOWWINDOW
        if (!needsBoundsUpdate) flags |= TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE;

        var positioned = TaskbarNativeMethods.SetWindowPos(
            hwnd,
            new IntPtr(-1) /* HWND_TOPMOST */,
            screenLeft,
            screenTop,
            bounds.Width,
            bounds.Height,
            flags);
        if (positioned)
        {
            _hasCommittedPosition = true;
        }
        return positioned;
    }

    private void StartOrRetargetGlideAnimation(
        int currentLeft,
        int currentTop,
        int currentWidth,
        int currentHeight,
        int targetLeft,
        int targetTop,
        int targetWidth,
        int targetHeight,
        double delaySeconds,
        double durationSeconds,
        bool needsTopmostRaise)
    {
        if (!_isGliding)
        {
            _glideCurrentLeft = currentLeft;
            _glideCurrentTop = currentTop;
            _glideCurrentWidth = currentWidth;
            _glideCurrentHeight = currentHeight;
            _glideLastCommittedLeft = currentLeft;
            _glideLastCommittedTop = currentTop;
            _glideLastCommittedWidth = currentWidth;
            _glideLastCommittedHeight = currentHeight;
            _isGliding = true;
            CompositionTarget.Rendering += OnGlideRendering;
        }

        _glideStartLeft = _glideCurrentLeft;
        _glideStartTop = _glideCurrentTop;
        _glideStartWidth = _glideCurrentWidth;
        _glideStartHeight = _glideCurrentHeight;
        _glideTargetLeft = targetLeft;
        _glideTargetTop = targetTop;
        _glideTargetWidth = targetWidth;
        _glideTargetHeight = targetHeight;
        _glideDelaySeconds = Math.Max(0, delaySeconds);
        _glideDurationSeconds = Math.Max(0.08, durationSeconds);
        _glideStartTimestamp = Stopwatch.GetTimestamp();

        if (needsTopmostRaise && _windowHandle != IntPtr.Zero && IsWindow(_windowHandle))
        {
            _ = TaskbarNativeMethods.SetWindowPos(
                _windowHandle,
                new IntPtr(-1) /* HWND_TOPMOST */,
                0, 0, 0, 0,
                TaskbarNativeMethods.SWP_NOACTIVATE | TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE);
        }
    }

    private void StopGlideAnimation()
    {
        if (!_isGliding)
        {
            return;
        }

        _isGliding = false;
        CompositionTarget.Rendering -= OnGlideRendering;
    }

    private void OnGlideRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_isGliding || _windowHandle == IntPtr.Zero || !IsWindow(_windowHandle) || _hiddenByFullscreen)
        {
            StopGlideAnimation();
            return;
        }

        var elapsed = (Stopwatch.GetTimestamp() - _glideStartTimestamp) / (double)Stopwatch.Frequency;
        if (elapsed < _glideDelaySeconds)
        {
            return;
        }

        var activeElapsed = elapsed - _glideDelaySeconds;
        var t = Math.Clamp(activeElapsed / _glideDurationSeconds, 0.0, 1.0);
        // Windows 11 Fluent Cubic Ease-Out: 1 - (1 - t)^3
        var inv = 1.0 - t;
        var ease = 1.0 - (inv * inv * inv);

        _glideCurrentLeft = _glideStartLeft + (_glideTargetLeft - _glideStartLeft) * ease;
        _glideCurrentTop = _glideStartTop + (_glideTargetTop - _glideStartTop) * ease;
        _glideCurrentWidth = _glideStartWidth + (_glideTargetWidth - _glideStartWidth) * ease;
        _glideCurrentHeight = _glideStartHeight + (_glideTargetHeight - _glideStartHeight) * ease;

        var settled = t >= 1.0;
        var commitLeft = settled ? _glideTargetLeft : (int)Math.Round(_glideCurrentLeft);
        var commitTop = settled ? _glideTargetTop : (int)Math.Round(_glideCurrentTop);
        var commitWidth = Math.Max(1, settled ? _glideTargetWidth : (int)Math.Round(_glideCurrentWidth));
        var commitHeight = Math.Max(1, settled ? _glideTargetHeight : (int)Math.Round(_glideCurrentHeight));

        if (commitLeft != _glideLastCommittedLeft ||
            commitTop != _glideLastCommittedTop ||
            commitWidth != _glideLastCommittedWidth ||
            commitHeight != _glideLastCommittedHeight)
        {
            uint flags = TaskbarNativeMethods.SWP_NOACTIVATE | TaskbarNativeMethods.SWP_NOZORDER;
            if (commitWidth == _glideLastCommittedWidth && commitHeight == _glideLastCommittedHeight)
            {
                flags |= TaskbarNativeMethods.SWP_NOSIZE;
            }

            _ = TaskbarNativeMethods.SetWindowPos(
                _windowHandle,
                IntPtr.Zero,
                commitLeft,
                commitTop,
                commitWidth,
                commitHeight,
                flags);

            _glideLastCommittedLeft = commitLeft;
            _glideLastCommittedTop = commitTop;
            _glideLastCommittedWidth = commitWidth;
            _glideLastCommittedHeight = commitHeight;
        }

        if (settled)
        {
            StopGlideAnimation();
        }
    }

    private static bool IsBehindTaskbar(IntPtr overlayHwnd, IntPtr taskbarHwnd)
    {
        // Walk windows above overlayHwnd (GW_HWNDPREV = 3); if taskbarHwnd is above us, re-raise overlayHwnd.
        var visited = 0;
        for (var prev = GetWindow(overlayHwnd, 3); prev != IntPtr.Zero && visited++ < 32; prev = GetWindow(prev, 3))
        {
            if (prev == taskbarHwnd)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMonitorOccludedByFullscreen(IntPtr taskbarHwnd, DisplayMonitor? targetDisplay)
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == taskbarHwnd || !IsWindowVisible(fg))
        {
            return false;
        }

        _ = GetWindowThreadProcessId(fg, out var fgPid);
        if (fgPid == 0 || fgPid == Environment.ProcessId)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(taskbarHwnd, out var shellPid);
        if (fgPid == shellPid)
        {
            return false;
        }

        if (!GetWindowRect(fg, out var fgRect))
        {
            return false;
        }

        NativeRect monitorBounds;
        if (targetDisplay is not null)
        {
            monitorBounds = targetDisplay.Bounds;
        }
        else if (GetWindowRect(taskbarHwnd, out var tbRect))
        {
            var monitor = TaskbarNativeMethods.MonitorFromPoint(
                new TaskbarNativeMethods.NativePoint((tbRect.Left + tbRect.Right) / 2, (tbRect.Top + tbRect.Bottom) / 2),
                TaskbarNativeMethods.MONITOR_DEFAULTTOPRIMARY);
            var info = new TaskbarNativeMethods.MonitorInfo { Size = Marshal.SizeOf<TaskbarNativeMethods.MonitorInfo>() };
            if (monitor == IntPtr.Zero || !TaskbarNativeMethods.GetMonitorInfo(monitor, ref info))
            {
                return false;
            }
            monitorBounds = new NativeRect(
                info.Monitor.Left,
                info.Monitor.Top,
                info.Monitor.Right,
                info.Monitor.Bottom);
        }
        else
        {
            return false;
        }

        return fgRect.Left <= monitorBounds.Left + 2 &&
               fgRect.Top <= monitorBounds.Top + 2 &&
               fgRect.Right >= monitorBounds.Right - 2 &&
               fgRect.Bottom >= monitorBounds.Bottom - 2;
    }

    internal static bool RestoreTaskbarChildOrder(IntPtr hwnd, IntPtr parent)
    {
        if (!IsWindows11() || GetAncestor(hwnd, GetAncestorParent) != parent ||
            !IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var windowRect)) return true;
        _ = GetWindowThreadProcessId(parent, out var parentProcess);
        if (parentProcess == 0) return true;
        var visited = 0;
        char[]? className = null;
        // Explorer can insert its XAML host above an already attached lyrics child.
        // Geometry polling must also repair this when the rectangle is unchanged.
        for (var sibling = GetWindow(hwnd, 3); sibling != IntPtr.Zero && visited++ < 64; sibling = GetWindow(sibling, 3))
        {
            _ = GetWindowThreadProcessId(sibling, out var process);
            if (process != parentProcess || !IsWindowVisible(sibling)) continue;
            className ??= new char[128];
            var classLength = GetClassName(sibling, className, className.Length);
            if (!className.AsSpan(0, classLength).SequenceEqual("Windows.UI.Composition.DesktopWindowContentBridge") ||
                !GetWindowRect(sibling, out var siblingRect) ||
                EmbeddedTaskbarLayoutCalculator.CalculateIntersectionArea(
                    new NativeRect(windowRect.Left, windowRect.Top, windowRect.Right, windowRect.Bottom),
                    new NativeRect(siblingRect.Left, siblingRect.Top, siblingRect.Right, siblingRect.Bottom)) == 0) continue;

            // Insert immediately above the occluding host. Keep any other foreground
            // sibling ahead of us; this never promotes the taskbar or uses TOPMOST.
            var insertAfter = GetWindow(sibling, 3);
            var restored = TaskbarNativeMethods.SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0,
                TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE | TaskbarNativeMethods.SWP_NOACTIVATE);
            if (restored)
                Log.Diagnostic("EMBED", $"TaskbarChildOrderRestored Window=0x{hwnd:X} Parent=0x{parent:X} " +
                    $"Occluder=0x{sibling:X} InsertAfter=0x{insertAfter:X}");
            return restored;
        }
        return true;
    }

    private void ReportSpaceDiagnostic(string message)
    {
        if (_lastSpaceDiagnostic == message) return;
        _lastSpaceDiagnostic = message;
        Log.Diagnostic("TASKBAR_SPACE", $"{message} Window=0x{_windowHandle:X} Parent=0x{_parentHandle:X}");
    }

    private EmbeddedTaskbarAttachResult KeepExistingAttachmentIfValid(
        Window window,
        IntPtr hwnd,
        AppSettings settings,
        DisplayMonitor? targetDisplay)
    {
        var parentIsValid = _taskbarHandle != IntPtr.Zero &&
            IsWindow(_taskbarHandle) &&
            _parentHandle != IntPtr.Zero &&
            IsWindow(_parentHandle);
        var isSameTarget = IsSameTargetDisplay(targetDisplay);
        if (!EmbeddedTaskbarEmbeddingPolicy.ShouldKeepExistingAttachment(
                _windowHandle == hwnd,
                isSameTarget,
                parentIsValid))
        {
            return EmbeddedTaskbarAttachResult.Unavailable;
        }

        MonitorAvailableSpace(window, settings, targetDisplay);

        return EmbeddedTaskbarEmbeddingPolicy.FromPositionResult(
            Position(hwnd, _parentHandle, window, settings, targetDisplay));
    }

    private bool IsSameTargetDisplay(DisplayMonitor? targetDisplay) =>
        _attachedDisplayTarget is { } attachedTarget && attachedTarget.Matches(targetDisplay);

    private static bool IsWindows11() =>
        Environment.OSVersion.Version.Major == 10 &&
        Environment.OSVersion.Version.Build >= 22000;

    private void ReportAttachOutcome(EmbeddedTaskbarAttachResult result, string reason)
    {
        var summary = $"{result} Reason={reason}";
        if (string.Equals(summary, _lastAttachDiagnostic, StringComparison.Ordinal))
        {
            return;
        }

        _lastAttachDiagnostic = summary;
        Log.Diagnostic("EMBED", $"AttachResult={summary} Window=0x{_windowHandle:X} Taskbar=0x{_taskbarHandle:X} Parent=0x{_parentHandle:X}");
    }

    private static string DescribeTarget(DisplayMonitor? targetDisplay) =>
        targetDisplay?.Id ?? "primary";

    private static void ApplyOverlayWindowStyle(IntPtr hwnd)
    {
        var extendedStyle = TaskbarNativeMethods.GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        _ = TaskbarNativeMethods.SetWindowLongPtr(
            hwnd,
            GwlExStyle,
            new IntPtr(extendedStyle | WsExToolWindow | WsExNoActivate));
    }

    private static void RestoreTopLevelStyles(IntPtr hwnd, bool keepHidden)
    {
        _ = keepHidden;
        // Overlay mode never alters GWL_STYLE; only clear WS_EX_NOACTIVATE while keeping WS_EX_TOOLWINDOW.
        // Never overwrite GWL_STYLE from an early snapshot (which can lack WS_VISIBLE and hide the floating window).
        var extendedStyle = TaskbarNativeMethods.GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        _ = TaskbarNativeMethods.SetWindowLongPtr(
            hwnd,
            GwlExStyle,
            new IntPtr((extendedStyle & ~WsExNoActivate) | WsExToolWindow));
    }

    private static IntPtr FindTaskbar(DisplayMonitor? targetDisplay, out string diagnostic)
    {
        var primaryTaskbar = FindWindow("Shell_TrayWnd", null);
        if (targetDisplay is null)
        {
            diagnostic = $"Target=primary Primary={(primaryTaskbar != IntPtr.Zero)}";
            return primaryTaskbar;
        }

        var taskbars = new List<IntPtr>();
        if (primaryTaskbar != IntPtr.Zero)
        {
            taskbars.Add(primaryTaskbar);
        }

        var secondaryCount = 0;
        var secondaryTaskbar = IntPtr.Zero;
        while (true)
        {
            secondaryTaskbar = FindWindowEx(
                IntPtr.Zero,
                secondaryTaskbar,
                "Shell_SecondaryTrayWnd",
                null);
            if (secondaryTaskbar == IntPtr.Zero)
            {
                break;
            }

            secondaryCount++;
            taskbars.Add(secondaryTaskbar);
        }

        var match = taskbars
            .Select(handle => new { Handle = handle, Score = CalculateTaskbarScore(handle, targetDisplay.Bounds) })
            .OrderByDescending(candidate => candidate.Score.IntersectionArea)
            .ThenBy(candidate => candidate.Score.CenterDistanceSquared)
            .FirstOrDefault();
        var bounds = targetDisplay.Bounds;
        diagnostic =
            $"Target={bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom} " +
            $"Primary={(primaryTaskbar != IntPtr.Zero)} Secondary={secondaryCount} " +
            $"BestIntersection={match?.Score.IntersectionArea ?? 0}";
        return match is not null && match.Score.IntersectionArea > 0
            ? match.Handle
            : IntPtr.Zero;
    }

    private static (long IntersectionArea, long CenterDistanceSquared) CalculateTaskbarScore(
        IntPtr taskbar,
        NativeRect displayBounds)
    {
        if (!GetWindowRect(taskbar, out var taskbarBounds))
        {
            return (0, long.MaxValue);
        }

        var intersectionArea = EmbeddedTaskbarLayoutCalculator.CalculateIntersectionArea(
            new NativeRect(taskbarBounds.Left, taskbarBounds.Top, taskbarBounds.Right, taskbarBounds.Bottom),
            displayBounds);
        var taskbarCenterX = ((long)taskbarBounds.Left + taskbarBounds.Right) / 2;
        var taskbarCenterY = ((long)taskbarBounds.Top + taskbarBounds.Bottom) / 2;
        var displayCenterX = ((long)displayBounds.Left + displayBounds.Right) / 2;
        var displayCenterY = ((long)displayBounds.Top + displayBounds.Bottom) / 2;
        var deltaX = taskbarCenterX - displayCenterX;
        var deltaY = taskbarCenterY - displayCenterY;
        return (intersectionArea, (deltaX * deltaX) + (deltaY * deltaY));
    }

    private static IntPtr FindTaskbarContainer(IntPtr taskbar)
    {
        var reBar = FindWindowEx(taskbar, IntPtr.Zero, "ReBarWindow32", null);
        return reBar != IntPtr.Zero ? reBar : FindWindowEx(taskbar, IntPtr.Zero, "WorkerW", null);
    }

    internal static TaskbarBounds? GetEmbeddingBounds(DisplayMonitor display)
    {
        var taskbar = FindTaskbar(display, out _);
        if (taskbar == IntPtr.Zero) return null;
        var parent = IsWindows11() ? taskbar : FindTaskbarContainer(taskbar);
        if (parent == IntPtr.Zero || !GetWindowRect(parent, out var bounds) ||
            bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            return null;
        return new TaskbarBounds(0, 0, (bounds.Right - bounds.Left) / display.PixelsPerDip,
            (bounds.Bottom - bounds.Top) / display.PixelsPerDip);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindowEx(
        IntPtr parent,
        IntPtr childAfter,
        string? className,
        string? windowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out TaskbarNativeMethods.NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] className, int maxCount);
}
