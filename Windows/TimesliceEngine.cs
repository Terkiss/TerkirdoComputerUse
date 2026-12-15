using System.Diagnostics;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

public readonly record struct TimesliceInputAtom(
    bool IsMouseButton,
    int Vk,
    string MouseButton,
    string CanonicalToken)
{
    public bool Equals(TimesliceInputAtom other) =>
        IsMouseButton == other.IsMouseButton &&
        (IsMouseButton
            ? string.Equals(MouseButton, other.MouseButton, StringComparison.Ordinal)
            : Vk == other.Vk);

    public override int GetHashCode() =>
        IsMouseButton
            ? HashCode.Combine(true, StringComparer.Ordinal.GetHashCode(MouseButton))
            : HashCode.Combine(false, Vk);
}

public sealed class TimesliceExecutionRequest
{
    public string? App { get; init; }
    public int? Pid { get; init; }
    public bool HasTargetApp { get; init; }
    public IntPtr TargetHwnd { get; init; }
    public int TargetPid { get; init; }
    public Frame? WindowBounds { get; init; }
    public bool SnapshotClientOnly { get; init; }
    public string? Method { get; init; }
    public string? CoordinateSpace { get; init; }
    public double SliceMs { get; init; } = TimesliceEngine.DefaultSliceMs;
    public double? TapMs { get; init; }
    public double? TotalDeltaX { get; init; }
    public double? TotalDeltaY { get; init; }
    public string? FocusPolicy { get; init; }
    public int FocusTimeoutMs { get; init; } = TimesliceEngine.DefaultFocusTimeoutMs;
    public bool AllowSamePid { get; init; } = true;
    public bool EnsureFreshAfterFocus { get; init; }
    public int HandoffGraceMs { get; init; } = TimesliceEngine.DefaultHandoffGraceMs;
    public IReadOnlyList<string>? HandoffReleaseKeys { get; init; }
    public int? ExplicitImageWidth { get; init; }
    public int? ExplicitImageHeight { get; init; }
    public required IReadOnlyList<TimesliceStep> Slices { get; init; }
}

internal sealed record CompiledTimesliceStep(
    int Index,
    double DurationMs,
    double? ExplicitTapMs,
    TimesliceInputAtom[] Holds,
    TimesliceInputAtom[] EffectiveTaps,
    bool HasAbsolutePosition,
    double AbsX,
    double AbsY,
    int RelDeltaX,
    int RelDeltaY,
    int WheelDelta,
    int HWheelDelta);

internal sealed record CompiledTimeslicePlan(
    string EffectiveMethod,
    bool IsAppPost,
    bool IsStealth,
    string NormalizedCoordinateSpace,
    string NormalizedFocusPolicy,
    int FocusTimeoutMs,
    bool AllowSamePid,
    bool EnsureFreshAfterFocus,
    int HandoffGraceMs,
    HashSet<string> HandoffReleaseTokens,
    double PlannedDurationMs,
    double? BatchTapMs,
    CompiledTimesliceStep[] Steps,
    List<string> InitialWarnings);

/// <summary>
/// Universal Declarative Timeslice Engine (Tool #25 execute_timeslices / POST /api/actions/timeslices).
/// Executes 1..600 fixed/variable-cadence slices (8ms..1000ms, <= 30s batch cap) anchored to a monotonic QPC epoch,
/// with Set-Diff hold continuity, intra-slice tap pulses, zero-remainder SplitEvenly 3D deltas, 2D coordinate placement,
/// single-syscall atomic SendInput arrays, PID-aware FocusInterlock, post-ActionLock handoff grace, and Ctrl+F12 PanicBrake.
/// </summary>
public static class TimesliceEngine
{
    public const int MinSlices = 1;
    public const int MaxSlices = 600;
    public const double MinSliceMs = 8.0;
    public const double MaxSliceMs = 1000.0;
    public const double DefaultSliceMs = 33.3333;
    public const double MaxPlannedDurationMs = 30_000.0;
    public const double MinTapHeadroomMs = 2.5;
    public const double MaxTotalDeltaAbs = 600_000.0;
    public const int DefaultHandoffGraceMs = 100;
    public const int MaxHandoffGraceMs = 2000;
    public const int DefaultFocusTimeoutMs = 5000;
    public const int MinFocusTimeoutMs = 100;
    public const int MaxFocusTimeoutMs = 30_000;
    private const double PausePollIntervalMs = 16.0;

    /// <summary>
    /// Deterministic unit-test hook invoked on each hardware SendInput slice/tap batch: (sliceIndex, phase, inputs).
    /// </summary>
    internal static Action<int, string, NativeMethods.INPUT[]>? HardwareDispatchObserver;

    /// <summary>
    /// When true in unit tests, skips live Win32 SetForegroundWindow / SetCursorPos side effects.
    /// </summary>
    internal static bool SkipLiveWindowAndCursorSideEffectsForTests;

    /// <summary>
    /// Optional unit-test override for resolving (Hwnd, Pid, WindowBounds) without spawning external GUI processes.
    /// </summary>
    internal static Func<string?, int?, (IntPtr Hwnd, int Pid, Frame? WindowBounds)>? TargetResolutionOverride;

    /// <summary>
    /// Splits a batch-level relative delta across <paramref name="count"/> slices (1..600) with zero cumulative integer remainder.
    /// </summary>
    public static int[] SplitEvenly(double totalDelta, int count)
    {
        if (!double.IsFinite(totalDelta) || Math.Abs(totalDelta) > MaxTotalDeltaAbs)
        {
            throw new InvalidSliceBoundsException(
                $"total_delta ({totalDelta}) must be a finite number between -{MaxTotalDeltaAbs:0} and {MaxTotalDeltaAbs:0}.");
        }

        if (count < MinSlices || count > MaxSlices)
        {
            throw new InvalidSliceBoundsException(
                $"Slice count ({count}) must be between {MinSlices} and {MaxSlices}.");
        }

        int total = (int)Math.Round(totalDelta);
        var result = new int[count];
        int emitted = 0;

        for (int i = 1; i <= count; i++)
        {
            int target = (int)Math.Round((double)total * i / count);
            result[i - 1] = target - emitted;
            emitted = target;
        }

        return result;
    }

    /// <summary>
    /// Resolves a collision-free timeslice token:
    /// - lmb/rmb/mmb (mouse_left/mouse_right/mouse_middle/mouse1/mouse2/mouse3) -> mouse buttons
    /// - "left"/"right"/"up"/"down" -> strictly Arrow VKs (0x25..0x28), NEVER mouse buttons
    /// - lctrl/rctrl/lshift/rshift/lalt/ralt (+ left/right aliases) -> 0xA0..0xA5
    /// </summary>
    public static TimesliceInputAtom ParseTimesliceToken(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            throw new InvalidKeyTokenException("Input token in timeslice cannot be null or empty.");
        }

        string norm = rawToken.Trim().ToLowerInvariant();
        switch (norm)
        {
            case "lmb":
            case "mouse_left":
            case "mouse1":
                return new TimesliceInputAtom(true, 0, "left", "lmb");

            case "rmb":
            case "mouse_right":
            case "mouse2":
                return new TimesliceInputAtom(true, 0, "right", "rmb");

            case "mmb":
            case "mouse_middle":
            case "mouse3":
                return new TimesliceInputAtom(true, 0, "middle", "mmb");

            case "left":
                return new TimesliceInputAtom(false, 0x25, string.Empty, "left");

            case "up":
                return new TimesliceInputAtom(false, 0x26, string.Empty, "up");

            case "right":
                return new TimesliceInputAtom(false, 0x27, string.Empty, "right");

            case "down":
                return new TimesliceInputAtom(false, 0x28, string.Empty, "down");
        }

        if (norm.Contains('+') && norm != "+")
        {
            // Check if caller attempted a reserved panic chord like "ctrl+f12" so ReservedChordException takes precedence
            try
            {
                var (mods, mainVk) = InputInjector.ParseKeyChord(norm);
                InputInjector.EnsureChordNotReservedPanic(mods, mainVk, "tap");
            }
            catch (ReservedChordException)
            {
                throw;
            }
            catch
            {
                // Fall through to InvalidKeyTokenException
            }

            throw new InvalidKeyTokenException(
                $"Invalid timeslice token '{rawToken}'. Chord syntax with '+' is not supported in timeslice arrays; specify individual tokens separately (e.g. [\"lctrl\", \"w\"]).");
        }

        int vk;
        try
        {
            vk = InputInjector.GetVirtualKey(norm);
        }
        catch (ArgumentException)
        {
            throw new InvalidKeyTokenException(
                $"Unsupported timeslice input token '{rawToken}'. Use 'lmb'/'rmb'/'mmb' for mouse buttons and valid key names for keyboard inputs.");
        }

