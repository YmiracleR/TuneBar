using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TuneBar.Core.Utilities;

namespace TuneBar.App;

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
    private TaskbarLyricsSurface? _taskbarSurface;
    private bool _triedTaskbarSurface;
    private EmbeddedTaskbarDisplayTarget? _attachedDisplayTarget;
    private bool _hiddenByTaskbar;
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

    private const double ShellEventCoalesceMilliseconds = 45;
    private const double GlideMaxAnimatedDistancePixels = 900.0;
    private double? _shellChangeAt;
    private bool _shellClosing;
    private double _shellBurstUntil;
    private double _closeGuardUntil;
    private int _closeGuardOriginPrimary;
    private int _closeGuardTargetPrimary;
    private bool _closeGuardVertical;
    private TaskbarGlide? _glide;
    private Rect _glideLastCommitted;

    public EmbeddedTaskbarAnchor() : this(new TaskbarOccupiedSpaceProvider()) { }

    internal EmbeddedTaskbarAnchor(TaskbarOccupiedSpaceProvider occupiedSpace)
    {
        _occupiedSpace = occupiedSpace;
        _changeObserver = new TaskbarChangeObserver(OnTaskbarChanged, _occupiedSpace.Invalidate);
        _occupiedSpace.SnapshotAvailable += OnSnapshotAvailable;
    }

    public bool IsAttached => _windowHandle != IntPtr.Zero && _parentHandle != IntPtr.Zero;
    internal IntPtr PresentationHandle => _taskbarSurface?.Handle ?? _windowHandle;
    // A WPF window can be visible before its native bounds have been positioned on Explorer's taskbar.
    public bool IsPositionReady { get; private set; }

    public event EventHandler? AttachmentLost;
    public event EventHandler? PositionReadyChanged;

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
            if (keptAttachment == EmbeddedTaskbarAttachResult.Unavailable)
            {
                if (IsAttached) Detach(keepHidden: true);
                MonitorAvailableSpace(window, settings, targetDisplay);
            }
            ReportAttachOutcome(keptAttachment, $"NoTaskbarForTarget {taskbarDiagnostic}");
            return keptAttachment;
        }

        var parent = IsWindows11() ? taskbar : FindTaskbarContainer(taskbar);
        if (parent == IntPtr.Zero)
        {
            parent = taskbar;
        }

        if (_windowHandle != hwnd || _taskbarHandle != taskbar)
        {
            Detach(keepHidden: true);
            _windowHandle = hwnd;
            _taskbarHandle = taskbar;
            _parentHandle = parent;
            ApplyOverlayWindowStyle(hwnd);
        }
        else
        {
            _parentHandle = parent;
        }

        if (window.IsVisible && IsWindows11() && !_triedTaskbarSurface)
        {
            _triedTaskbarSurface = true;
            _taskbarSurface = TaskbarLyricsSurface.TryCreate(window, parent);
        }
        window.Topmost = _taskbarSurface is null;
        _attachedDisplayTarget = EmbeddedTaskbarDisplayTarget.Create(targetDisplay);

        MonitorAvailableSpace(window, settings, targetDisplay);

        var attachResult = EmbeddedTaskbarEmbeddingPolicy.FromPositionResult(
            Position(PresentationHandle, parent, window, settings, targetDisplay));
        ReportAttachOutcome(attachResult, $"{(_taskbarSurface is null ? "Overlay" : "Child")}Positioned Target={DescribeTarget(targetDisplay)}");
        return attachResult;
    }

    public void Detach(bool keepHidden = false)
    {
        SuspendPresentation();
        var owningWindow = _positionWindow;
        var wasHiddenByTaskbar = _hiddenByTaskbar;
        _spaceRefreshTimer?.Stop();
        _eventRefreshTimer?.Stop();
        _changeObserver.Detach();
        _occupiedSpace.SetEventMonitoring(false);
        _occupiedSpace.Invalidate();
        _positionWindow = null;
        _positionSettings = null;
        _positionDisplay = null;
        _positionPixelsPerDip = 0;
        _taskbarSurface?.Dispose();
        _taskbarSurface = null;
        _triedTaskbarSurface = false;
        if (_windowHandle != IntPtr.Zero && IsWindow(_windowHandle))
        {
            if (keepHidden) TaskbarNativeMethods.ShowWindow(_windowHandle, 0);
            RestoreTopLevelStyles(_windowHandle, keepHidden);
            if (!keepHidden && (wasHiddenByTaskbar || (owningWindow?.IsVisible == true && !IsWindowVisible(_windowHandle))))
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
        _hiddenByTaskbar = false;
        _closeGuardUntil = 0;
        _shellChangeAt = null;
        _shellBurstUntil = 0;
    }

    internal void OnWindowHidden()
    {
        if (_taskbarSurface is { Handle: var child } && child != IntPtr.Zero)
            TaskbarNativeMethods.ShowWindow(child, 0);
        _hiddenByTaskbar = false;
        SuspendPresentation();
    }

    private void SuspendPresentation()
    {
        StopGlideAnimation();
        _closeGuardUntil = 0;
        SetPositionReady(false);
    }

    private void SetPositionReady(bool ready)
    {
        if (IsPositionReady == ready) return;
        IsPositionReady = ready;
        PositionReadyChanged?.Invoke(this, EventArgs.Empty);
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
    // dispatcher instead of keeping it unused until the next periodic refresh.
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

    internal void NotifyShellWindowChanged(bool isWindowDestroyed, double now)
    {
        if (_disposed || !IsAttached || _positionSettings?.TaskbarAvoidanceEnabled != true)
        {
            return;
        }

        _shellBurstUntil = now + TaskbarOccupiedSpaceProvider.ShellBurstMilliseconds;
        if (_shellChangeAt is not { } previous || now - previous >= ShellEventCoalesceMilliseconds ||
            _shellClosing != isWindowDestroyed)
        {
            _shellChangeAt = now;
            _shellClosing = isWindowDestroyed;
            if (!isWindowDestroyed) _closeGuardUntil = 0;
            _occupiedSpace.NotifyShellWindowChange(isWindowDestroyed);
            RefreshAvailableSpace();
        }

        if (_eventRefreshTimer is not null)
        {
            _eventRefreshTimer.Interval = TimeSpan.FromMilliseconds(20);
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
        if (AnimationClockMilliseconds >= _shellBurstUntil)
        {
            _eventRefreshTimer?.Stop();
        }

        RefreshAvailableSpace();
    }

    internal void InvalidateTaskbarTarget()
    {
        StopGlideAnimation();
        _shellChangeAt = null;
        _shellBurstUntil = 0;
        _closeGuardUntil = 0;
        _changeObserver.Detach();
        _occupiedSpace.SetEventMonitoring(false);
        _occupiedSpace.Invalidate();
    }

    private void RefreshAvailableSpace()
    {
        if (!_disposed && _parentHandle != IntPtr.Zero &&
            (!IsWindow(_parentHandle) || !IsWindow(_windowHandle) || !IsWindow(PresentationHandle)))
        {
            _spaceRefreshTimer?.Stop();
            _eventRefreshTimer?.Stop();
            SuspendPresentation();
            InvalidateTaskbarTarget();
            AttachmentLost?.Invoke(this, EventArgs.Empty);
            return;
        }
        if (_disposed || _positionWindow is not { } window || (!window.IsVisible && !_hiddenByTaskbar) ||
            _positionSettings is not { } settings) return;

        if (IsAttached)
            Position(PresentationHandle, _parentHandle, window, settings, _positionDisplay);
        else
            Attach(window, settings, _positionDisplay);
    }

    internal bool Position(
        IntPtr hwnd,
        IntPtr parent,
        Window window,
        AppSettings settings,
        DisplayMonitor? targetDisplay)
    {
        if (!TryGetVisibleTaskbarBounds(parent, targetDisplay, out var parentRect, out var visibleTaskbarBounds))
        {
            SuspendPresentation();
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

        if (!window.IsVisible && !_hiddenByTaskbar)
        {
            window.Width = width;
            window.Height = height;
            return true;
        }

        var screenLeft = Math.Min(parentRect.Left + bounds.Left, parentRect.Right - bounds.Width);
        var screenTop = Math.Min(parentRect.Top + bounds.Top, parentRect.Bottom - bounds.Height);
        var positionedBounds = new Rect(screenLeft, screenTop, bounds.Width, bounds.Height);
        var taskbarAvailable = IsWindowVisible(parent) && visibleTaskbarBounds.Contains(positionedBounds);
        var isTaskbarChild = _taskbarSurface is not null;
        var fullscreenOcclusion = taskbarAvailable && !isTaskbarChild && IsMonitorOccludedByFullscreen(parent, targetDisplay);
        if (!taskbarAvailable || fullscreenOcclusion)
        {
            if (!_hiddenByTaskbar)
                Log.Diagnostic("EMBED", $"OverlayHidden Reason={(fullscreenOcclusion ? "FullscreenOcclusion" : "TaskbarUnavailable")} Window=0x{hwnd:X} Taskbar=0x{parent:X}");
            _hiddenByTaskbar = true;
            SuspendPresentation();
            _ = SetPresentationBounds(
                hwnd,
                parent,
                IntPtr.Zero,
                screenLeft,
                screenTop,
                bounds.Width,
                bounds.Height,
                TaskbarNativeMethods.SWP_NOZORDER | TaskbarNativeMethods.SWP_NOACTIVATE | 0x0080 /* SWP_HIDEWINDOW */);
            return true;
        }

        var needsShow = _hiddenByTaskbar || (window.IsVisible && !IsWindowVisible(hwnd));

        var needsTopmostRaise = !isTaskbarChild && IsWindowAbove(parent, hwnd);
        if (isTaskbarChild && !RestoreTaskbarChildOrder(hwnd, parent)) return false;

        if (!GetWindowRect(hwnd, out var currentScreenRect))
        {
            SuspendPresentation();
            return false;
        }
        var currentWidth = Math.Max(1, currentScreenRect.Right - currentScreenRect.Left);
        var currentHeight = Math.Max(1, currentScreenRect.Bottom - currentScreenRect.Top);
        var currentBounds = new Rect(currentScreenRect.Left, currentScreenRect.Top, currentWidth, currentHeight);
        var canGlide = IsPositionReady && visibleTaskbarBounds.Contains(currentBounds) && !needsShow;
        if (!canGlide) SuspendPresentation();

        // Anti-bounce monotonic guard: when an app closes on Windows 11, Explorer first reports the
        // final smaller coordinate (e.g. 327 DIP), then ~150ms later reports intermediate visual
        // slide coordinates (e.g. 368.5 -> 338.5 -> 330.5 -> 327). Lock onto the destination so
        // the lyrics widget never bounces right and left.
        var now = AnimationClockMilliseconds;
        var isVertical = taskbar.IsVertical;
        var candidatePrimary = isVertical ? screenTop : screenLeft;
        var activeReferencePrimary = _glide is { } active
            ? (isVertical ? active.Target.Top : active.Target.Left)
            : (isVertical ? currentScreenRect.Top : currentScreenRect.Left);

        if (now < _closeGuardUntil && _closeGuardVertical == isVertical)
        {
            if (candidatePrimary > _closeGuardOriginPrimary + 6)
            {
                // Genuine expansion past pre-close origin (e.g. a new app opened): release guard
                _closeGuardUntil = 0;
            }
            else if (candidatePrimary < _closeGuardTargetPrimary - 4)
            {
                // Another app also closed: extend destination further left/up
                _closeGuardTargetPrimary = candidatePrimary;
                _closeGuardUntil = now + 650;
            }
            else if (candidatePrimary > _closeGuardTargetPrimary)
            {
                // The sample can be part of the visual slide while the end
                // position stays locked to the smaller final coordinate.
                _glide?.ObserveClosingPosition(candidatePrimary, isVertical, now);
                if (isVertical) screenTop = _closeGuardTargetPrimary;
                else screenLeft = _closeGuardTargetPrimary;
            }
        }
        else if (canGlide && candidatePrimary < activeReferencePrimary - 4)
        {
            _closeGuardVertical = isVertical;
            _closeGuardOriginPrimary = isVertical ? currentScreenRect.Top : currentScreenRect.Left;
            _closeGuardTargetPrimary = candidatePrimary;
            _closeGuardUntil = now + 650;
        }

        var target = new Rect(screenLeft, screenTop, bounds.Width, bounds.Height);
        if (!visibleTaskbarBounds.Contains(target))
        {
            _closeGuardUntil = 0;
            target = positionedBounds;
            screenLeft = (int)target.Left;
            screenTop = (int)target.Top;
        }

        if (_glide?.Target == target && canGlide && SystemParameters.ClientAreaAnimation)
        {
            if (needsTopmostRaise)
            {
                RaiseWithoutMoving(hwnd);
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
            StopGlideAnimation();
            SetPositionReady(true);
            return true;
        }

        var deltaDistance = Math.Max(
            Math.Max(Math.Abs(screenLeft - currentScreenRect.Left), Math.Abs(screenTop - currentScreenRect.Top)),
            Math.Max(Math.Abs(bounds.Width - currentWidth), Math.Abs(bounds.Height - currentHeight)));

        if (canGlide &&
            needsBoundsUpdate &&
            SystemParameters.ClientAreaAnimation &&
            deltaDistance > 1 &&
            deltaDistance <= GlideMaxAnimatedDistancePixels)
        {
            var closing = (isVertical ? screenTop : screenLeft) <
                (isVertical ? currentScreenRect.Top : currentScreenRect.Left);
            var shellEventAt = settings.TaskbarAvoidanceEnabled && _shellClosing == closing &&
                (isVertical ? screenTop != currentScreenRect.Top : screenLeft != currentScreenRect.Left) &&
                now < _shellBurstUntil ? _shellChangeAt : null;
            StartOrRetargetGlideAnimation(currentBounds, target, now, shellEventAt, closing);
            if (needsTopmostRaise) RaiseWithoutMoving(hwnd);
            return true;
        }

        StopGlideAnimation();
        uint flags = TaskbarNativeMethods.SWP_NOACTIVATE;
        if (needsShow) flags |= 0x0040; // SWP_SHOWWINDOW
        if (!needsBoundsUpdate) flags |= TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE;

        if (isTaskbarChild && !needsShow) flags |= TaskbarNativeMethods.SWP_NOZORDER;
        var positioned = SetPresentationBounds(
            hwnd,
            parent,
            isTaskbarChild ? IntPtr.Zero : TaskbarNativeMethods.HWND_TOPMOST,
            screenLeft,
            screenTop,
            bounds.Width,
            bounds.Height,
            flags);
        if (positioned && _hiddenByTaskbar)
        {
            _hiddenByTaskbar = false;
            Log.Diagnostic("EMBED", $"OverlayRestored Window=0x{hwnd:X} Taskbar=0x{parent:X}");
        }
        SetPositionReady(positioned);
        return positioned;
    }

    private bool SetPresentationBounds(IntPtr hwnd, IntPtr parent, IntPtr insertAfter,
        int left, int top, int width, int height, uint flags)
    {
        var point = new TaskbarNativeMethods.NativePoint(left, top);
        if (_taskbarSurface is not null && (flags & TaskbarNativeMethods.SWP_NOMOVE) == 0 &&
            !ScreenToClient(parent, ref point)) return false;
        return TaskbarNativeMethods.SetWindowPos(hwnd, insertAfter, point.X, point.Y, width, height, flags);
    }

    private static bool TryGetVisibleTaskbarBounds(IntPtr taskbar, DisplayMonitor? display,
        out TaskbarNativeMethods.NativeRect taskbarRect, out Rect visibleBounds)
    {
        visibleBounds = Rect.Empty;
        if (!GetWindowRect(taskbar, out taskbarRect) || taskbarRect.Right <= taskbarRect.Left ||
            taskbarRect.Bottom <= taskbarRect.Top) return false;

        visibleBounds = new Rect(taskbarRect.Left, taskbarRect.Top,
            taskbarRect.Right - taskbarRect.Left, taskbarRect.Bottom - taskbarRect.Top);
        if (display is not null)
        {
            visibleBounds.Intersect(new Rect(display.Bounds.Left, display.Bounds.Top, display.Width, display.Height));
        }

        return !visibleBounds.IsEmpty;
    }

    internal static double AnimationClockMilliseconds => Stopwatch.GetElapsedTime(0).TotalMilliseconds;

    private void StartOrRetargetGlideAnimation(Rect current, Rect target, double now, double? shellEventAt, bool closing)
    {
        if (_glide is { } active)
        {
            if (!shellEventAt.HasValue || active.ShellEventAt == shellEventAt)
            {
                active.Retarget(target, now);
                return;
            }
        }
        else
        {
            CompositionTarget.Rendering += OnGlideRendering;
        }

        _glideLastCommitted = current;
        _glide = new TaskbarGlide(current, target, now, shellEventAt, closing);
    }

    private static void RaiseWithoutMoving(IntPtr hwnd)
    {
        _ = TaskbarNativeMethods.SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, 0, 0, 0, 0,
            TaskbarNativeMethods.SWP_NOACTIVATE | TaskbarNativeMethods.SWP_NOMOVE | TaskbarNativeMethods.SWP_NOSIZE);
    }

    private void StopGlideAnimation()
    {
        if (_glide is null) return;
        _glide = null;
        CompositionTarget.Rendering -= OnGlideRendering;
    }

    private void OnGlideRendering(object? sender, EventArgs e)
    {
        var hwnd = PresentationHandle;
        if (_disposed || _glide is not { } glide || hwnd == IntPtr.Zero ||
            !IsWindow(hwnd) || _hiddenByTaskbar || _positionWindow?.IsVisible != true)
        {
            StopGlideAnimation();
            return;
        }

        if (!SystemParameters.ClientAreaAnimation)
        {
            StopGlideAnimation();
            RefreshAvailableSpace();
            return;
        }

        var frame = glide.GetFrame(AnimationClockMilliseconds, out var settled);
        var committed = new Rect(Math.Round(frame.Left), Math.Round(frame.Top),
            Math.Max(1, Math.Round(frame.Width)), Math.Max(1, Math.Round(frame.Height)));
        if (!IsWindowVisible(_parentHandle) ||
            !TryGetVisibleTaskbarBounds(_parentHandle, _positionDisplay, out _, out var visibleTaskbarBounds) ||
            !visibleTaskbarBounds.Contains(committed))
        {
            SuspendPresentation();
            RefreshAvailableSpace();
            return;
        }

        if (committed != _glideLastCommitted)
        {
            uint flags = TaskbarNativeMethods.SWP_NOACTIVATE | TaskbarNativeMethods.SWP_NOZORDER;
            if (committed.Size == _glideLastCommitted.Size)
            {
                flags |= TaskbarNativeMethods.SWP_NOSIZE;
            }

            if (SetPresentationBounds(hwnd, _parentHandle, IntPtr.Zero, (int)committed.Left, (int)committed.Top,
                (int)committed.Width, (int)committed.Height, flags))
            {
                _glideLastCommitted = committed;
            }
        }

        if (settled) StopGlideAnimation();
    }

    private static bool IsWindowAbove(IntPtr candidate, IntPtr reference)
    {
        var visited = 0;
        for (var prev = GetWindow(reference, 3 /* GW_HWNDPREV */); prev != IntPtr.Zero && visited++ < 256; prev = GetWindow(prev, 3))
        {
            if (prev == candidate)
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

        return IsFullscreenCoveringTaskbar(fg, taskbarHwnd, monitorBounds);
    }

    internal static bool IsFullscreenCoveringTaskbar(IntPtr foreground, IntPtr taskbar, NativeRect monitor)
    {
        // The taskbar can be raised over a fullscreen player (e.g. by pressing Win).
        // In that case the foreground window's size alone must not hide the lyrics.
        if (!IsWindowAbove(foreground, taskbar)) return false;

        const uint extendedFrameBounds = 9;
        if (DwmGetWindowAttribute(foreground, extendedFrameBounds, out var frame, Marshal.SizeOf<TaskbarNativeMethods.NativeRect>()) != 0 &&
            !GetWindowRect(foreground, out frame)) return false;

        return frame.Left <= monitor.Left + 2 && frame.Top <= monitor.Top + 2 &&
               frame.Right >= monitor.Right - 2 && frame.Bottom >= monitor.Bottom - 2;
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
        Log.Diagnostic("TASKBAR_SPACE", $"{message} Window=0x{PresentationHandle:X} Parent=0x{_parentHandle:X}");
    }

    private EmbeddedTaskbarAttachResult KeepExistingAttachmentIfValid(
        Window window,
        IntPtr hwnd,
        AppSettings settings,
        DisplayMonitor? targetDisplay)
    {
        var parentIsValid = _taskbarHandle != IntPtr.Zero &&
            IsWindow(_taskbarHandle) &&
            (targetDisplay is null || CalculateTaskbarScore(_taskbarHandle, targetDisplay.Bounds).IntersectionArea > 0) &&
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
            Position(PresentationHandle, _parentHandle, window, settings, targetDisplay));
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
        Log.Diagnostic("EMBED", $"AttachResult={summary} Window=0x{PresentationHandle:X} Taskbar=0x{_taskbarHandle:X} Parent=0x{_parentHandle:X}");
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
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hwnd, ref TaskbarNativeMethods.NativePoint point);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out TaskbarNativeMethods.NativeRect rect, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, [Out] char[] className, int maxCount);
}
