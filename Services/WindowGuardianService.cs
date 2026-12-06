using FSRestore.Models;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace FSRestore.Services;

/// <summary>
/// Keeps target windows stretched to their monitor's work area whenever a
/// tracked game loses foreground or minimizes. Works for modern "fake
/// fullscreen" windows (no WS_MAXIMIZE) as well as true maximized ones.
///
/// Strategy: snapshot each target window's state every poll tick. When a game
/// stops being foreground, all targets that were fullscreen before are
/// force-restored to their monitor's work area via SetWindowPos — no reliance
/// on SW_MAXIMIZE, which fails on borderless/dxgi-flip windows and plays an
/// animation we don't want.
///
/// Repairs are only armed when the game was foreground recently and the user
/// has switched to something visible (not Win+D desktop), so Discord doesn't
/// pop up on launch and Win+D still shows an empty desktop.
/// </summary>
public sealed class WindowGuardianService : IDisposable
{
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200;
    private const uint SwpNoSendChanging = 0x0400;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint WineventOutofcontext = 0x0000;
    private const int ObjidWindow = 0;
    private const int GwOwner = 4;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExAppWindow = 0x00040000L;

    // How long after the game loses foreground we still treat a shrunken
    // window as "the game did this" rather than a deliberate user resize.
    // Keep it short — anything longer fights manual window resizing.
    private static readonly TimeSpan RecentGameGrace = TimeSpan.FromSeconds(5);

    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMinimizeStart = 0x0016;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint EventSystemSwitchEnd = 0x0015;
    private const uint EventSystemDesktopSwitch = 0x0020;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint EventObjectShow = 0x8002;
    private const uint EventObjectDestroy = 0x8001;

    // Fired by the shell only for user-initiated move/size drags — the most
    // reliable signal that the user, not a game, changed a window's geometry.
    private const uint EventSystemMoveSizeStart = 0x000A;
    private const uint EventSystemMoveSizeEnd = 0x000B;

    private readonly WinEventDelegate _eventProc;
    private readonly List<IntPtr> _hooks = [];
    private readonly DispatcherTimer _poll;
    private readonly DispatcherTimer _eventRepair;

    // Snapshot of which target windows covered their work area, captured
    // while the user is NOT gaming. Frozen for the whole game session and the
    // short grace period after it, so the repair restores exactly the windows
    // that were fullscreen before the game — never one the user keeps windowed.
    private readonly Dictionary<IntPtr, bool> _targetWasFullscreen = new();

    // The geometry captured before a game session begins. This deliberately
    // does not come from GetMonitorInfo during recovery: NVIDIA mode switches
    // can briefly make that API report the game's smaller desktop even after
    // Windows has brought the real desktop back.
    private readonly Dictionary<IntPtr, RECT> _targetRestoreRects = new();

    // Windows the user resized by hand — never auto-restored until they are
    // fullscreen again. Also the rect snapshot used to detect that drag.
    private readonly HashSet<IntPtr> _userResized = [];
    private readonly Dictionary<IntPtr, RECT> _lastRects = new();

    private HashSet<string> _gameProcesses = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _targetProcesses = new(StringComparer.OrdinalIgnoreCase);
    private bool _enabled;
    private RecoveryMethod _recoveryMethod = RecoveryMethod.Stable;
    private bool _gameWasForeground;
    private DateTime _lastGameForegroundUtc = DateTime.MinValue;
    private int _eventRepairAttempts;
    
    public string SelfProcessName { get; } = Process.GetCurrentProcess().ProcessName;

