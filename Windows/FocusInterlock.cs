namespace TerkirdoComputer.Windows;

public enum FocusEvaluationStatus
{
    NotApplicable = 0,
    Focused = 1,
    Lost = 2,
    TargetClosed = 3,
    EmergencyStopped = 4,
    Cancelled = 5
}

internal readonly record struct FocusWin32Snapshot(
    bool TargetIsWindow,
    uint TargetOwnerPid,
    bool TargetIsIconic,
    IntPtr ForegroundHwnd,
    bool ForegroundIsIconic,
    uint ForegroundOwnerPid);

/// <summary>
/// 4-case PID-aware foreground focus &amp; window liveness/ABA interlock for execute_timeslices.
/// Supports global untargeted bypass, targeted liveness + ABA PID verification, app_post background bypass,
/// 5ms transient IntPtr.Zero modal focus-gap debounce, and allow_same_pid child/modal dialog acceptance.
/// </summary>
public static class FocusInterlock
{
    public const double NullForegroundDebounceMs = 5.0;

    /// <summary>
    /// Deterministic unit-test seam taking (targetHwnd, queryForeground) and returning a synthetic Win32 focus snapshot
    /// without touching or stealing live user desktop foreground focus.
    /// </summary>
    internal static Func<IntPtr, bool, FocusWin32Snapshot>? ProbeOverride;

    internal static FocusWin32Snapshot CaptureWin32Snapshot(IntPtr targetHwnd, bool includeForeground)
    {
        var overrideFn = Volatile.Read(ref ProbeOverride);
        if (overrideFn != null)
        {
            return overrideFn(targetHwnd, includeForeground);
        }

        if (targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(targetHwnd))
        {
            return new FocusWin32Snapshot(
                TargetIsWindow: false,
                TargetOwnerPid: 0,
                TargetIsIconic: false,
                ForegroundHwnd: IntPtr.Zero,
                ForegroundIsIconic: false,
                ForegroundOwnerPid: 0);
        }

        uint threadId = NativeMethods.GetWindowThreadProcessId(targetHwnd, out uint ownerPid);
        if (threadId == 0 || ownerPid == 0)
        {
            return new FocusWin32Snapshot(
                TargetIsWindow: false,
                TargetOwnerPid: 0,
                TargetIsIconic: false,
                ForegroundHwnd: IntPtr.Zero,
                ForegroundIsIconic: false,
                ForegroundOwnerPid: 0);
        }

        if (!includeForeground)
        {
            // Case 3 (app_post): strictly bypass GetForegroundWindow() and IsIconic()
            return new FocusWin32Snapshot(
                TargetIsWindow: true,
                TargetOwnerPid: ownerPid,
                TargetIsIconic: false,
                ForegroundHwnd: IntPtr.Zero,
                ForegroundIsIconic: false,
                ForegroundOwnerPid: 0);
        }

        bool targetIconic = NativeMethods.IsIconic(targetHwnd);
        if (targetIconic)
        {
            return new FocusWin32Snapshot(
                TargetIsWindow: true,
                TargetOwnerPid: ownerPid,
                TargetIsIconic: true,
                ForegroundHwnd: IntPtr.Zero,
                ForegroundIsIconic: false,
                ForegroundOwnerPid: 0);
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        bool fgIconic = false;
        uint fgOwnerPid = 0;
        if (fg != IntPtr.Zero)
        {
            fgIconic = NativeMethods.IsIconic(fg);
            if (!fgIconic)
            {
                if (fg == targetHwnd)
                {
                    fgOwnerPid = ownerPid;
                }
                else
                {
                    uint fgTid = NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
                    fgOwnerPid = fgTid != 0 ? pid : 0;
                }
            }
        }

        return new FocusWin32Snapshot(
            TargetIsWindow: true,
            TargetOwnerPid: ownerPid,
            TargetIsIconic: false,
            ForegroundHwnd: fg,
            ForegroundIsIconic: fgIconic,
            ForegroundOwnerPid: fgOwnerPid);
    }

    /// <summary>
    /// Evaluates the exact 4-case focus interlock contract:
    /// 1) Global mode (hasTarget == false): NotApplicable.
    /// 2) Targeted liveness &amp; ABA check: !IsWindow(targetHwnd) OR ownerPid == 0 || ownerPid != targetPid -> TargetClosed.
    /// 3) Targeted + app_post: bypass GetForegroundWindow() &amp; IsIconic -> Focused.
    /// 4) Targeted + hardware|global|stealth: IsIconic(targetHwnd) -> Lost; fg == 0 -> 5ms interruptible debounce once;
    ///    Focused iff fg != 0 &amp;&amp; !IsIconic(fg) &amp;&amp; (fg == targetHwnd || (allowSamePid &amp;&amp; ownerPid(fg) == targetPid)).
    /// </summary>
    public static FocusEvaluationStatus EvaluateFocusState(
        bool hasTarget,
        IntPtr targetHwnd,
        int targetPid,
        bool isAppPost,
        bool allowSamePid,
        CancellationToken cancellationToken = default,
        long? expectedReleaseEpoch = null,
        string operationName = "execute_timeslices")
    {
        // Case 1: Global untargeted mode
        if (!hasTarget)
        {
            return FocusEvaluationStatus.NotApplicable;
        }

        // Case 2: Targeted liveness & ABA PID check
        if (targetHwnd == IntPtr.Zero || targetPid <= 0)
        {
            return FocusEvaluationStatus.TargetClosed;
        }

        var snap = CaptureWin32Snapshot(targetHwnd, includeForeground: !isAppPost);
        if (!snap.TargetIsWindow || snap.TargetOwnerPid == 0 || snap.TargetOwnerPid != (uint)targetPid)
        {
            return FocusEvaluationStatus.TargetClosed;
        }

        // Case 3: Targeted + app_post bypasses GetForegroundWindow() and IsIconic()
        if (isAppPost)
        {
            return FocusEvaluationStatus.Focused;
        }

        // Case 4: Targeted + hardware | global | stealth
        if (snap.TargetIsIconic)
        {
            return FocusEvaluationStatus.Lost;
        }

        if (snap.ForegroundHwnd == IntPtr.Zero)
        {
            var waitOutcome = PrecisionTimer.WaitMsInterruptible(
                NullForegroundDebounceMs,
                cancellationToken,
                expectedReleaseEpoch,
                operationName);

            if (waitOutcome == TimerWaitOutcome.EmergencyStopped)
            {
                return FocusEvaluationStatus.EmergencyStopped;
            }
            if (waitOutcome == TimerWaitOutcome.Cancelled)
            {
                return FocusEvaluationStatus.Cancelled;
            }

            snap = CaptureWin32Snapshot(targetHwnd, includeForeground: true);
            if (!snap.TargetIsWindow || snap.TargetOwnerPid == 0 || snap.TargetOwnerPid != (uint)targetPid)
            {
                return FocusEvaluationStatus.TargetClosed;
            }
            if (snap.TargetIsIconic)
            {
                return FocusEvaluationStatus.Lost;
            }
        }

        IntPtr fg = snap.ForegroundHwnd;
        bool isFocused =
            fg != IntPtr.Zero &&
            !snap.ForegroundIsIconic &&
            (fg == targetHwnd || (allowSamePid && snap.ForegroundOwnerPid == (uint)targetPid));

        return isFocused ? FocusEvaluationStatus.Focused : FocusEvaluationStatus.Lost;
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref ProbeOverride, null);
    }
}