        return new TimesliceInputAtom(false, vk, string.Empty, CanonicalizeVkToken(vk));
    }

    internal static string CanonicalizeVkToken(int vk) =>
        vk switch
        {
            0x10 => "shift",
            0x11 => "ctrl",
            0x12 => "alt",
            0x5B => "lwin",
            0x5C => "rwin",
            0x5D => "apps",
            0xA0 => "lshift",
            0xA1 => "rshift",
            0xA2 => "lctrl",
            0xA3 => "rctrl",
            0xA4 => "lalt",
            0xA5 => "ralt",
            0x25 => "left",
            0x26 => "up",
            0x27 => "right",
            0x28 => "down",
            0x20 => "space",
            0x0D => "return",
            0x09 => "tab",
            0x1B => "escape",
            0x08 => "backspace",
            0x2E => "delete",
            0x2D => "insert",
            0x24 => "home",
            0x23 => "end",
            0x21 => "pageup",
            0x22 => "pagedown",
            >= '0' and <= '9' => ((char)vk).ToString().ToLowerInvariant(),
            >= 'A' and <= 'Z' => ((char)vk).ToString().ToLowerInvariant(),
            >= 0x70 and <= 0x87 => $"f{vk - 0x70 + 1}",
            >= 0x60 and <= 0x69 => $"kp_{vk - 0x60}",
            _ => ActiveInputTracker.FormatVkName(vk).ToLowerInvariant()
        };

    /// <summary>
    /// Validates all bounds, pointer exclusions, mode constraints, tokens, and synthetic Ctrl+F12 chord exclusions
    /// upfront with ZERO Win32 syscalls before any execution or app resolution side effects occur.
    /// </summary>
    internal static CompiledTimeslicePlan ValidateAndCompile(TimesliceExecutionRequest req)
    {
        if (req.Slices == null || req.Slices.Count < MinSlices || req.Slices.Count > MaxSlices)
        {
            throw new InvalidSliceBoundsException(
                $"slices must contain between {MinSlices} and {MaxSlices} items.");
        }

        if (!double.IsFinite(req.SliceMs) || req.SliceMs < MinSliceMs || req.SliceMs > MaxSliceMs)
        {
            throw new InvalidSliceBoundsException(
                $"slice_ms ({req.SliceMs}) must be between {MinSliceMs:0.0} and {MaxSliceMs:0.0} ms.");
        }

        if (req.HandoffGraceMs < 0 || req.HandoffGraceMs > MaxHandoffGraceMs)
        {
            throw new InvalidSliceBoundsException(
                $"handoff_grace_ms ({req.HandoffGraceMs}) must be between 0 and {MaxHandoffGraceMs} ms.");
        }

        if (req.FocusTimeoutMs < MinFocusTimeoutMs || req.FocusTimeoutMs > MaxFocusTimeoutMs)
        {
            throw new InvalidSliceBoundsException(
                $"focus_timeout_ms ({req.FocusTimeoutMs}) must be between {MinFocusTimeoutMs} and {MaxFocusTimeoutMs} ms.");
        }

        string rawMethod = string.IsNullOrWhiteSpace(req.Method) ? "hardware" : req.Method.Trim().ToLowerInvariant();
        if (rawMethod is not ("hardware" or "global" or "stealth" or "app_post" or "auto"))
        {
            throw new UnsupportedWithModeException(
                $"Invalid method '{req.Method}'. Supported options are: hardware, global, stealth, app_post, auto.");
        }

        bool hasTotalDelta = req.TotalDeltaX.HasValue || req.TotalDeltaY.HasValue;
        bool hasAnySliceRelative = false;
        for (int i = 0; i < req.Slices.Count; i++)
        {
            var s = req.Slices[i];
            if (s != null && (s.DeltaX.HasValue || s.DeltaY.HasValue))
            {
                hasAnySliceRelative = true;
                break;
            }
        }

        string effectiveMethod;
        if (rawMethod == "auto")
        {
            if (!req.HasTargetApp || hasTotalDelta || hasAnySliceRelative ||
                InputInjector.TestEnvFlagEnabled("OPEN_COMPUTER_USE_ALLOW_GLOBAL_POINTER_FALLBACKS"))
            {
                effectiveMethod = "hardware";
            }
            else
            {
                effectiveMethod = "app_post";
            }
        }
        else
        {
            effectiveMethod = rawMethod;
        }

        bool isAppPost = effectiveMethod == "app_post";
        bool isStealth = effectiveMethod == "stealth";

        if ((isAppPost || isStealth) && !req.HasTargetApp)
        {
            throw new UnsupportedWithModeException(
                $"execute_timeslices with method '{effectiveMethod}' requires a target application ('app' or 'pid').");
        }

        string normSpace;
        if (string.IsNullOrWhiteSpace(req.CoordinateSpace))
        {
            normSpace = req.HasTargetApp ? "client" : "screen";
        }
        else
        {
            if (!CoordinateTransform.TryNormalizeCoordinateSpace(req.CoordinateSpace, out normSpace))
            {
                throw new CoordinateTransformException(
                    ProblemDetails.CoordinateOutOfRange(
                        $"Invalid coordinate_space '{req.CoordinateSpace}'.",
                        hint: "Use one of the allowed coordinate_space values.",
                        allowed: CoordinateTransform.ValidCoordinateSpaces));
            }
            if (!req.HasTargetApp && normSpace is "client" or "window")
            {
                throw new UnsupportedWithModeException(
                    $"coordinate_space '{normSpace}' requires a target application ('app' or 'pid').");
            }
        }

        string normFocusPolicy = string.IsNullOrWhiteSpace(req.FocusPolicy)
            ? "abort"
            : req.FocusPolicy.Trim().ToLowerInvariant();
        if (normFocusPolicy is not ("abort" or "pause_and_resume"))
        {
            throw new InvalidSliceBoundsException(
                $"Invalid focus_policy '{req.FocusPolicy}'. Supported options are: abort, pause_and_resume.");
        }

        if (isAppPost && (hasTotalDelta || hasAnySliceRelative))
        {
            throw new UnsupportedWithModeException(
                "Relative 3D mouse movement (delta_x, delta_y, total_delta_x, total_delta_y) is not supported with method 'app_post'.");
        }

        int sliceCount = req.Slices.Count;
        int[]? splitDx = null;
        int[]? splitDy = null;
        if (hasTotalDelta)
        {
            double tdx = req.TotalDeltaX ?? 0.0;
            double tdy = req.TotalDeltaY ?? 0.0;
            splitDx = SplitEvenly(tdx, sliceCount);
            splitDy = SplitEvenly(tdy, sliceCount);
        }

        var releaseTokenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (req.HandoffReleaseKeys != null)
        {
            for (int i = 0; i < req.HandoffReleaseKeys.Count; i++)
            {
                var atom = ParseTimesliceToken(req.HandoffReleaseKeys[i]);
                releaseTokenSet.Add(atom.CanonicalToken);
            }
        }

        var warnings = new List<string>();
        var compiledSteps = new CompiledTimesliceStep[sliceCount];
        double plannedDurationMs = 0.0;

        if (req.TapMs.HasValue && !double.IsFinite(req.TapMs.Value))
        {
            throw new InvalidSliceBoundsException("tap_ms must be a finite number.");
        }

        for (int i = 0; i < sliceCount; i++)
        {
            var raw = req.Slices[i] ?? throw new InvalidSliceBoundsException($"slices[{i}] cannot be null.");

            double durMs = raw.DurationMs ?? req.SliceMs;
            if (!double.IsFinite(durMs) || durMs < MinSliceMs || durMs > MaxSliceMs)
            {
                throw new InvalidSliceBoundsException(
                    $"slices[{i}].duration_ms ({durMs}) must be between {MinSliceMs:0.0} and {MaxSliceMs:0.0} ms.");
            }
            plannedDurationMs += durMs;

            double? explicitTap = raw.TapMs ?? req.TapMs;
            if (explicitTap.HasValue)
            {
                double tm = explicitTap.Value;
                if (!double.IsFinite(tm))
                {
                    throw new InvalidSliceBoundsException($"slices[{i}].tap_ms must be a finite number.");
                }

                double maxTapAllowed = durMs - MinTapHeadroomMs;
                bool validTap = isAppPost
                    ? (tm == 0.0 || (tm >= 1.0 && tm <= maxTapAllowed))
                    : (tm >= 1.0 && tm <= maxTapAllowed);
                if (!validTap)
                {
                    throw new InvalidSliceBoundsException(
                        $"slices[{i}].tap_ms ({tm}) must be between 1.0 and {maxTapAllowed:0.###} ms (duration_ms - 2.5ms).");
                }
            }

            bool hasX = raw.X.HasValue;
            bool hasY = raw.Y.HasValue;
            if (hasX != hasY)
            {
                throw new ConflictingPointerFieldsException(
                    $"slices[{i}] specifies only one of 'x' or 'y'; both 'x' and 'y' are required for 2D positioning.");
            }

            bool hasAbs = hasX && hasY;
            bool hasSliceRel = raw.DeltaX.HasValue || raw.DeltaY.HasValue;

            if (hasAbs && hasSliceRel)
            {
                throw new ConflictingPointerFieldsException(
                    $"slices[{i}] cannot combine 2D coordinates (x, y) with relative motion (delta_x, delta_y) in the same slice.");
            }

            if (hasTotalDelta && (hasAbs || hasSliceRel))
            {
                throw new ConflictingPointerFieldsException(
                    $"Batch-level total_delta_x/total_delta_y cannot be combined with per-slice delta_x/delta_y or (x, y) at slices[{i}].");
            }

            double absX = 0.0;
            double absY = 0.0;
            if (hasAbs)
            {
                absX = raw.X!.Value;
                absY = raw.Y!.Value;
                if (!double.IsFinite(absX) || !double.IsFinite(absY))
                {
                    throw new InvalidSliceBoundsException($"slices[{i}] x and y must be finite numbers.");
                }

                if (normSpace is "normalized" or "vlm1000")
                {
                    double maxBound = normSpace == "vlm1000" ? 1000.0 : 1.0;
                    if (absX < 0.0 || absX > maxBound || absY < 0.0 || absY > maxBound)
                    {
                        throw new CoordinateTransformException(
                            ProblemDetails.CoordinateOutOfRange(
                                $"slices[{i}] coordinate ({absX}, {absY}) is out of range for coordinate_space='{normSpace}' (expected [0, {maxBound}]).",
                                hint: $"Provide x and y within [0, {maxBound}]."));
                    }
                }
            }

            int relDx = 0;
            int relDy = 0;
            if (hasTotalDelta)
            {
                relDx = splitDx![i];
                relDy = splitDy![i];
            }
            else if (hasSliceRel)
            {
                double dxRaw = raw.DeltaX ?? 0.0;
                double dyRaw = raw.DeltaY ?? 0.0;
                if (!double.IsFinite(dxRaw) || !double.IsFinite(dyRaw) ||
                    Math.Abs(dxRaw) > MaxTotalDeltaAbs || Math.Abs(dyRaw) > MaxTotalDeltaAbs)
                {
                    throw new InvalidSliceBoundsException($"slices[{i}] delta_x and delta_y must be finite numbers within [-600000, 600000].");
                }
                relDx = (int)Math.Round(dxRaw);
                relDy = (int)Math.Round(dyRaw);
            }

            int wheelDelta = 0;
            if (raw.WheelDelta.HasValue)
            {
                if (!double.IsFinite(raw.WheelDelta.Value) || Math.Abs(raw.WheelDelta.Value) > 120_000.0)
                {
                    throw new InvalidSliceBoundsException($"slices[{i}].wheel_delta must be a finite number.");
                }
                wheelDelta = (int)Math.Round(raw.WheelDelta.Value);
            }

            int hwheelDelta = 0;
            if (raw.HWheelDelta.HasValue)
            {
                if (!double.IsFinite(raw.HWheelDelta.Value) || Math.Abs(raw.HWheelDelta.Value) > 120_000.0)
                {
                    throw new InvalidSliceBoundsException($"slices[{i}].hwheel_delta must be a finite number.");
                }
                hwheelDelta = (int)Math.Round(raw.HWheelDelta.Value);
            }

            var holdList = new List<TimesliceInputAtom>();
            var holdSet = new HashSet<TimesliceInputAtom>();
            if (raw.Hold != null)
            {
                for (int h = 0; h < raw.Hold.Count; h++)
                {
                    var atom = ParseTimesliceToken(raw.Hold[h]);
                    if (holdSet.Add(atom))
                    {
                        holdList.Add(atom);
                    }
                }
            }

            var effectiveTapList = new List<TimesliceInputAtom>();
            var tapSeen = new HashSet<TimesliceInputAtom>();
            if (raw.Tap != null)
            {
                for (int t = 0; t < raw.Tap.Count; t++)
                {
                    var atom = ParseTimesliceToken(raw.Tap[t]);
                    if (holdSet.Contains(atom))
                    {
                        string warnTag = $"tap_suppressed_by_hold:{atom.CanonicalToken}@{i}";
                        if (!warnings.Contains(warnTag))
                        {
                            warnings.Add(warnTag);
                        }
                        continue;
                    }

                    if (tapSeen.Add(atom))
                    {
                        effectiveTapList.Add(atom);
                    }
                }
            }

            // Upfront Reserved Panic Chord check per slice (hold ∪ tap, plus cross-check with ActiveInputTracker on Slice 0)
            var candidateVks = new List<int>(holdList.Count + effectiveTapList.Count);
            for (int h = 0; h < holdList.Count; h++)
            {
                if (!holdList[h].IsMouseButton)
                {
                    candidateVks.Add(holdList[h].Vk);
                }
            }
            for (int t = 0; t < effectiveTapList.Count; t++)
            {
                if (!effectiveTapList[t].IsMouseButton)
                {
                    candidateVks.Add(effectiveTapList[t].Vk);
                }
            }

            if (candidateVks.Count > 0)
            {
                PanicBrake.EnsureNotReservedPanicChord(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidateVks));
            }

            compiledSteps[i] = new CompiledTimesliceStep(
                Index: i,
                DurationMs: durMs,
                ExplicitTapMs: explicitTap,
                Holds: [.. holdList],
                EffectiveTaps: [.. effectiveTapList],
                HasAbsolutePosition: hasAbs,
                AbsX: absX,
                AbsY: absY,
                RelDeltaX: relDx,
                RelDeltaY: relDy,
                WheelDelta: wheelDelta,
                HWheelDelta: hwheelDelta);
        }

        if (plannedDurationMs > MaxPlannedDurationMs + 1e-6)
        {
            throw new InvalidSliceBoundsException(
                $"Planned batch duration ({plannedDurationMs:0.###} ms) exceeds maximum of {MaxPlannedDurationMs:0.0} ms.");
        }

        return new CompiledTimeslicePlan(
            EffectiveMethod: effectiveMethod,
            IsAppPost: isAppPost,
            IsStealth: isStealth,
            NormalizedCoordinateSpace: normSpace,
            NormalizedFocusPolicy: normFocusPolicy,
            FocusTimeoutMs: req.FocusTimeoutMs,
            AllowSamePid: req.AllowSamePid,
            EnsureFreshAfterFocus: req.EnsureFreshAfterFocus,
            HandoffGraceMs: req.HandoffGraceMs,
            HandoffReleaseTokens: releaseTokenSet,
            PlannedDurationMs: Math.Round(plannedDurationMs, 3),
            BatchTapMs: req.TapMs,
            Steps: compiledSteps,
            InitialWarnings: warnings);
    }

    public static TimesliceBatchResult Execute(
        TimesliceExecutionRequest req,
        CancellationToken cancellationToken = default)
    {
        var plan = ValidateAndCompile(req);
        return ExecuteCompiled(req, plan, cancellationToken);
    }

    internal static TimesliceBatchResult ExecuteCompiled(
        TimesliceExecutionRequest req,
        CompiledTimeslicePlan plan,
        CancellationToken cancellationToken = default)
    {
        using var opScope = PanicBrake.EnterOperation("execute_timeslices");

        // Auto-rearm or fail fast with 0 syscalls if Ctrl+F12 is physically held on entry
        try
        {
            PanicBrake.EnsureArmedOnActionEntry("execute_timeslices");
        }
        catch (EmergencyStoppedException ex)
        {
            _ = ActiveInputTracker.ReleaseAll();
            return new TimesliceBatchResult
            {
                Ok = false,
                Status = "emergency_stopped",
                CompletedSlices = 0,
                TotalSlices = plan.Steps.Length,
                ResumeFromSlice = 0,
                PlannedDurationMs = plan.PlannedDurationMs,
                ElapsedMs = 0.0,
                MaxDriftMs = 0.0,
                Method = plan.EffectiveMethod,
                CoordinateSpace = plan.NormalizedCoordinateSpace,
                FocusPauseCount = 0,
                FocusPausedMs = 0.0,
                HandoffState = "released",
                RetainedInputs = [],
                HandoffGraceMs = plan.HandoffGraceMs,
                FreshFrameAcquired = null,
                Warnings = [.. plan.InitialWarnings],
                Error = ex.Message
            };
        }

        bool isHardware = !plan.IsAppPost;
        IntPtr rootHwnd = req.TargetHwnd;
        int targetPid = req.TargetPid;
        var warnings = new List<string>(plan.InitialWarnings);
        bool? freshFrameAcquired = null;

        bool anySliceHasAbs = false;
        for (int i = 0; i < plan.Steps.Length; i++)
        {
            if (plan.Steps[i].HasAbsolutePosition)
            {
                anySliceHasAbs = true;
                break;
            }
        }

        bool usesTransformCoordSpace = plan.NormalizedCoordinateSpace is "image" or "normalized" or "vlm1000";
        bool useFallbackBoundsOnly = SkipLiveWindowAndCursorSideEffectsForTests || FocusInterlock.ProbeOverride != null;

        // Fail-closed pre-syscall coordinate validation BEFORE any FocusWindowIfNeeded, SetCursorPos, or OS input
        if (anySliceHasAbs && usesTransformCoordSpace)
        {
            for (int i = 0; i < plan.Steps.Length; i++)
            {
                var stepCheck = plan.Steps[i];
                if (!stepCheck.HasAbsolutePosition)
                {
                    continue;
                }

                _ = InputInjector.ResolvePointToScreen(
                    stepCheck.AbsX,
                    stepCheck.AbsY,
                    plan.NormalizedCoordinateSpace,
                    rootHwnd,
                    targetPid,
                    req.WindowBounds,
                    req.SnapshotClientOnly,
                    req.ExplicitImageWidth,
                    req.ExplicitImageHeight,
                    useFallbackBoundsOnly);
            }
        }

        bool hasSavedCursor = false;
        NativeMethods.POINT savedCursor = default;
        IntPtr savedForeground = IntPtr.Zero;

        if (plan.IsStealth && !SkipLiveWindowAndCursorSideEffectsForTests)
        {
            hasSavedCursor = NativeMethods.GetCursorPos(out savedCursor);
            savedForeground = NativeMethods.GetForegroundWindow();
        }

        // Initial target window focus / fresh-frame gate (when targeting a foreground window)
        if (req.HasTargetApp && !plan.IsAppPost)
        {
            // Verify target liveness & ABA before attempting foreground activation
            var preLiveness = FocusInterlock.EvaluateFocusState(
                hasTarget: true,
                targetHwnd: rootHwnd,
                targetPid: targetPid,
                isAppPost: true,
                allowSamePid: plan.AllowSamePid,
                cancellationToken: cancellationToken);

            if (preLiveness == FocusEvaluationStatus.TargetClosed)
            {
                _ = ActiveInputTracker.ReleaseSubset();
                return new TimesliceBatchResult
                {
                    Ok = false,
                    Status = "target_closed",
                    CompletedSlices = 0,
                    TotalSlices = plan.Steps.Length,
                    ResumeFromSlice = 0,
                    PlannedDurationMs = plan.PlannedDurationMs,
                    ElapsedMs = 0.0,
                    MaxDriftMs = 0.0,
                    Method = plan.EffectiveMethod,
                    CoordinateSpace = plan.NormalizedCoordinateSpace,
                    FocusPauseCount = 0,
                    FocusPausedMs = 0.0,
                    HandoffState = "released",
                    RetainedInputs = [],
                    HandoffGraceMs = plan.HandoffGraceMs,
                    FreshFrameAcquired = null,
                    Warnings = warnings,
                    Error = "Target window closed or PID changed before slice 0."
                };
            }

            if (plan.EnsureFreshAfterFocus)
            {
                var preFocusState = WindowManager.CapturePreFocusState(rootHwnd);
                if (!SkipLiveWindowAndCursorSideEffectsForTests && FocusInterlock.ProbeOverride == null)
                {
                    InputInjector.FocusWindowIfNeeded(rootHwnd, settleMs: 0.0);
                }
                freshFrameAcquired = WindowManager.CompleteEnsureFreshAfterFocus(in preFocusState);
            }
            else if (!SkipLiveWindowAndCursorSideEffectsForTests && FocusInterlock.ProbeOverride == null)
            {
                InputInjector.FocusWindowIfNeeded(rootHwnd, settleMs: 4.0);
            }
        }
        else if (req.HasTargetApp && plan.IsAppPost && plan.EnsureFreshAfterFocus)
        {
            freshFrameAcquired = WindowManager.EnsureFreshFrameForObservation(rootHwnd, null);
        }

        // Resolve initial coordinate origin if any slice uses 2D (x, y) in window/client/screen space
        double originX = 0.0;
        double originY = 0.0;
        if (anySliceHasAbs && !usesTransformCoordSpace)
        {
            if (!TryResolveOriginForSliceSafe(
                    plan.NormalizedCoordinateSpace,
                    rootHwnd,
                    targetPid,
                    plan.IsAppPost,
                    req.WindowBounds,
                    out originX,
                    out originY,
                    out string? initOriginStatus,
                    out string? initOriginErr))
            {
                _ = ActiveInputTracker.ReleaseSubset();
                return new TimesliceBatchResult
                {
                    Ok = false,
                    Status = initOriginStatus!,
                    CompletedSlices = 0,
                    TotalSlices = plan.Steps.Length,
                    ResumeFromSlice = 0,
                    PlannedDurationMs = plan.PlannedDurationMs,
                    ElapsedMs = 0.0,
                    MaxDriftMs = 0.0,
                    Method = plan.EffectiveMethod,
                    CoordinateSpace = plan.NormalizedCoordinateSpace,
                    FocusPauseCount = 0,
                    FocusPausedMs = 0.0,
                    HandoffState = "released",
                    RetainedInputs = [],
                    HandoffGraceMs = plan.HandoffGraceMs,
                    FreshFrameAcquired = freshFrameAcquired,
                    Warnings = warnings,
                    Error = initOriginErr
                };
            }
        }

        IntPtr bgKeyboardTarget = IntPtr.Zero;
        if (plan.IsAppPost && rootHwnd != IntPtr.Zero)
        {
            bgKeyboardTarget = ActiveInputTracker.PostMessageOverride != null
                ? rootHwnd
                : NativeMethods.FindInputTargetHwnd(rootHwnd);
            if (bgKeyboardTarget == IntPtr.Zero)
            {
                bgKeyboardTarget = rootHwnd;
            }
            if (ActiveInputTracker.PostMessageOverride == null)
            {
                NativeMethods.SpoofWindowActivation(rootHwnd, bgKeyboardTarget);
            }
        }

        // Claim compatible post-ActionLock handoff (0 syscalls if scope matches & within grace; releases if mismatched)
        bool handoffClaimed = ActiveInputTracker.TryClaimHandoff(
            isHardware,
            isHardware ? IntPtr.Zero : rootHwnd,
            req.HasTargetApp ? targetPid : 0,
            plan.PlannedDurationMs,
            out HashSet<string> claimedCanonicalTokens);

        var activeSet = new Dictionary<string, TimesliceInputAtom>(StringComparer.OrdinalIgnoreCase);
        if (handoffClaimed)
        {
            foreach (string tok in claimedCanonicalTokens)
            {
                try
                {
                    var atom = ParseTimesliceToken(tok);
                    activeSet[atom.CanonicalToken] = atom;
                }
                catch
                {
                }
            }
        }

        // Re-check Slice 0 candidate DOWN VKs against any newly claimed/held keys
        if (plan.Steps.Length > 0)
        {
            VerifySlicePanicExclusion(plan.Steps[0], activeSet.Values);
        }

        int holdSafetyTtlMs = Math.Clamp((int)Math.Ceiling(plan.PlannedDurationMs) + 5000, 2000, ActiveInputTracker.AbsoluteMaxHoldMs);
        long activeReleaseEpoch = ActiveInputTracker.ReleaseEpoch;
        double ticksPerMs = Stopwatch.Frequency / 1000.0;
        long batchStartQpc = Stopwatch.GetTimestamp();
        long epochTicks = batchStartQpc;

        int completedSlices = 0;
        int focusPauseCount = 0;
        double totalFocusPausedMs = 0.0;
        double maxDriftMs = 0.0;
        double cumPlannedMs = 0.0;
        string status = "completed";
        string? errorDetail = null;
        string handoffState = "none";
        var retainedInputs = new List<string>();
        bool completedCleanly = false;

        int lastCursorScreenX = 0;
        int lastCursorScreenY = 0;
        if (!SkipLiveWindowAndCursorSideEffectsForTests && NativeMethods.GetCursorPos(out var initCur))
        {
            lastCursorScreenX = initCur.X;
            lastCursorScreenY = initCur.Y;
        }

        try
        {
            for (int i = 0; i < plan.Steps.Length; i++)
            {
                var step = plan.Steps[i];

                // 1. Wait until t_start(i) anchored to monotonic QPC epoch
                long sliceStartTargetTicks = epochTicks + (long)Math.Round(cumPlannedMs * ticksPerMs);
                var startWait = PrecisionTimer.WaitUntilTimestampInterruptible(
                    sliceStartTargetTicks,
                    cancellationToken,
                    activeReleaseEpoch,
                    "execute_timeslices");

                if (startWait != TimerWaitOutcome.Completed)
                {
                    ApplyWaitInterruption(startWait, out status, out errorDetail);
                    break;
                }

                // Enforce runtime 30_000ms total ActionLock residency wall-clock cap
                double wallElapsedBeforeSliceMs = (Stopwatch.GetTimestamp() - batchStartQpc) / ticksPerMs;
                if (wallElapsedBeforeSliceMs > MaxPlannedDurationMs + 250.0 && focusPauseCount > 0)
                {
                    if (!warnings.Contains("focus_timeout_clamped"))
                    {
                        warnings.Add("focus_timeout_clamped");
                    }
                    status = "focus_timeout";
                    errorDetail = "Total execution + focus pause time reached the 30000ms ActionLock residency cap.";
                    break;
                }

                // 2. Evaluate 4-case PID-aware FocusInterlock prior to Slice i injection
                var focusState = FocusInterlock.EvaluateFocusState(
                    hasTarget: req.HasTargetApp,
                    targetHwnd: rootHwnd,
                    targetPid: targetPid,
                    isAppPost: plan.IsAppPost,
                    allowSamePid: plan.AllowSamePid,
                    cancellationToken: cancellationToken,
                    expectedReleaseEpoch: activeReleaseEpoch,
                    operationName: "execute_timeslices");

                if (focusState == FocusEvaluationStatus.EmergencyStopped)
                {
                    status = "emergency_stopped";
                    errorDetail = "Emergency stop (Ctrl+F12) triggered during focus check.";
                    break;
                }

                if (focusState == FocusEvaluationStatus.Cancelled)
                {
                    status = "cancelled";
                    errorDetail = "Timeslice execution cancelled.";
                    break;
                }

                if (focusState == FocusEvaluationStatus.TargetClosed)
                {
                    _ = ActiveInputTracker.ReleaseSubset();
                    activeSet.Clear();
                    status = "target_closed";
                    errorDetail = $"Target window closed or owner PID changed prior to slice {i}.";
                    break;
                }

                if (focusState == FocusEvaluationStatus.Lost)
                {
                    // Immediately release all Timeslice-owned holds on external focus loss
                    _ = ActiveInputTracker.ReleaseSubset();
                    activeSet.Clear();

                    if (plan.NormalizedFocusPolicy == "abort")
                    {
                        status = "focus_lost";
                        errorDetail = $"Target window lost foreground focus at slice {i}.";
                        break;
                    }

                    // focus_policy == "pause_and_resume": poll every 16ms within clamped budget
                    long pauseStartQpc = Stopwatch.GetTimestamp();
                    double elapsedWallAtPauseMs = (pauseStartQpc - batchStartQpc) / ticksPerMs;
                    double remainingWallBudgetMs = Math.Max(0.0, MaxPlannedDurationMs - elapsedWallAtPauseMs);
                    double remainingFocusBudgetMs = Math.Max(0.0, plan.FocusTimeoutMs - totalFocusPausedMs);
                    double effectivePauseBudgetMs = Math.Min(remainingFocusBudgetMs, remainingWallBudgetMs);

                    if (remainingWallBudgetMs + 0.5 < remainingFocusBudgetMs && !warnings.Contains("focus_timeout_clamped"))
                    {
                        warnings.Add("focus_timeout_clamped");
                    }

                    focusPauseCount++;
                    bool focusRegained = false;

                    while (true)
                    {
                        double pausedSoFarMs = (Stopwatch.GetTimestamp() - pauseStartQpc) / ticksPerMs;
                        double remPauseMs = effectivePauseBudgetMs - pausedSoFarMs;
                        if (remPauseMs <= 0.0)
                        {
                            totalFocusPausedMs += pausedSoFarMs;
                            status = "focus_timeout";
                            errorDetail = $"Target window did not regain focus within {Math.Round(effectivePauseBudgetMs, 1)}ms at slice {i}.";
                            break;
                        }

                        var pollWait = PrecisionTimer.WaitMsInterruptible(
                            Math.Min(PausePollIntervalMs, remPauseMs),
                            cancellationToken,
                            activeReleaseEpoch,
                            "execute_timeslices");

                        if (pollWait != TimerWaitOutcome.Completed)
                        {
                            totalFocusPausedMs += (Stopwatch.GetTimestamp() - pauseStartQpc) / ticksPerMs;
                            ApplyWaitInterruption(pollWait, out status, out errorDetail);
                            break;
                        }

                        var polledFocus = FocusInterlock.EvaluateFocusState(
                            hasTarget: true,
                            targetHwnd: rootHwnd,
                            targetPid: targetPid,
                            isAppPost: false,
                            allowSamePid: plan.AllowSamePid,
                            cancellationToken: cancellationToken,
                            expectedReleaseEpoch: activeReleaseEpoch,
                            operationName: "execute_timeslices");

                        if (polledFocus == FocusEvaluationStatus.EmergencyStopped)
                        {
                            totalFocusPausedMs += (Stopwatch.GetTimestamp() - pauseStartQpc) / ticksPerMs;
                            status = "emergency_stopped";
                            errorDetail = "Emergency stop (Ctrl+F12) triggered while paused waiting for focus.";
                            break;
                        }

                        if (polledFocus == FocusEvaluationStatus.Cancelled)
                        {
                            totalFocusPausedMs += (Stopwatch.GetTimestamp() - pauseStartQpc) / ticksPerMs;
                            status = "cancelled";
                            errorDetail = "Timeslice execution cancelled while paused waiting for focus.";
                            break;
                        }

                        if (polledFocus == FocusEvaluationStatus.TargetClosed)
                        {
                            totalFocusPausedMs += (Stopwatch.GetTimestamp() - pauseStartQpc) / ticksPerMs;
                            status = "target_closed";
                            errorDetail = $"Target window closed or owner PID changed while paused at slice {i}.";
                            break;
                        }

                        if (polledFocus == FocusEvaluationStatus.Focused)
                        {
                            long resumeBeforeFreshQpc = Stopwatch.GetTimestamp();
                            totalFocusPausedMs += (resumeBeforeFreshQpc - pauseStartQpc) / ticksPerMs;

                            if (plan.EnsureFreshAfterFocus)
                            {
                                var regainPre = new WindowManager.PreFocusSnapshot(
                                    Hwnd: rootHwnd,
                                    WasAlreadyForeground: false,
                                    HasDxgiBaseline: WindowManager.TrySampleMonitorBaseline(rootHwnd, out string monKey, out long preGen),
                                    MonitorKey: monKey,
                                    PreFocusSurfaceGen: preGen);
                                freshFrameAcquired = WindowManager.CompleteEnsureFreshAfterFocus(in regainPre);
                            }

                            long resumeDoneQpc = Stopwatch.GetTimestamp();
                            // Shift QPC epoch forward by total paused + fresh-frame ticks so subsequent slices never burst
                            epochTicks += (resumeDoneQpc - pauseStartQpc);
                            ActiveInputTracker.RefreshHoldDeadlines(holdSafetyTtlMs);
                            if (anySliceHasAbs && !usesTransformCoordSpace)
                            {
                                if (!TryResolveOriginForSliceSafe(
                                        plan.NormalizedCoordinateSpace,
                                        rootHwnd,
                                        targetPid,
                                        plan.IsAppPost,
                                        req.WindowBounds,
                                        out originX,
                                        out originY,
                                        out string? regainOriginStatus,
                                        out string? regainOriginErr))
                                {
                                    status = regainOriginStatus!;
                                    errorDetail = regainOriginErr;
                                    break;
                                }
                            }
                            focusRegained = true;
                            break;
                        }
                    }

                    if (!focusRegained)
                    {
                        break;
                    }
                }

                // 3. Measure slice start drift relative to (shifted) QPC epoch
                double actualSliceStartMs = (Stopwatch.GetTimestamp() - epochTicks) / ticksPerMs;
                double absDrift = Math.Abs(actualSliceStartMs - cumPlannedMs);
                if (absDrift > maxDriftMs)
                {
                    maxDriftMs = absDrift;
                }

                // 4. Compute Set-Diff transitions: releases = activeSet \ desired, newHolds = desired \ activeSet
                VerifySlicePanicExclusion(step, activeSet.Values);

                var desiredMap = new Dictionary<string, TimesliceInputAtom>(step.Holds.Length, StringComparer.OrdinalIgnoreCase);
                for (int h = 0; h < step.Holds.Length; h++)
                {
                    var atom = step.Holds[h];
                    desiredMap[atom.CanonicalToken] = atom;
                }

                var toRelease = new List<TimesliceInputAtom>();
                foreach (var kv in activeSet)
                {
                    if (!desiredMap.ContainsKey(kv.Key))
                    {
                        toRelease.Add(kv.Value);
                    }
                }

                var toPressHold = new List<TimesliceInputAtom>();
                for (int h = 0; h < step.Holds.Length; h++)
                {
                    var atom = step.Holds[h];
                    if (!activeSet.ContainsKey(atom.CanonicalToken))
                    {
                        toPressHold.Add(atom);
                    }
                }

                int sliceScreenX = lastCursorScreenX;
                int sliceScreenY = lastCursorScreenY;
                if (step.HasAbsolutePosition)
                {
                    if (usesTransformCoordSpace)
                    {
                        var resolvedSlicePt = InputInjector.ResolvePointToScreen(
                            step.AbsX,
                            step.AbsY,
                            plan.NormalizedCoordinateSpace,
                            rootHwnd,
                            targetPid,
                            req.WindowBounds,
                            req.SnapshotClientOnly,
                            req.ExplicitImageWidth,
                            req.ExplicitImageHeight,
                            useFallbackBoundsOnly);
                        sliceScreenX = resolvedSlicePt.ScreenX;
                        sliceScreenY = resolvedSlicePt.ScreenY;
                    }
                    else
                    {
                        if (req.HasTargetApp && plan.NormalizedCoordinateSpace != "screen")
                        {
                            if (!TryResolveOriginForSliceSafe(
                                    plan.NormalizedCoordinateSpace,
                                    rootHwnd,
                                    targetPid,
                                    plan.IsAppPost,
                                    req.WindowBounds,
                                    out originX,
                                    out originY,
                                    out string? sliceOriginStatus,
                                    out string? sliceOriginErr))
                            {
                                _ = ActiveInputTracker.ReleaseSubset();
                                activeSet.Clear();
                                status = sliceOriginStatus!;
                                errorDetail = sliceOriginErr;
                                break;
                            }
                        }

                        sliceScreenX = (int)Math.Round(originX + step.AbsX);
                        sliceScreenY = (int)Math.Round(originY + step.AbsY);
                    }

                    lastCursorScreenX = sliceScreenX;
                    lastCursorScreenY = sliceScreenY;
                }

                // 5. Pre-dispatch PanicBrake check + atomic Slice Start injection under ReleaseDispatchGate
                if (PanicBrake.PollAndTripIfPressed("execute_timeslices"))
                {
                    status = "emergency_stopped";
                    errorDetail = $"Emergency stop (Ctrl+F12) triggered prior to slice {i} dispatch.";
                    break;
                }

                if (isHardware)
                {
                    DispatchHardwareSliceStart(
                        step,
                        toRelease,
                        toPressHold,
                        sliceScreenX,
                        sliceScreenY,
                        holdSafetyTtlMs);
                }
                else
                {
                    DispatchBackgroundSliceStart(
                        rootHwnd,
                        bgKeyboardTarget,
                        step,
                        toRelease,
                        toPressHold,
                        sliceScreenX,
                        sliceScreenY,
                        holdSafetyTtlMs);
                }

                // Update activeSet to reflect desired holds
                for (int r = 0; r < toRelease.Count; r++)
                {
                    activeSet.Remove(toRelease[r].CanonicalToken);
                }
                for (int p = 0; p < toPressHold.Count; p++)
                {
                    activeSet[toPressHold[p].CanonicalToken] = toPressHold[p];
                }

                // 6. Intra-slice tap pulse completion at t_tap_up(i)
                if (step.EffectiveTaps.Length > 0)
                {
                    if (isHardware)
                    {
                        double tapMs = step.ExplicitTapMs
                                       ?? Math.Min(Math.Min(16.0, step.DurationMs * 0.5), step.DurationMs - MinTapHeadroomMs);
                        tapMs = Math.Clamp(tapMs, 1.0, Math.Max(1.0, step.DurationMs - MinTapHeadroomMs));

                        long tapUpTicks = epochTicks + (long)Math.Round((cumPlannedMs + tapMs) * ticksPerMs);
                        var tapWait = PrecisionTimer.WaitUntilTimestampInterruptible(
                            tapUpTicks,
                            cancellationToken,
                            activeReleaseEpoch,
                            "execute_timeslices");

                        if (tapWait != TimerWaitOutcome.Completed)
                        {
                            ApplyWaitInterruption(tapWait, out status, out errorDetail);
                            break;
                        }

                        if (PanicBrake.PollAndTripIfPressed("execute_timeslices"))
                        {
                            status = "emergency_stopped";
                            errorDetail = $"Emergency stop (Ctrl+F12) triggered prior to slice {i} tap-up.";
                            break;
                        }

                        DispatchHardwareTapUp(step, sliceScreenX, sliceScreenY);
                    }
                    else
                    {
                        double bgTapMs = step.ExplicitTapMs ?? 0.0;
                        if (bgTapMs > 0.0)
                        {
                            long bgTapUpTicks = epochTicks + (long)Math.Round((cumPlannedMs + bgTapMs) * ticksPerMs);
                            var bgWait = PrecisionTimer.WaitUntilTimestampInterruptible(
                                bgTapUpTicks,
                                cancellationToken,
                                activeReleaseEpoch,
                                "execute_timeslices");

                            if (bgWait != TimerWaitOutcome.Completed)
                            {
                                ApplyWaitInterruption(bgWait, out status, out errorDetail);
                                break;
                            }
                        }

                        if (PanicBrake.PollAndTripIfPressed("execute_timeslices"))
                        {
                            status = "emergency_stopped";
                            errorDetail = $"Emergency stop (Ctrl+F12) triggered prior to slice {i} background tap-up.";
                            break;
                        }

                        DispatchBackgroundTapUp(rootHwnd, bgKeyboardTarget, step, sliceScreenX, sliceScreenY);
                    }
                }

                // 7. Wait until t_end(i)
                long sliceEndTicks = epochTicks + (long)Math.Round((cumPlannedMs + step.DurationMs) * ticksPerMs);
                var endWait = PrecisionTimer.WaitUntilTimestampInterruptible(
                    sliceEndTicks,
                    cancellationToken,
                    activeReleaseEpoch,
                    "execute_timeslices");

                if (endWait != TimerWaitOutcome.Completed)
                {
                    ApplyWaitInterruption(endWait, out status, out errorDetail);
                    break;
                }

                completedSlices++;
                cumPlannedMs += step.DurationMs;
            }

            // Post-loop handoff & release state resolution when status == "completed"
            if (status == "completed")
            {
                bool hadActiveAtEnd = activeSet.Count > 0;
                if (!hadActiveAtEnd)
                {
                    handoffState = handoffClaimed ? "claimed_and_released" : "none";
                }
                else if (plan.HandoffGraceMs <= 0)
                {
                    _ = ActiveInputTracker.ReleaseSubset();
                    activeSet.Clear();
                    handoffState = handoffClaimed ? "claimed_and_released" : "released";
                }
                else
                {
                    if (plan.HandoffReleaseTokens.Count > 0)
                    {
                        var immediateReleaseSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string tok in activeSet.Keys)
                        {
                            if (plan.HandoffReleaseTokens.Contains(tok))
                            {
                                immediateReleaseSet.Add(tok);
                            }
                        }

                        if (immediateReleaseSet.Count > 0)
                        {
                            _ = ActiveInputTracker.ReleaseSubset(immediateReleaseSet);
                            foreach (string tok in immediateReleaseSet)
                            {
                                activeSet.Remove(tok);
                            }
                        }
                    }

                    if (activeSet.Count == 0)
                    {
                        handoffState = handoffClaimed ? "claimed_and_released" : "released";
                    }
                    else
                    {
                        var orderedRetained = activeSet.Keys.ToList();
                        bool armed = ActiveInputTracker.ArmHandoff(
                            isHardware,
                            isHardware ? IntPtr.Zero : rootHwnd,
                            req.HasTargetApp ? targetPid : 0,
                            plan.HandoffGraceMs,
                            orderedRetained,
                            activeReleaseEpoch);

                        if (armed)
                        {
                            retainedInputs.AddRange(orderedRetained);
                            handoffState = handoffClaimed ? "claimed_and_retained" : "retained";
                        }
                        else
                        {
                            // Concurrent ReleaseAll or PanicBrake occurred right as batch ended
                            if (PanicBrake.IsTripped)
                            {
                                status = "emergency_stopped";
                                errorDetail = "Emergency stop (Ctrl+F12) triggered during handoff arming.";
                                handoffState = "released";
                            }
                            else
                            {
                                _ = ActiveInputTracker.ReleaseSubset();
                                handoffState = handoffClaimed ? "claimed_and_released" : "released";
                            }
                        }
                    }
                }
            }

            completedCleanly = true;
        }
        finally
        {
            // Two-phase finally safety drain:
            // - On emergency_stopped / PanicBrake: run Phase 2 full ActiveInputTracker.ReleaseAll() (0 stuck keys/taps/modifiers).
            // - On any other non-completed interrupt OR unexpected exception: run ReleaseSubset() cleaning all Timeslice holds + any in-flight taps
            //   while preserving Manual holds.
            if (status == "emergency_stopped" || PanicBrake.IsTripped)
            {
                if (status == "completed")
                {
                    status = "emergency_stopped";
                    errorDetail ??= "Emergency stop (Ctrl+F12) triggered.";
                }
                retainedInputs.Clear();
                handoffState = "released";
                _ = ActiveInputTracker.ReleaseAll();
            }
            else if (status != "completed" || !completedCleanly)
            {
                retainedInputs.Clear();
                handoffState = "released";
                _ = ActiveInputTracker.ReleaseSubset();
            }

            if (plan.IsStealth && retainedInputs.Count == 0 && !SkipLiveWindowAndCursorSideEffectsForTests)
            {
                if (hasSavedCursor)
                {
                    try { NativeMethods.SetCursorPos(savedCursor.X, savedCursor.Y); } catch { }
                }
                InputInjector.RestoreWindowIfNeeded(savedForeground, rootHwnd);
            }
        }

        double totalElapsedMs = Math.Round((Stopwatch.GetTimestamp() - batchStartQpc) / ticksPerMs, 3);
        bool isOk = status == "completed";

        return new TimesliceBatchResult
        {
            Ok = isOk,
            Status = status,
            CompletedSlices = completedSlices,
            TotalSlices = plan.Steps.Length,
            ResumeFromSlice = completedSlices,
            PlannedDurationMs = plan.PlannedDurationMs,
            ElapsedMs = totalElapsedMs,
            MaxDriftMs = Math.Round(maxDriftMs, 3),
            Method = plan.EffectiveMethod,
            CoordinateSpace = plan.NormalizedCoordinateSpace,
            FocusPauseCount = focusPauseCount,
            FocusPausedMs = Math.Round(totalFocusPausedMs, 3),
            HandoffState = isOk ? handoffState : "released",
            RetainedInputs = isOk ? retainedInputs : [],
            HandoffGraceMs = plan.HandoffGraceMs,
            FreshFrameAcquired = freshFrameAcquired,
            Warnings = warnings,
            Error = isOk ? null : errorDetail
        };
    }

    private static void DispatchHardwareSliceStart(
        CompiledTimesliceStep step,
        List<TimesliceInputAtom> toRelease,
        List<TimesliceInputAtom> toPressHold,
        int screenX,
        int screenY,
        int holdSafetyTtlMs)
    {
        lock (ActiveInputTracker.ReleaseDispatchGate)
        {
            var inputs = new List<NativeMethods.INPUT>(
                toRelease.Count + toPressHold.Count + step.EffectiveTaps.Length + 4);

            var (normX, normY, absMoveFlags) = InputInjector.NormalizeScreenPointForSendInput(screenX, screenY);
            uint absButtonFlags = absMoveFlags & ~NativeMethods.MOUSEEVENTF_MOVE;

            bool hasAnyMouseDownOrTap = false;
            for (int i = 0; i < toPressHold.Count && !hasAnyMouseDownOrTap; i++)
            {
                if (toPressHold[i].IsMouseButton) hasAnyMouseDownOrTap = true;
            }
            for (int i = 0; i < step.EffectiveTaps.Length && !hasAnyMouseDownOrTap; i++)
            {
                if (step.EffectiveTaps[i].IsMouseButton) hasAnyMouseDownOrTap = true;
            }

            bool placeAbsMoveBeforeDowns = step.HasAbsolutePosition && hasAnyMouseDownOrTap;

            // 1. Releases (non-modifiers first, modifiers last; skip if owned by Manual hold)
            foreach (var rel in toRelease.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 1 : 0))
            {
                if (rel.IsMouseButton)
                {
                    if (ActiveInputTracker.IsManualMouseButtonHeld(true, IntPtr.Zero, rel.MouseButton))
                    {
                        continue;
                    }
                    _ = ActiveInputTracker.UnregisterMouseButtonAndResolveTarget(true, IntPtr.Zero, IntPtr.Zero, rel.MouseButton, timesliceOnly: true);
                    inputs.Add(ActiveInputTracker.BuildHardwareMouseUpInput(rel.MouseButton, screenX, screenY));
                }
                else
                {
                    if (ActiveInputTracker.IsManualKeyHeld(true, IntPtr.Zero, rel.Vk))
                    {
                        continue;
                    }
                    _ = ActiveInputTracker.UnregisterKeyAndResolveTarget(true, IntPtr.Zero, IntPtr.Zero, rel.Vk, timesliceOnly: true);
                    inputs.Add(ActiveInputTracker.BuildHardwareKeyUpInput(rel.Vk));
                }
            }

            // 2a. When slice has BOTH 2D (x, y) AND mouse button down/tap: emit abs_move BEFORE downs so click lands at (x, y)
            if (placeAbsMoveBeforeDowns)
            {
                if (!SkipLiveWindowAndCursorSideEffectsForTests && ActiveInputTracker.SendInputOverride == null)
                {
                    NativeMethods.SetCursorPos(screenX, screenY);
                }

                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    u = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dx = normX,
                            dy = normY,
                            mouseData = 0,
                            dwFlags = absMoveFlags
                        }
                    }
                });
            }

            // 3. New hold downs (modifiers first, non-modifiers after)
            foreach (var hold in toPressHold.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 0 : 1))
            {
                if (hold.IsMouseButton)
                {
                    if (!ActiveInputTracker.IsManualMouseButtonHeld(true, IntPtr.Zero, hold.MouseButton))
                    {
                        var (downFlag, _) = InputInjector.GetHardwareButtonFlags(hold.MouseButton);
                        inputs.Add(BuildMouseButtonDownInput(downFlag, step.HasAbsolutePosition, normX, normY, absButtonFlags));
                        ActiveInputTracker.RegisterHardwareMouseButton(
                            hold.MouseButton,
                            screenX,
                            screenY,
                            holdSafetyTtlMs,
                            InputHoldOwner.Timeslice,
                            hold.CanonicalToken);
                    }
                }
                else
                {
                    if (!ActiveInputTracker.IsManualKeyHeld(true, IntPtr.Zero, hold.Vk))
                    {
                        inputs.Add(InputInjector.BuildScanCodeKeyInput(hold.Vk, keyUp: false));
                        ActiveInputTracker.RegisterHardwareKey(
                            hold.Vk,
                            holdSafetyTtlMs,
                            ActiveInputTracker.FormatVkName(hold.Vk),
                            InputHoldOwner.Timeslice,
                            hold.CanonicalToken);
                    }
                }
            }

            // 4. Tap downs (registered as Timeslice entries while in-flight so mid-pulse panic/abort releases them cleanly)
            foreach (var tap in step.EffectiveTaps.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 0 : 1))
            {
                if (tap.IsMouseButton)
                {
                    var (downFlag, _) = InputInjector.GetHardwareButtonFlags(tap.MouseButton);
                    inputs.Add(BuildMouseButtonDownInput(downFlag, step.HasAbsolutePosition, normX, normY, absButtonFlags));
                    ActiveInputTracker.RegisterHardwareMouseButton(
                        tap.MouseButton,
                        screenX,
                        screenY,
                        holdSafetyTtlMs,
                        InputHoldOwner.Timeslice,
                        tap.CanonicalToken);
                }
                else
                {
                    inputs.Add(InputInjector.BuildScanCodeKeyInput(tap.Vk, keyUp: false));
                    ActiveInputTracker.RegisterHardwareKey(
                        tap.Vk,
                        holdSafetyTtlMs,
                        ActiveInputTracker.FormatVkName(tap.Vk),
                        InputHoldOwner.Timeslice,
                        tap.CanonicalToken);
                }
            }

            // 5. Wheel & HWheel
            if (step.WheelDelta != 0)
            {
                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    u = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dx = step.HasAbsolutePosition ? normX : 0,
                            dy = step.HasAbsolutePosition ? normY : 0,
                            mouseData = unchecked((uint)step.WheelDelta),
                            dwFlags = NativeMethods.MOUSEEVENTF_WHEEL | (step.HasAbsolutePosition ? absButtonFlags : 0u)
                        }
                    }
                });
            }

            if (step.HWheelDelta != 0)
            {
                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    u = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dx = step.HasAbsolutePosition ? normX : 0,
                            dy = step.HasAbsolutePosition ? normY : 0,
                            mouseData = unchecked((uint)step.HWheelDelta),
                            dwFlags = NativeMethods.MOUSEEVENTF_HWHEEL | (step.HasAbsolutePosition ? absButtonFlags : 0u)
                        }
                    }
                });
            }

            // 6. Move (relative 3D mickeys OR 2D abs_move when no mouse button down/tap preceded it)
            if (step.HasAbsolutePosition && !placeAbsMoveBeforeDowns)
            {
                if (!SkipLiveWindowAndCursorSideEffectsForTests && ActiveInputTracker.SendInputOverride == null)
                {
                    NativeMethods.SetCursorPos(screenX, screenY);
                }

                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    u = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dx = normX,
                            dy = normY,
                            mouseData = 0,
                            dwFlags = absMoveFlags
                        }
                    }
                });
            }
            else if (!step.HasAbsolutePosition && (step.RelDeltaX != 0 || step.RelDeltaY != 0))
            {
                inputs.Add(new NativeMethods.INPUT
                {
                    type = NativeMethods.INPUT_MOUSE,
                    u = new NativeMethods.InputUnion
                    {
                        mi = new NativeMethods.MOUSEINPUT
                        {
                            dx = step.RelDeltaX,
                            dy = step.RelDeltaY,
                            mouseData = 0,
                            dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                        }
                    }
                });
            }

            if (inputs.Count > 0)
            {
                var arr = inputs.ToArray();
                HardwareDispatchObserver?.Invoke(step.Index, "slice_start", arr);
                ActiveInputTracker.DispatchSendInput(arr);
            }
        }
    }

    private static void DispatchHardwareTapUp(CompiledTimesliceStep step, int screenX, int screenY)
    {
        lock (ActiveInputTracker.ReleaseDispatchGate)
        {
            var inputs = new List<NativeMethods.INPUT>(step.EffectiveTaps.Length);
            var (normX, normY, absMoveFlags) = InputInjector.NormalizeScreenPointForSendInput(screenX, screenY);
            uint absButtonFlags = absMoveFlags & ~NativeMethods.MOUSEEVENTF_MOVE;

            foreach (var tap in step.EffectiveTaps.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 1 : 0))
            {
                if (tap.IsMouseButton)
                {
                    if (ActiveInputTracker.IsManualMouseButtonHeld(true, IntPtr.Zero, tap.MouseButton))
                    {
                        continue;
                    }
                    _ = ActiveInputTracker.UnregisterMouseButtonAndResolveTarget(true, IntPtr.Zero, IntPtr.Zero, tap.MouseButton, timesliceOnly: true);
                    var (_, upFlag) = InputInjector.GetHardwareButtonFlags(tap.MouseButton);
                    inputs.Add(new NativeMethods.INPUT
                    {
                        type = NativeMethods.INPUT_MOUSE,
                        u = new NativeMethods.InputUnion
                        {
                            mi = new NativeMethods.MOUSEINPUT
                            {
                                dx = step.HasAbsolutePosition ? normX : 0,
                                dy = step.HasAbsolutePosition ? normY : 0,
                                mouseData = 0,
                                dwFlags = upFlag | (step.HasAbsolutePosition ? absButtonFlags : 0u)
                            }
                        }
                    });
                }
                else
                {
                    if (ActiveInputTracker.IsManualKeyHeld(true, IntPtr.Zero, tap.Vk))
                    {
                        continue;
                    }
                    _ = ActiveInputTracker.UnregisterKeyAndResolveTarget(true, IntPtr.Zero, IntPtr.Zero, tap.Vk, timesliceOnly: true);
                    inputs.Add(InputInjector.BuildScanCodeKeyInput(tap.Vk, keyUp: true));
                }
            }

            if (inputs.Count > 0)
            {
                var arr = inputs.ToArray();
                HardwareDispatchObserver?.Invoke(step.Index, "tap_up", arr);
                ActiveInputTracker.DispatchSendInput(arr);
            }
        }
    }

    private static void DispatchBackgroundSliceStart(
        IntPtr rootHwnd,
        IntPtr keyTargetHwnd,
        CompiledTimesliceStep step,
        List<TimesliceInputAtom> toRelease,
        List<TimesliceInputAtom> toPressHold,
        int screenX,
        int screenY,
        int holdSafetyTtlMs)
    {
        lock (ActiveInputTracker.ReleaseDispatchGate)
        {
            var (ptTarget, ptLParam) = ActiveInputTracker.PostMessageOverride != null
                ? (rootHwnd, NativeMethods.ConvertToLParam((int)Math.Round(step.AbsX), (int)Math.Round(step.AbsY)))
                : InputInjector.ResolveBackgroundPointTarget(rootHwnd, screenX, screenY);

            foreach (var rel in toRelease.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 1 : 0))
            {
                if (rel.IsMouseButton)
                {
                    var tracked = ActiveInputTracker.UnregisterMouseButtonAndResolveTarget(false, rootHwnd, ptTarget, rel.MouseButton, timesliceOnly: true);
                    if (tracked.TargetHwnd != IntPtr.Zero)
                    {
                        var (_, upMsg, _) = InputInjector.GetBackgroundButtonMessages(rel.MouseButton);
                        ActiveInputTracker.DispatchPostMessage(tracked.TargetHwnd, upMsg, IntPtr.Zero, tracked.Found ? tracked.ClientLParam : ptLParam);
                    }
                }
                else
                {
                    IntPtr resolvedTarget = ActiveInputTracker.UnregisterKeyAndResolveTarget(false, rootHwnd, keyTargetHwnd, rel.Vk, timesliceOnly: true);
                    if (resolvedTarget != IntPtr.Zero)
                    {
                        ActiveInputTracker.DispatchPostMessage(
                            resolvedTarget,
                            NativeMethods.WM_KEYUP,
                            new IntPtr(rel.Vk),
                            NativeMethods.BuildKeyUpLParam(rel.Vk, InputInjector.IsExtendedKey(rel.Vk)));
                    }
                }
            }

            if (step.HasAbsolutePosition)
            {
                ActiveInputTracker.DispatchPostMessage(ptTarget, NativeMethods.WM_MOUSEMOVE, IntPtr.Zero, ptLParam);
            }

            foreach (var hold in toPressHold.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 0 : 1))
            {
                if (hold.IsMouseButton)
                {
                    if (!ActiveInputTracker.IsManualMouseButtonHeld(false, ptTarget, hold.MouseButton))
                    {
                        var (downMsg, _, downWParam) = InputInjector.GetBackgroundButtonMessages(hold.MouseButton);
                        ActiveInputTracker.DispatchPostMessage(ptTarget, downMsg, downWParam, ptLParam);
                        ActiveInputTracker.RegisterBackgroundMouseButton(
                            rootHwnd,
                            ptTarget,
                            hold.MouseButton,
                            screenX,
                            screenY,
                            ptLParam,
                            holdSafetyTtlMs,
                            InputHoldOwner.Timeslice,
                            hold.CanonicalToken);
                    }
                }
                else
                {
                    if (!ActiveInputTracker.IsManualKeyHeld(false, keyTargetHwnd, hold.Vk))
                    {
                        ActiveInputTracker.DispatchPostMessage(
                            keyTargetHwnd,
                            NativeMethods.WM_KEYDOWN,
                            new IntPtr(hold.Vk),
                            NativeMethods.BuildKeyDownLParam(hold.Vk, InputInjector.IsExtendedKey(hold.Vk)));
                        ActiveInputTracker.RegisterBackgroundKey(
                            rootHwnd,
                            keyTargetHwnd,
                            hold.Vk,
                            holdSafetyTtlMs,
                            ActiveInputTracker.FormatVkName(hold.Vk),
                            InputHoldOwner.Timeslice,
                            hold.CanonicalToken);
                    }
                }
            }

            foreach (var tap in step.EffectiveTaps.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 0 : 1))
            {
                if (tap.IsMouseButton)
                {
                    var (downMsg, _, downWParam) = InputInjector.GetBackgroundButtonMessages(tap.MouseButton);
                    ActiveInputTracker.DispatchPostMessage(ptTarget, downMsg, downWParam, ptLParam);
                    ActiveInputTracker.RegisterBackgroundMouseButton(
                        rootHwnd,
                        ptTarget,
                        tap.MouseButton,
                        screenX,
                        screenY,
                        ptLParam,
                        holdSafetyTtlMs,
                        InputHoldOwner.Timeslice,
                        tap.CanonicalToken);
                }
                else
                {
                    ActiveInputTracker.DispatchPostMessage(
                        keyTargetHwnd,
                        NativeMethods.WM_KEYDOWN,
                        new IntPtr(tap.Vk),
                        NativeMethods.BuildKeyDownLParam(tap.Vk, InputInjector.IsExtendedKey(tap.Vk)));
                    ActiveInputTracker.RegisterBackgroundKey(
                        rootHwnd,
                        keyTargetHwnd,
                        tap.Vk,
                        holdSafetyTtlMs,
                        ActiveInputTracker.FormatVkName(tap.Vk),
                        InputHoldOwner.Timeslice,
                        tap.CanonicalToken);
                }
            }

            if (step.WheelDelta != 0)
            {
                IntPtr wheelScreenLParam = NativeMethods.ConvertToLParam(screenX, screenY);
                ActiveInputTracker.DispatchPostMessage(
                    ptTarget,
                    NativeMethods.WM_MOUSEWHEEL,
                    NativeMethods.ConvertToWheelWParam(step.WheelDelta),
                    wheelScreenLParam);
            }

            if (step.HWheelDelta != 0)
            {
                IntPtr wheelScreenLParam = NativeMethods.ConvertToLParam(screenX, screenY);
                ActiveInputTracker.DispatchPostMessage(
                    ptTarget,
                    NativeMethods.WM_MOUSEHWHEEL,
                    NativeMethods.ConvertToWheelWParam(step.HWheelDelta),
                    wheelScreenLParam);
            }
        }
    }

    private static void DispatchBackgroundTapUp(
        IntPtr rootHwnd,
        IntPtr keyTargetHwnd,
        CompiledTimesliceStep step,
        int screenX,
        int screenY)
    {
        lock (ActiveInputTracker.ReleaseDispatchGate)
        {
            var (ptTarget, ptLParam) = ActiveInputTracker.PostMessageOverride != null
                ? (rootHwnd, NativeMethods.ConvertToLParam((int)Math.Round(step.AbsX), (int)Math.Round(step.AbsY)))
                : InputInjector.ResolveBackgroundPointTarget(rootHwnd, screenX, screenY);

            foreach (var tap in step.EffectiveTaps.OrderBy(static a => !a.IsMouseButton && ActiveInputTracker.IsModifierVk(a.Vk) ? 1 : 0))
            {
                if (tap.IsMouseButton)
                {
                    var tracked = ActiveInputTracker.UnregisterMouseButtonAndResolveTarget(false, rootHwnd, ptTarget, tap.MouseButton, timesliceOnly: true);
                    if (tracked.TargetHwnd != IntPtr.Zero)
                    {
                        var (_, upMsg, _) = InputInjector.GetBackgroundButtonMessages(tap.MouseButton);
                        ActiveInputTracker.DispatchPostMessage(tracked.TargetHwnd, upMsg, IntPtr.Zero, tracked.Found ? tracked.ClientLParam : ptLParam);
                    }
                }
                else
                {
                    IntPtr resolvedTarget = ActiveInputTracker.UnregisterKeyAndResolveTarget(false, rootHwnd, keyTargetHwnd, tap.Vk, timesliceOnly: true);
                    if (resolvedTarget != IntPtr.Zero)
                    {
                        ActiveInputTracker.DispatchPostMessage(
                            resolvedTarget,
                            NativeMethods.WM_KEYUP,
                            new IntPtr(tap.Vk),
                            NativeMethods.BuildKeyUpLParam(tap.Vk, InputInjector.IsExtendedKey(tap.Vk)));
                    }
                }
            }
        }
    }

    private static NativeMethods.INPUT BuildMouseButtonDownInput(
        uint downFlag,
        bool hasAbsolutePos,
        int normX,
        int normY,
        uint absButtonFlags) =>
        new()
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = hasAbsolutePos ? normX : 0,
                    dy = hasAbsolutePos ? normY : 0,
                    mouseData = 0,
                    dwFlags = downFlag | (hasAbsolutePos ? absButtonFlags : 0u),
                    time = 0,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };

    private static void VerifySlicePanicExclusion(
        CompiledTimesliceStep step,
        IEnumerable<TimesliceInputAtom> currentActiveSet)
    {
        var candidateVks = new List<int>(step.Holds.Length + step.EffectiveTaps.Length);
        var desiredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < step.Holds.Length; i++)
        {
            desiredSet.Add(step.Holds[i].CanonicalToken);
            if (!step.Holds[i].IsMouseButton)
            {
                candidateVks.Add(step.Holds[i].Vk);
            }
        }
        for (int i = 0; i < step.EffectiveTaps.Length; i++)
        {
            if (!step.EffectiveTaps[i].IsMouseButton)
            {
                candidateVks.Add(step.EffectiveTaps[i].Vk);
            }
        }

        // Only check against active keys that are NOT being released at the start of this slice
        bool activeRetainedCtrl = false;
        bool activeRetainedF12 = false;
        foreach (var atom in currentActiveSet)
        {
            if (!atom.IsMouseButton && desiredSet.Contains(atom.CanonicalToken))
            {
                if (PanicBrake.IsCtrlVk(atom.Vk)) activeRetainedCtrl = true;
                if (atom.Vk == PanicBrake.VK_F12) activeRetainedF12 = true;
            }
        }

        if (activeRetainedCtrl && candidateVks.Contains(PanicBrake.VK_F12))
        {
            throw new ReservedChordException(
                $"slices[{step.Index}] attempts to press F12 while Ctrl remains held; 'Ctrl+F12' is reserved for emergency stop.");
        }
        if (activeRetainedF12 && candidateVks.Any(PanicBrake.IsCtrlVk))
        {
            throw new ReservedChordException(
                $"slices[{step.Index}] attempts to press Ctrl while F12 remains held; 'Ctrl+F12' is reserved for emergency stop.");
        }

        if (candidateVks.Count > 0)
        {
            // Check single-slice combination + Manual holds in ActiveInputTracker
            bool candCtrl = candidateVks.Any(PanicBrake.IsCtrlVk);
            bool candF12 = candidateVks.Contains(PanicBrake.VK_F12);
            if (candCtrl && candF12)
            {
                throw new ReservedChordException(
                    $"slices[{step.Index}] combines Ctrl and F12, which is reserved for the physical emergency stop brake.");
            }
        }
    }

    private static bool TryResolveOriginForSliceSafe(
        string normSpace,
        IntPtr rootHwnd,
        int targetPid,
        bool isAppPost,
        Frame? windowBounds,
        out double originX,
        out double originY,
        out string? interruptStatus,
        out string? interruptError)
    {
        try
        {
            (originX, originY) = ResolveOriginForSlice(normSpace, rootHwnd, windowBounds);
            interruptStatus = null;
            interruptError = null;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            originX = 0.0;
            originY = 0.0;
            if (rootHwnd == IntPtr.Zero ||
                !NativeMethods.IsWindow(rootHwnd) ||
                NativeMethods.GetWindowThreadProcessId(rootHwnd, out uint ownerPid) == 0 ||
                (targetPid > 0 && ownerPid != (uint)targetPid))
            {
                interruptStatus = "target_closed";
                interruptError = ex.Message;
                return false;
            }

            if (!isAppPost && NativeMethods.IsIconic(rootHwnd))
            {
                interruptStatus = "focus_lost";
                interruptError = ex.Message;
                return false;
            }

            interruptStatus = "target_closed";
            interruptError = ex.Message;
            return false;
        }
    }

    private static (double OriginX, double OriginY) ResolveOriginForSlice(
        string normSpace,
        IntPtr rootHwnd,
        Frame? windowBounds)
    {
        if (SkipLiveWindowAndCursorSideEffectsForTests || FocusInterlock.ProbeOverride != null)
        {
            return normSpace switch
            {
                "screen" => (0.0, 0.0),
                "window" or "client" when windowBounds != null => (windowBounds.X, windowBounds.Y),
                _ => (0.0, 0.0)
            };
        }

        return WindowManager.ResolveCoordinateOrigin(normSpace, rootHwnd, windowBounds);
    }

    private static void ApplyWaitInterruption(
        TimerWaitOutcome outcome,
        out string status,
        out string errorDetail)
    {
        switch (outcome)
        {
            case TimerWaitOutcome.EmergencyStopped:
                status = "emergency_stopped";
                errorDetail = "Emergency stop (Ctrl+F12) triggered during timeslice execution.";
                break;

            case TimerWaitOutcome.ReleaseEpochChanged:
                if (PanicBrake.IsTripped)
                {
                    status = "emergency_stopped";
                    errorDetail = "Emergency stop (Ctrl+F12) triggered during timeslice execution.";
                }
                else
                {
                    status = "cancelled";
                    errorDetail = "Active inputs were externally released via ReleaseAll during timeslice execution.";
                }
                break;

            default:
                status = "cancelled";
                errorDetail = "Timeslice execution was cancelled.";
                break;
        }
    }

    internal static void ResetTestHooks()
    {
        Volatile.Write(ref HardwareDispatchObserver, null);
        Volatile.Write(ref TargetResolutionOverride, null);
        SkipLiveWindowAndCursorSideEffectsForTests = false;
    }
}