    public WindowGuardianService()
    {
        _eventProc = OnWinEvent;
        _poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _poll.Tick += (_, _) => PollTick();
        _eventRepair = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _eventRepair.Tick += (_, _) => EventRepairTick();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public void Configure(IEnumerable<string> gameProcesses, IEnumerable<string> targetProcesses, bool enabled, RecoveryMethod recoveryMethod)
    {
        _gameProcesses = gameProcesses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _targetProcesses = targetProcesses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _enabled = enabled && _targetProcesses.Count > 0;
        _recoveryMethod = recoveryMethod;

        if (_enabled)
        {
            EnsureHooks();
            _eventRepair.Stop();
            _gameWasForeground = AnyGameForeground();
            // Capture the desktop layout immediately. Without this, launching
            // a game during the first 400 ms after FSRestore starts could miss
            // the only correct pre-game geometry.
            if (!_gameWasForeground)
            {
                RefreshTargetStates(TargetWindows());
            }
            if (_recoveryMethod == RecoveryMethod.EventDriven)
            {
                _poll.Stop();
            }
            else
            {
                _poll.Start();
            }
        }
        else
        {
            RemoveHooks();
            _poll.Stop();
            _eventRepair.Stop();
            _targetWasFullscreen.Clear();
            _targetRestoreRects.Clear();
        }
    }

    // ---------- enumeration for the UI ----------

    public IReadOnlyList<OpenAppInfo> ListOpenApps()
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd))
            {
                return true;
            }

            var exStyle = GetWindowLong(hWnd, -20);
            var isTool = (exStyle & WsExToolWindow) != 0 && (exStyle & WsExAppWindow) == 0;
            if (isTool || GetWindow(hWnd, GwOwner) != IntPtr.Zero || GetWindowTextLength(hWnd) == 0)
            {
                return true;
            }

            GetWindowThreadProcessId(hWnd, out var pid);
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                var name = proc.ProcessName;
                if (!name.Equals(SelfProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    var title = GetWindowTitle(hWnd);
                    seen.TryAdd(name, string.IsNullOrWhiteSpace(title) ? name : title);
                }
            }
            catch
            {
                // Process lookup failed (permissions etc.) — fall back to the
                // window title so the app still shows up in the picker.
                var title = GetWindowTitle(hWnd);
                if (!string.IsNullOrWhiteSpace(title))
                {
                    var key = $"pid:{pid}";
                    seen.TryAdd(key, title);
                }
            }

            return true;
        }, IntPtr.Zero);

        // The picker needs to appear immediately. Reading MainModule,
        // FileVersionInfo and shell icons for every visible app can take
        // hundreds of milliseconds, so those details are resolved lazily
        // only after a process is actually added.
        return seen.Select(entry => new OpenAppInfo(entry.Key, null, entry.Value))
            .OrderBy(x => x.DisplayName)
            .ToList();
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        var len = GetWindowTextLength(hWnd);
        if (len == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(len + 1);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }


    // ---------- hooks ----------

    private void EnsureHooks()
    {
        if (_hooks.Count > 0)
        {
            return;
        }

        uint[][] ranges =
        [
            [EventSystemForeground, EventSystemForeground],
            [EventSystemMinimizeStart, EventSystemMinimizeEnd],
            [EventSystemSwitchEnd, EventSystemSwitchEnd],
            [EventSystemDesktopSwitch, EventSystemDesktopSwitch],
            [EventObjectShow, EventObjectShow],
            [EventObjectDestroy, EventObjectDestroy],
            [EventObjectLocationChange, EventObjectLocationChange],
            [EventSystemMoveSizeStart, EventSystemMoveSizeEnd],
        ];

        foreach (var range in ranges)
        {
            var hook = SetWinEventHook(range[0], range[1], IntPtr.Zero, _eventProc, 0, 0, WineventOutofcontext);
            if (hook != IntPtr.Zero)
            {
                _hooks.Add(hook);
            }
        }
    }

    private void RemoveHooks()
    {
        foreach (var hook in _hooks)
        {
            UnhookWinEvent(hook);
        }

        _hooks.Clear();
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hWnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (!_enabled)
        {
            return;
        }

        switch (eventType)
        {
            case EventSystemForeground:
                HandleForeground(hWnd);
                break;
            case EventSystemMoveSizeStart:
                // User grabbed a window. Latch it so nothing snaps it back
                // mid-drag, whatever the poll timer happens to catch.
                if (hWnd != IntPtr.Zero && IsProcess(hWnd, _targetProcesses))
                {
                    _userResized.Add(hWnd);
                }
                break;
            case EventSystemMoveSizeEnd:
                // Drag finished. If the user put it back to fullscreen, the
                // latch is cleared by the next status refresh; otherwise it
                // stays latched and we leave the window alone.
                break;
            case EventSystemMinimizeStart:
            case EventObjectDestroy:
                // A game can disappear without a conventional Alt+Tab (for
                // example through its own minimize command or a crash). The
                // foreground event normally follows, but arm the event-driven
                // mode here as well so it has a deterministic fallback.
                if (hWnd != IntPtr.Zero && IsProcess(hWnd, _gameProcesses))
                {
                    _lastGameForegroundUtc = DateTime.UtcNow;
                    ScheduleEventRepair(immediate: true);
                }
                break;
            case EventObjectLocationChange:
            case EventObjectShow:
            case EventSystemMinimizeEnd:
                if (hWnd != IntPtr.Zero && idObject == ObjidWindow && IsProcess(hWnd, _targetProcesses))
                {
                    // Refresh the layout snapshot only outside a game session.
                    // While a game is foreground, or during the grace period
                    // right after it, sizes are game-affected — don't record.
                    var gameNow = AnyGameForeground();
                    var recentGame = DateTime.UtcNow - _lastGameForegroundUtc < RecentGameGrace;
                    if (!gameNow && !recentGame)
                    {
                        UpdateTargetState(hWnd);
                    }

                    if (recentGame)
                    {
                        RequestRepairAfterGameEvent();
                    }
                }
                break;
            // MinimizeStart / DesktopSwitch / SwitchEnd are intentionally not
            // armed — Win+D must leave everything hidden, and the foreground
            // event covers the actual switch to a target app.
        }
    }

    private void HandleForeground(IntPtr hWnd)
    {
        var isGame = IsProcess(hWnd, _gameProcesses);

        if (isGame)
        {
            _lastGameForegroundUtc = DateTime.UtcNow;
        }
        else
        {
            // Left the game to something else — arm repair so every
            // previously-fullscreen target snaps back, even if focus went to
            // a non-target app (browser behind Telegram, etc.).
            var recentGame = DateTime.UtcNow - _lastGameForegroundUtc < RecentGameGrace;
            if (recentGame)
            {
                RequestRepairAfterGameEvent(immediate: true);
            }

            // Focus is on a real (non-game) window now — safe to re-read the
            // layout once the grace period has passed.
            if (!recentGame)
            {
                UpdateTargetState(hWnd);
            }
        }

        _gameWasForeground = isGame;
    }

    // ---------- polling ----------

    private void PollTick()
    {
        if (!_enabled || _recoveryMethod == RecoveryMethod.EventDriven)
        {
            return;
        }

        var gameNow = AnyGameForeground();
        if (gameNow)
        {
            _lastGameForegroundUtc = DateTime.UtcNow;
        }

        _gameWasForeground = gameNow;

        // Enumerating top-level windows and looking up their processes is the
        // expensive part of a tick. Take one snapshot and share it across the
        // three checks below instead of walking the desktop repeatedly.
        var targets = TargetWindows();

        // Only refresh the snapshot while the user is not gaming and the
        // grace period has passed — that is when window sizes reflect the
        // user's real intent. During a game session the snapshot is frozen.
        var recentGame = DateTime.UtcNow - _lastGameForegroundUtc < RecentGameGrace;
        if (!gameNow && !recentGame)
        {
            RefreshTargetStates(targets);
        }

        TrackUserResize(targets);

        RepairTargets(targets);
    }

    private void RequestRepairAfterGameEvent(bool immediate = false)
    {
        if (_recoveryMethod == RecoveryMethod.EventDriven)
        {
            ScheduleEventRepair(immediate);
        }
        else
        {
            ArmRepair();
        }
    }

    private void ScheduleEventRepair(bool immediate = false)
    {
        if (!_enabled || _recoveryMethod != RecoveryMethod.EventDriven)
        {
            return;
        }

        // A driver produces several location/display events during one mode
        // switch. Do not restart the delay for each event: that was making a
        // quick foreground change look like a 1–2 second wait.
        if (!_eventRepair.IsEnabled)
        {
            _eventRepairAttempts = 0;
            _eventRepair.Start();
        }

        if (immediate)
        {
            _poll.Dispatcher.BeginInvoke(DispatcherPriority.Send,
                new Action(RepairEventTargetsImmediately));
        }
    }

    private void RepairEventTargetsImmediately()
    {
        if (_enabled && _recoveryMethod == RecoveryMethod.EventDriven && !AnyGameForeground())
        {
            RepairTargets(TargetWindows());
        }
    }

    private void EventRepairTick()
    {
        if (!_enabled || _recoveryMethod != RecoveryMethod.EventDriven || AnyGameForeground())
        {
            _eventRepair.Stop();
            return;
        }

        RepairTargets(TargetWindows());

        // Bounded retries are only for the driver's asynchronous display-mode
        // transition. There is no timer while the desktop is idle.
        if (++_eventRepairAttempts >= 12
            || DateTime.UtcNow - _lastGameForegroundUtc >= RecentGameGrace)
        {
            _eventRepair.Stop();
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs args)
    {
        if (!_enabled || _recoveryMethod != RecoveryMethod.EventDriven
            || DateTime.UtcNow - _lastGameForegroundUtc >= RecentGameGrace)
        {
            return;
        }

        _poll.Dispatcher.BeginInvoke(DispatcherPriority.Send,
            new Action(() => ScheduleEventRepair(immediate: true)));
    }

    private void ArmRepair()
    {
        RepairTargets(TargetWindows());
    }

    // Records the user's own window layout, outside a game session. Some
    // Chromium-based apps (Opera GX included) can cover the work area without
    // carrying WS_MAXIMIZE, especially after a mode switch. Geometry is the
    // reliable fullscreen signal; a small window is never promoted.
    private void UpdateTargetState(IntPtr hWnd)
    {
        if (!IsProcess(hWnd, _targetProcesses) || IsIconic(hWnd))
        {
            return;
        }

        if (CoversWorkArea(hWnd))
        {
            _targetWasFullscreen[hWnd] = true;
            _userResized.Remove(hWnd);
            if (_recoveryMethod == RecoveryMethod.Snapshot)
            {
                RememberRestoreRect(hWnd);
            }
            return;
        }

        // Away from a game transition, a small restored window is an explicit
        // user choice, so drop it from the repair set.
        if (!IsZoomed(hWnd))
        {
            _targetWasFullscreen[hWnd] = false;
            if (_recoveryMethod == RecoveryMethod.Snapshot)
            {
                _targetRestoreRects.Remove(hWnd);
            }
        }
    }

    private void RefreshTargetStates(IReadOnlyList<IntPtr> current)
    {
        var dead = _targetWasFullscreen.Keys.Where(h => !current.Contains(h)).ToList();
        foreach (var h in dead)
        {
            _targetWasFullscreen.Remove(h);
            if (_recoveryMethod == RecoveryMethod.Snapshot)
            {
                _targetRestoreRects.Remove(h);
            }
            _userResized.Remove(h);
            _lastRects.Remove(h);
        }

        foreach (var h in current)
        {
            if (IsIconic(h))
            {
                continue;
            }

            if (CoversWorkArea(h))
            {
                _targetWasFullscreen[h] = true;
                _userResized.Remove(h);
                if (_recoveryMethod == RecoveryMethod.Snapshot)
                {
                    RememberRestoreRect(h);
                }
                continue;
            }

            // No game is active here, so a small window is a deliberate
            // windowed state. During a game session this routine is skipped,
            // preserving the fullscreen snapshot for repair.
            if (!IsZoomed(h))
            {
                _targetWasFullscreen[h] = false;
                if (_recoveryMethod == RecoveryMethod.Snapshot)
                {
                    _targetRestoreRects.Remove(h);
                }
            }
        }
    }

    /// <summary>
    /// Detects a genuine hand resize: the left mouse button is held AND the
    /// window under the cursor is the one whose rect changed. Checking the
    /// cursor is essential — alt-tabbing by clicking also holds the button
    /// while windows resize, and that must not be mistaken for a user resize.
    /// </summary>
    private void TrackUserResize(IReadOnlyList<IntPtr> targets)
    {
        if (!IsLeftMouseButtonDown())
        {
            foreach (var h in targets)
            {
                if (GetWindowRect(h, out var r))
                {
                    _lastRects[h] = r;
                }
            }
            return;
        }

        // The window the user is actually interacting with right now.
        GetCursorPos(out var pt);
        var underCursor = GetAncestor(WindowFromPoint(pt.X, pt.Y), GaRoot);

        foreach (var hWnd in targets)
        {
            if (!GetWindowRect(hWnd, out var r))
            {
                continue;
            }

            if (_lastRects.TryGetValue(hWnd, out var prev)
                && hWnd == underCursor
                && (prev.Left != r.Left || prev.Top != r.Top || prev.Right != r.Right || prev.Bottom != r.Bottom))
            {
                _userResized.Add(hWnd);
            }

            _lastRects[hWnd] = r;
        }
    }

    private bool SameProcess(IntPtr a, IntPtr b)
    {
        GetWindowThreadProcessId(a, out var pa);
        GetWindowThreadProcessId(b, out var pb);
        return pa == pb && pa != 0;
    }

    private void RepairTargets(IReadOnlyList<IntPtr> targets)
    {
        // While the left button is held the user is dragging or resizing a
        // window. Repairing now would fight the drag — the window would snap
        // back on every mouse move. Wait until the button is released.
        if (IsLeftMouseButtonDown())
        {
            return;
        }

        var desktopStateChecked = false;
        var gameTransitionActive = AnyGameForeground()
            || DateTime.UtcNow - _lastGameForegroundUtc < RecentGameGrace;
        var useSnapshot = _recoveryMethod == RecoveryMethod.Snapshot;

        foreach (var hWnd in targets)
        {
            if (!IsWindow(hWnd) || IsIconic(hWnd))
            {
                continue;
            }

            if (!GetWindowRect(hWnd, out var currentRect))
            {
                continue;
            }

            var restoreRect = default(RECT);
            var hasRestoreRect = useSnapshot && _targetRestoreRects.TryGetValue(hWnd, out restoreRect);
            var differsFromSavedLayout = hasRestoreRect && !RectsMatch(currentRect, restoreRect);

            // During a game transition a target may still cover the temporary
            // game-sized work area. Its pre-game rect is the authoritative
            // reference in that case; do not treat the temporary coverage as
            // proof that it was restored correctly.
            if (CoversWorkArea(hWnd) && (!useSnapshot || !gameTransitionActive || !differsFromSavedLayout))
            {
                _targetWasFullscreen[hWnd] = true;
                _userResized.Remove(hWnd);
                continue;
            }

            var wasFullscreen = _targetWasFullscreen.TryGetValue(hWnd, out var was) && was;
            wasFullscreen |= hasRestoreRect;
            // This is the exact damaged state produced by a resolution
            // switch: Windows still says "maximized", but the window no
            // longer covers the monitor. Recognize it even after FSRestore
            // was restarted and therefore has no earlier snapshot.
            if (useSnapshot && !wasFullscreen && IsZoomed(hWnd))
            {
                // A fresh launch can encounter an already damaged maximized
                // window. WINDOWPLACEMENT keeps the last normal desktop rect;
                // only accept it when it is materially larger than the current
                // one, so a normal maximized app is never promoted by chance.
                if (useSnapshot && TryGetLargerNormalRect(hWnd, currentRect, out var normalRect))
                {
                    restoreRect = normalRect;
                    hasRestoreRect = true;
                    wasFullscreen = true;
                    _targetRestoreRects[hWnd] = normalRect;
                }
                else if (!CoversWorkArea(hWnd))
                {
                    wasFullscreen = true;
                }

                if (wasFullscreen)
                {
                    _targetWasFullscreen[hWnd] = true;
                }
            }

            // A normal, windowed target is never touched unless it was seen
            // fullscreen before the game transition.
            if (!wasFullscreen)
            {
                continue;
            }

            // Outside the transition period, a small non-maximized window is
            // a manual restore. Directly after a game loses focus, however,
            // Chromium can clear WS_MAXIMIZE itself; keep the snapshot and
            // repair it unless user-resize tracking says otherwise.
            if (!IsZoomed(hWnd) && !gameTransitionActive)
            {
                _targetWasFullscreen[hWnd] = false;
                _userResized.Remove(hWnd);
                continue;
            }

            // Never touch a window the user resized by hand — detected precisely
            // by watching rect changes while the mouse button is held. It is
            // released automatically once the window is fullscreen again.
            if (_userResized.Contains(hWnd))
            {
                continue;
            }

            // Fix instantly via SetWindowPos — no SW_MAXIMIZE animation.
            // NOZORDER/NOACTIVATE keep the window in place and unfocused.
            // Win+D / "show desktop" minimizes every top-level window. This
            // scan is only necessary when a real repair is about to happen,
            // not on every 400 ms poll while all targets are already fine.
            if (!desktopStateChecked)
            {
                desktopStateChecked = true;
                if (AllTopLevelMinimized())
                {
                    return;
                }
            }

            // Prefer the exact pre-game geometry. It remains valid even while
            // the display driver is still reporting the game's temporary mode.
            // The monitor work area is only a fallback for targets observed
            // after the game had already started.
            var destination = useSnapshot && hasRestoreRect
                ? restoreRect
                : GetCurrentWorkArea(hWnd);
            if (destination is null)
            {
                continue;
            }

            var rect = destination.Value;
            SetWindowPos(
                hWnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                rect.Right - rect.Left,
                rect.Bottom - rect.Top,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpNoSendChanging);
        }
    }

    private void RememberRestoreRect(IntPtr hWnd)
    {
        if (GetWindowRect(hWnd, out var rect))
        {
            _targetRestoreRects[hWnd] = rect;
        }
    }

    private static bool RectsMatch(RECT first, RECT second)
    {
        const int tolerance = 12;
        return Math.Abs(first.Left - second.Left) <= tolerance
            && Math.Abs(first.Top - second.Top) <= tolerance
            && Math.Abs(first.Right - second.Right) <= tolerance
            && Math.Abs(first.Bottom - second.Bottom) <= tolerance;
    }

    private static bool TryGetLargerNormalRect(IntPtr hWnd, RECT current, out RECT normal)
    {
        normal = default;
        var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hWnd, ref placement))
        {
            return false;
        }

        normal = placement.rcNormalPosition;
        var currentWidth = Math.Max(1, current.Right - current.Left);
        var currentHeight = Math.Max(1, current.Bottom - current.Top);
        var normalWidth = normal.Right - normal.Left;
        var normalHeight = normal.Bottom - normal.Top;
        return normalWidth > currentWidth * 1.25 && normalHeight > currentHeight * 1.25;
    }

    private static RECT? GetCurrentWorkArea(IntPtr hWnd)
    {
        var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? info.rcWork : null;
    }

    /// <summary>
    /// True when every visible top-level window is minimized — i.e., the user
    /// pressed Win+D or otherwise asked for an empty desktop. We leave windows
    /// alone in that state; restoring them would defeat the point of Win+D.
    /// </summary>
    private static bool AllTopLevelMinimized()
    {
        var anyVisible = false;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || GetWindowTextLength(hWnd) == 0)
            {
                return true;
            }

            var exStyle = GetWindowLong(hWnd, -20);
            var isTool = (exStyle & WsExToolWindow) != 0 && (exStyle & WsExAppWindow) == 0;
            if (isTool || GetWindow(hWnd, GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            if (!IsIconic(hWnd))
            {
                anyVisible = true;
                return false;
            }

            return true;
        }, IntPtr.Zero);
        return !anyVisible;
    }

    private bool CoversWorkArea(IntPtr hWnd)
    {
        if (!GetWindowRect(hWnd, out var r))
        {
            return false;
        }

        var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        var workW = info.rcWork.Right - info.rcWork.Left;
        var workH = info.rcWork.Bottom - info.rcWork.Top;
        var monW = info.rcMonitor.Right - info.rcMonitor.Left;
        var monH = info.rcMonitor.Bottom - info.rcMonitor.Top;

        return (w >= workW - 4 && h >= workH - 4) || (w >= monW - 4 && h >= monH - 4);
    }

    private List<IntPtr> TargetWindows()
    {
        var result = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            if (IsWindowVisible(hWnd) && GetWindowTextLength(hWnd) > 0 && IsProcess(hWnd, _targetProcesses))
            {
                result.Add(hWnd);
            }

            return true;
        }, IntPtr.Zero);
        return result;
    }

    private bool AnyGameForeground() => IsProcess(GetForegroundWindow(), _gameProcesses);

    private bool IsProcess(IntPtr hWnd, HashSet<string> names)
    {
        if (hWnd == IntPtr.Zero || names.Count == 0)
        {
            return false;
        }

        GetWindowThreadProcessId(hWnd, out var pid);
        try
        {
            return names.Contains(Process.GetProcessById((int)pid).ProcessName);
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetProcessPath(string processName)
    {
        try
        {
            return Process.GetProcessesByName(processName).FirstOrDefault()?.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _poll.Stop();
        _eventRepair.Stop();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        RemoveHooks();
    }

    // ---------- interop ----------

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hWnd, int idObject, int idChild, uint eventThread, uint eventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    private const uint GaRoot = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private const int VkLButton = 0x01;

    // True while the user is holding the left mouse button — i.e. dragging
    // or resizing a window. We never reposition anything during that.
    private static bool IsLeftMouseButtonDown() => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    private static long GetWindowLong(IntPtr hWnd, int nIndex) => IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
