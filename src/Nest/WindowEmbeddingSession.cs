using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Nest.Interop;

namespace Nest;

/// <summary>
/// Nests one external top-level HWND and its owned popup windows inside a WinForms
/// surface, then restores their original parents, styles, owners, and placements.
/// </summary>
internal sealed class WindowEmbeddingSession : IDisposable
{
    private readonly Control _host;
    private readonly Dictionary<IntPtr, OwnedWindowState> _ownedWindows = new();
    private readonly List<IntPtr> _ownedWindowOrder = new();
    private readonly HashSet<IntPtr> _ignoredOwnedWindows = new();
    private readonly HashSet<IntPtr> _processWindowsBeforeAttach = new();
    private WindowSnapshot? _snapshot;
    private uint _rootProcessId;
    private bool _disposed;

    internal WindowEmbeddingSession(Control host)
    {
        _host = host;
        _host.Resize += OnHostResize;
    }

    internal event EventHandler? Changed;

    internal WindowEntry? Current { get; private set; }

    internal bool IsAttached => _snapshot is { } snapshot && NativeMethods.IsWindow(snapshot.Handle);

    internal void Attach(WindowEntry entry)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(WindowEmbeddingSession));
        }

        Detach();
        if (!NativeMethods.IsWindow(entry.Handle))
        {
            throw new InvalidOperationException("That window has already closed. Refresh the list and choose another window.");
        }

        NativeMethods.GetWindowThreadProcessId(entry.Handle, out var processId);
        if (processId == (uint)Environment.ProcessId)
        {
            throw new InvalidOperationException("Nest cannot embed one of its own windows.");
        }

        if (!_host.IsHandleCreated)
        {
            _ = _host.Handle;
        }

        var rootSnapshot = CaptureSnapshot(entry.Handle);
        var originalClientOrigin = GetClientScreenOrigin(entry.Handle);
        var alreadyOwnedPopups = CaptureOwnedPopups(entry.Handle, processId, originalClientOrigin);
        var preexistingProcessWindows = CaptureProcessWindows(processId);

        try
        {
            SetParentChecked(entry.Handle, _host.Handle);
            SetWindowLongChecked(entry.Handle, NativeMethods.GwlStyle, MakeChildStyle(rootSnapshot.Style));
            SetWindowLongChecked(entry.Handle, NativeMethods.GwlExStyle, MakeChildExtendedStyle(rootSnapshot.ExtendedStyle));
            SetWindowPosition(
                entry.Handle,
                new NativeRect
                {
                    Left = 0,
                    Top = 0,
                    Right = Math.Max(1, _host.ClientSize.Width),
                    Bottom = Math.Max(1, _host.ClientSize.Height)
                },
                frameChanged: true,
                show: true,
                bringToFront: true);

            _snapshot = rootSnapshot;
            Current = entry;
            _rootProcessId = processId;
            _processWindowsBeforeAttach.Clear();
            foreach (var window in preexistingProcessWindows)
            {
                _processWindowsBeforeAttach.Add(window);
            }

            // Capture and nest visible owned windows before the root has moved, so
            // their initial position is relative to the game's original client area.
            foreach (var popup in alreadyOwnedPopups)
            {
                TryAttachOwnedWindow(popup.Handle, popup.Snapshot, popup.SurfaceBounds, createdDuringSession: false);
            }

            NativeMethods.ShowWindow(entry.Handle, NativeMethods.SwShow);
            RefreshOwnedWindows();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            _snapshot = null;
            Current = null;
            Restore(rootSnapshot);
            RestoreOwnedWindows(rootSnapshot.Handle);
            ResetTracking();
            throw;
        }
    }

    /// <summary>
    /// Finds visible owned popups created after attach and keeps already-nested
    /// popups aligned with the root window. Call periodically from the UI thread.
    /// </summary>
    internal void RefreshOwnedWindows()
    {
        if (_disposed || _snapshot is not { } root)
        {
            return;
        }

        if (!NativeMethods.IsWindow(root.Handle))
        {
            Detach();
            return;
        }

        RemoveClosedOwnedWindows();
        UpdateOwnedWindowPositions(root.Handle);

        var newPopups = new List<OwnedWindowCandidate>();
        var rootClientOrigin = GetClientScreenOrigin(root.Handle);
        NativeMethods.EnumWindows((window, _) =>
        {
            if (window == root.Handle ||
                _ownedWindows.ContainsKey(window) ||
                _ignoredOwnedWindows.Contains(window) ||
                !NativeMethods.IsWindowVisible(window))
            {
                return true;
            }

            var owner = NativeMethods.GetWindow(window, NativeMethods.GwOwner);
            NativeMethods.GetWindowThreadProcessId(window, out var processId);
            var isOwnedBySession = OwnerChainBelongsToSession(owner, root.Handle);
            var isNewUnownedPopup = owner == IntPtr.Zero &&
                                    processId == _rootProcessId &&
                                    !_processWindowsBeforeAttach.Contains(window) &&
                                    HasPopupStyle(window);

            if (!isOwnedBySession && !isNewUnownedPopup)
            {
                return true;
            }

            if (!NativeMethods.GetWindowRect(window, out var bounds) || bounds.Width <= 0 || bounds.Height <= 0)
            {
                return true;
            }

            newPopups.Add(new OwnedWindowCandidate(
                window,
                CaptureSnapshot(window),
                ToSurfaceBounds(bounds, rootClientOrigin)));
            return true;
        }, IntPtr.Zero);

        foreach (var popup in newPopups)
        {
            TryAttachOwnedWindow(popup.Handle, popup.Snapshot, popup.SurfaceBounds, createdDuringSession: true);
        }
    }

    internal void ResizeToHost()
    {
        if (_snapshot is not { } snapshot)
        {
            return;
        }

        if (!NativeMethods.IsWindow(snapshot.Handle))
        {
            Detach();
            return;
        }

        SetWindowPosition(
            snapshot.Handle,
            new NativeRect
            {
                Left = 0,
                Top = 0,
                Right = Math.Max(1, _host.ClientSize.Width),
                Bottom = Math.Max(1, _host.ClientSize.Height)
            },
            frameChanged: false,
            show: true,
            throwOnError: false);
        UpdateOwnedWindowPositions(snapshot.Handle);
    }

    internal void Focus()
    {
        if (_snapshot is not { } snapshot || !NativeMethods.IsWindow(snapshot.Handle))
        {
            return;
        }

        NativeMethods.ShowWindow(snapshot.Handle, NativeMethods.SwRestore);
        NativeMethods.SetForegroundWindow(snapshot.Handle);
    }

    internal void Detach()
    {
        if (_snapshot is not { } snapshot)
        {
            Current = null;
            ResetTracking();
            return;
        }

        // Restore the root first, then return each popup to its saved owner and
        // original desktop-relative position. Destroyed windows are skipped.
        _snapshot = null;
        Current = null;
        Restore(snapshot);
        RestoreOwnedWindows(snapshot.Handle);
        ResetTracking();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Detach();
        _host.Resize -= OnHostResize;
        _disposed = true;
    }

    private void OnHostResize(object? sender, EventArgs eventArgs) => ResizeToHost();

    private void TryAttachOwnedWindow(IntPtr window, WindowSnapshot snapshot, NativeRect surfaceBounds, bool createdDuringSession)
    {
        if (_ownedWindows.ContainsKey(window) || !NativeMethods.IsWindow(window))
        {
            return;
        }

        if (_snapshot is not { } root)
        {
            return;
        }

        var childStyle = MakeChildStyle(snapshot.Style);
        var childExtendedStyle = MakeChildExtendedStyle(snapshot.ExtendedStyle);
        try
        {
            SetParentChecked(window, root.Handle);
            SetWindowLongChecked(window, NativeMethods.GwlStyle, childStyle);
            SetWindowLongChecked(window, NativeMethods.GwlExStyle, childExtendedStyle);
            SetWindowPosition(window, surfaceBounds, frameChanged: true, show: true, bringToFront: true);
            NativeMethods.ShowWindow(window, NativeMethods.SwShow);

            _ownedWindows[window] = new OwnedWindowState(snapshot, childStyle, childExtendedStyle, surfaceBounds, createdDuringSession);
            _ownedWindowOrder.Add(window);
            _ignoredOwnedWindows.Remove(window);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            Restore(snapshot);
            _ignoredOwnedWindows.Add(window);
        }
    }

    private void UpdateOwnedWindowPositions(IntPtr rootWindow)
    {
        if (!NativeMethods.IsWindow(rootWindow))
        {
            return;
        }

        var rootClientOrigin = GetClientScreenOrigin(rootWindow);
        foreach (var handle in _ownedWindowOrder.ToArray())
        {
            if (!_ownedWindows.TryGetValue(handle, out var state) || !NativeMethods.IsWindow(handle))
            {
                continue;
            }

            // Respect windows hidden by the app; only reshow a popup when the app
            // itself makes it visible.
            if (!NativeMethods.IsWindowVisible(handle))
            {
                continue;
            }

            if (!NativeMethods.GetWindowRect(handle, out var screenBounds) || screenBounds.Width <= 0 || screenBounds.Height <= 0)
            {
                continue;
            }

            var desiredBounds = ToSurfaceBounds(screenBounds, rootClientOrigin);
            var currentStyle = unchecked((uint)NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlStyle).ToInt64());
            var needsReparent = NativeMethods.GetParent(handle) != rootWindow || (currentStyle & NativeMethods.WsChild) == 0;

            if (needsReparent)
            {
                try
                {
                    SetParentChecked(handle, rootWindow);
                    SetWindowLongChecked(handle, NativeMethods.GwlStyle, state.ChildStyle);
                    SetWindowLongChecked(handle, NativeMethods.GwlExStyle, state.ChildExtendedStyle);
                }
                catch (Win32Exception)
                {
                    continue;
                }
            }

            if (!SameBounds(desiredBounds, state.SurfaceBounds) || needsReparent)
            {
                if (SetWindowPosition(handle, desiredBounds, frameChanged: needsReparent, show: false, throwOnError: false, bringToFront: needsReparent))
                {
                    state.SurfaceBounds = desiredBounds;
                }
            }
        }
    }

    private void RemoveClosedOwnedWindows()
    {
        foreach (var handle in _ownedWindowOrder.ToArray())
        {
            if (NativeMethods.IsWindow(handle))
            {
                continue;
            }

            _ownedWindows.Remove(handle);
            _ignoredOwnedWindows.Remove(handle);
            _ownedWindowOrder.Remove(handle);
        }

        _ignoredOwnedWindows.RemoveWhere(window => !NativeMethods.IsWindow(window));
    }

    private bool OwnerChainBelongsToSession(IntPtr owner, IntPtr rootWindow)
    {
        var visited = new HashSet<IntPtr>();
        while (owner != IntPtr.Zero && visited.Add(owner))
        {
            if (owner == rootWindow || _ownedWindows.ContainsKey(owner))
            {
                return true;
            }

            owner = NativeMethods.GetWindow(owner, NativeMethods.GwOwner);
        }

        return false;
    }

    private void RestoreOwnedWindows(IntPtr restoredRootWindow)
    {
        NativePoint? restoredRootOrigin = NativeMethods.IsWindow(restoredRootWindow)
            ? GetClientScreenOrigin(restoredRootWindow)
            : null;

        for (var index = _ownedWindowOrder.Count - 1; index >= 0; index--)
        {
            var handle = _ownedWindowOrder[index];
            if (!_ownedWindows.TryGetValue(handle, out var state))
            {
                continue;
            }

            Restore(state.Original);
            if (state.CreatedDuringSession && restoredRootOrigin is { } origin && NativeMethods.IsWindow(handle))
            {
                SetWindowPosition(
                    handle,
                    ToScreenBounds(state.SurfaceBounds, origin),
                    frameChanged: true,
                    show: false,
                    throwOnError: false);
            }
        }

        _ownedWindows.Clear();
        _ownedWindowOrder.Clear();
    }

    private void ResetTracking()
    {
        _rootProcessId = 0;
        _ownedWindows.Clear();
        _ownedWindowOrder.Clear();
        _ignoredOwnedWindows.Clear();
        _processWindowsBeforeAttach.Clear();
    }

    private static List<OwnedWindowCandidate> CaptureOwnedPopups(IntPtr rootWindow, uint rootProcessId, NativePoint rootClientOrigin)
    {
        var candidates = new List<OwnedWindowCandidate>();
        NativeMethods.EnumWindows((window, _) =>
        {
            if (window == rootWindow || !NativeMethods.IsWindowVisible(window))
            {
                return true;
            }

            var owner = NativeMethods.GetWindow(window, NativeMethods.GwOwner);
            NativeMethods.GetWindowThreadProcessId(window, out var processId);
            var belongsByOwner = OwnerChainContains(owner, rootWindow);
            var belongsByProcess = processId == rootProcessId && HasPopupStyle(window);
            if ((!belongsByOwner && !belongsByProcess) ||
                !NativeMethods.GetWindowRect(window, out var bounds) ||
                bounds.Width <= 0 || bounds.Height <= 0)
            {
                return true;
            }

            candidates.Add(new OwnedWindowCandidate(
                window,
                CaptureSnapshot(window),
                ToSurfaceBounds(bounds, rootClientOrigin)));
            return true;
        }, IntPtr.Zero);

        return candidates;
    }

    private static HashSet<IntPtr> CaptureProcessWindows(uint processId)
    {
        var windows = new HashSet<IntPtr>();
        NativeMethods.EnumWindows((window, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(window, out var candidateProcessId);
            if (candidateProcessId == processId)
            {
                windows.Add(window);
            }

            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static bool OwnerChainContains(IntPtr owner, IntPtr target)
    {
        var visited = new HashSet<IntPtr>();
        while (owner != IntPtr.Zero && visited.Add(owner))
        {
            if (owner == target)
            {
                return true;
            }

            owner = NativeMethods.GetWindow(owner, NativeMethods.GwOwner);
        }

        return false;
    }

    private static bool HasPopupStyle(IntPtr window)
    {
        var style = unchecked((uint)NativeMethods.GetWindowLongPtr(window, NativeMethods.GwlStyle).ToInt64());
        return (style & NativeMethods.WsPopup) != 0;
    }

    private static NativePoint GetClientScreenOrigin(IntPtr window)
    {
        var origin = new NativePoint();
        if (NativeMethods.ClientToScreen(window, ref origin))
        {
            return origin;
        }

        return NativeMethods.GetWindowRect(window, out var bounds)
            ? new NativePoint { X = bounds.Left, Y = bounds.Top }
            : origin;
    }

    private static NativeRect ToSurfaceBounds(NativeRect screenBounds, NativePoint clientOrigin)
    {
        return new NativeRect
        {
            Left = screenBounds.Left - clientOrigin.X,
            Top = screenBounds.Top - clientOrigin.Y,
            Right = screenBounds.Right - clientOrigin.X,
            Bottom = screenBounds.Bottom - clientOrigin.Y
        };
    }

    private static NativeRect ToScreenBounds(NativeRect surfaceBounds, NativePoint clientOrigin)
    {
        return new NativeRect
        {
            Left = surfaceBounds.Left + clientOrigin.X,
            Top = surfaceBounds.Top + clientOrigin.Y,
            Right = surfaceBounds.Right + clientOrigin.X,
            Bottom = surfaceBounds.Bottom + clientOrigin.Y
        };
    }

    private static bool SameBounds(NativeRect left, NativeRect right)
    {
        return left.Left == right.Left && left.Top == right.Top &&
               left.Right == right.Right && left.Bottom == right.Bottom;
    }

    private static WindowSnapshot CaptureSnapshot(IntPtr window)
    {
        var style = NativeMethods.GetWindowLongPtr(window, NativeMethods.GwlStyle);
        var extendedStyle = NativeMethods.GetWindowLongPtr(window, NativeMethods.GwlExStyle);
        var bounds = NativeMethods.GetWindowRect(window, out var rectangle) ? rectangle : default;
        var placement = WindowPlacement.Create();
        var hasPlacement = NativeMethods.GetWindowPlacement(window, ref placement);

        return new WindowSnapshot(
            window,
            NativeMethods.GetParent(window),
            NativeMethods.GetWindow(window, NativeMethods.GwOwner),
            style,
            extendedStyle,
            bounds,
            placement,
            hasPlacement);
    }

    private static IntPtr MakeChildStyle(IntPtr originalStyle)
    {
        var style = unchecked((uint)originalStyle.ToInt64()) & ~(
            NativeMethods.WsPopup |
            NativeMethods.WsCaption |
            NativeMethods.WsThickFrame |
            NativeMethods.WsSysMenu |
            NativeMethods.WsMinimizeBox |
            NativeMethods.WsMaximizeBox |
            NativeMethods.WsBorder |
            NativeMethods.WsDialogFrame);
        style |= NativeMethods.WsChild | NativeMethods.WsVisible | NativeMethods.WsClipChildren | NativeMethods.WsClipSiblings;
        return new IntPtr(unchecked((int)style));
    }

    private static IntPtr MakeChildExtendedStyle(IntPtr originalExtendedStyle)
    {
        var style = unchecked((uint)originalExtendedStyle.ToInt64()) &
                    ~(NativeMethods.WsExAppWindow | NativeMethods.WsExTopmost);
        return new IntPtr(unchecked((int)style));
    }

    private bool SetWindowPosition(
        IntPtr window,
        NativeRect bounds,
        bool frameChanged,
        bool show,
        bool throwOnError = true,
        bool bringToFront = false)
    {
        var flags = NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder;
        if (!bringToFront)
        {
            flags |= NativeMethods.SwpNoZOrder;
        }
        if (frameChanged)
        {
            flags |= NativeMethods.SwpFrameChanged;
        }

        if (show)
        {
            flags |= NativeMethods.SwpShowWindow;
        }

        var success = NativeMethods.SetWindowPos(
            window,
            IntPtr.Zero,
            bounds.Left,
            bounds.Top,
            Math.Max(1, bounds.Width),
            Math.Max(1, bounds.Height),
            flags);
        if (!success && throwOnError)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return success;
    }

    private static void SetParentChecked(IntPtr child, IntPtr newParent)
    {
        Marshal.SetLastPInvokeError(0);
        var previousParent = NativeMethods.SetParent(child, newParent);
        var error = Marshal.GetLastPInvokeError();
        if (previousParent == IntPtr.Zero && error != 0)
        {
            throw new Win32Exception(error);
        }
    }

    private static void SetWindowLongChecked(IntPtr window, int index, IntPtr value)
    {
        Marshal.SetLastPInvokeError(0);
        var previousValue = NativeMethods.SetWindowLongPtr(window, index, value);
        var error = Marshal.GetLastPInvokeError();
        if (previousValue == IntPtr.Zero && error != 0)
        {
            throw new Win32Exception(error);
        }
    }

    private static void Restore(WindowSnapshot snapshot)
    {
        if (!NativeMethods.IsWindow(snapshot.Handle))
        {
            return;
        }

        try
        {
            SetParentChecked(snapshot.Handle, snapshot.Parent);
            SetWindowLongChecked(snapshot.Handle, NativeMethods.GwlStyle, snapshot.Style);
            SetWindowLongChecked(snapshot.Handle, NativeMethods.GwlExStyle, snapshot.ExtendedStyle);

            if (snapshot.Owner != IntPtr.Zero)
            {
                SetWindowLongChecked(snapshot.Handle, NativeMethods.GwlHwndParent, snapshot.Owner);
            }

            if (snapshot.HasPlacement)
            {
                var placement = snapshot.Placement;
                NativeMethods.SetWindowPlacement(snapshot.Handle, ref placement);
                NativeMethods.SetWindowPos(
                    snapshot.Handle,
                    IntPtr.Zero,
                    0,
                    0,
                    0,
                    0,
                    NativeMethods.SwpNoMove |
                    NativeMethods.SwpNoSize |
                    NativeMethods.SwpNoZOrder |
                    NativeMethods.SwpNoActivate |
                    NativeMethods.SwpFrameChanged |
                    NativeMethods.SwpNoOwnerZOrder);
            }
            else
            {
                NativeMethods.SetWindowPos(
                    snapshot.Handle,
                    IntPtr.Zero,
                    snapshot.Bounds.Left,
                    snapshot.Bounds.Top,
                    Math.Max(1, snapshot.Bounds.Width),
                    Math.Max(1, snapshot.Bounds.Height),
                    NativeMethods.SwpNoZOrder |
                    NativeMethods.SwpNoActivate |
                    NativeMethods.SwpFrameChanged |
                    NativeMethods.SwpNoOwnerZOrder);
            }
        }
        catch
        {
            // Restoration is best-effort if the target exits or changes integrity level mid-session.
        }
    }

    private sealed record WindowSnapshot(
        IntPtr Handle,
        IntPtr Parent,
        IntPtr Owner,
        IntPtr Style,
        IntPtr ExtendedStyle,
        NativeRect Bounds,
        WindowPlacement Placement,
        bool HasPlacement);

    private sealed record OwnedWindowCandidate(IntPtr Handle, WindowSnapshot Snapshot, NativeRect SurfaceBounds);

    private sealed class OwnedWindowState(
        WindowSnapshot original,
        IntPtr childStyle,
        IntPtr childExtendedStyle,
        NativeRect surfaceBounds,
        bool createdDuringSession)
    {
        internal WindowSnapshot Original { get; } = original;
        internal IntPtr ChildStyle { get; } = childStyle;
        internal IntPtr ChildExtendedStyle { get; } = childExtendedStyle;
        internal NativeRect SurfaceBounds { get; set; } = surfaceBounds;
        internal bool CreatedDuringSession { get; } = createdDuringSession;
    }
}
