using System.Diagnostics;
using System.Runtime.InteropServices;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

public enum InputHoldOwner
{
    Manual = 0,
    Timeslice = 1
}

/// <summary>
/// Thread-safe registry tracking stateful keyboard holds (key_state="down"), mouse button holds (button_state="down"),
/// and declarative timeslice holds/taps across both hardware SendInput and background PostMessage modes.
///
/// Strict Lock Hierarchy Invariant:
///   (Caller ActionLock, NEVER referenced here) -> ReleaseDispatchGate (Monitor) -> SyncRoot (pure leaf in-memory lock).
/// Zero Win32 syscalls and zero waits are ever executed inside SyncRoot. All background UP dispatches (HandoffTimer,
/// WatchdogTimer) and foreground ReleaseAll/CancelAndDrainPendingHandoff hold ReleaseDispatchGate across SendInput/PostMessage
/// so delayed UP events can never race past subsequent DOWN events.
/// </summary>
public static class ActiveInputTracker
{
    public const int DefaultMaxHoldMs = 30_000;
    public const int AbsoluteMaxHoldMs = 300_000;
    private const int WatchdogIntervalMs = 500;
    private const int ActivePanicPollIntervalMs = 16;

    internal static readonly int[] WatchedModifierVks =
    [
        0x10, 0x11, 0x12, 0x5B, 0x5C,
        0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5
    ];

    private readonly record struct KeyRegistryKey(bool IsHardware, IntPtr TargetHwnd, int Vk);
    private readonly record struct MouseRegistryKey(bool IsHardware, IntPtr TargetHwnd, string Button);

    private sealed record HeldKeyEntry(
        bool IsHardware,
        IntPtr RootHwnd,
        IntPtr TargetHwnd,
        int Vk,
        string KeyLabel,
        string CanonicalToken,
        InputHoldOwner Owner,
        DateTime DeadlineUtc);

    private sealed record HeldMouseEntry(
        bool IsHardware,
        IntPtr RootHwnd,
        IntPtr TargetHwnd,
        string Button,
        string CanonicalToken,
        InputHoldOwner Owner,
        int ScreenX,
        int ScreenY,
        IntPtr ClientLParam,
        DateTime DeadlineUtc);

    internal sealed record HandoffSnapshot(
        long Generation,
        bool IsHardware,
        IntPtr RootHwnd,
        int TargetPid,
        long ExpiresQpcTicks,
        string[] RetainedTokens);

    internal static readonly object ReleaseDispatchGate = new();
    private static readonly object SyncRoot = new();

    private static readonly Dictionary<KeyRegistryKey, HeldKeyEntry> HeldKeys = new();
    private static readonly Dictionary<MouseRegistryKey, HeldMouseEntry> HeldMouseButtons = new();

    private static readonly Timer WatchdogTimer;
    private static readonly Timer HandoffTimer;
    private static readonly Timer ActivePanicTimer;

    private static bool _watchdogActive;
    private static bool _panicPollActive;
    private static long _handoffGeneration;
    private static long _armedTimerGeneration;
    private static long _releaseEpoch;
    private static HandoffSnapshot? _armedHandoff;

    /// <summary>
    /// Deterministic unit-test seams allowing tests to intercept SendInput / PostMessage releases without touching live OS input.
    /// </summary>
    internal static Func<uint, NativeMethods.INPUT[], int, uint>? SendInputOverride;
    internal static Func<IntPtr, uint, IntPtr, IntPtr, bool>? PostMessageOverride;
    internal static bool SuppressPhysicalModifierSweepForTests;

    static ActiveInputTracker()
    {
        WatchdogTimer = new Timer(static _ => ReleaseExpiredSafe(), null, Timeout.Infinite, Timeout.Infinite);
        HandoffTimer = new Timer(static _ => OnHandoffTimerExpired(), null, Timeout.Infinite, Timeout.Infinite);
        ActivePanicTimer = new Timer(static _ => PollActivePanicSafe(), null, Timeout.Infinite, Timeout.Infinite);

        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            try
            {
                _ = ReleaseAll();
            }
            catch
            {
                // Ignore during process exit
            }
        };
    }

    public static int ActiveKeyCount
    {
        get
        {
            lock (SyncRoot)
            {
                return HeldKeys.Count;
            }
        }
    }

    public static int ActiveMouseButtonCount
    {
        get
        {
            lock (SyncRoot)
            {
                return HeldMouseButtons.Count;
            }
        }
    }

    public static int ActiveCount
    {
        get
        {
            lock (SyncRoot)
            {
                return HeldKeys.Count + HeldMouseButtons.Count;
            }
        }
    }

    public static bool HasArmedHandoff
    {
        get
        {
            lock (SyncRoot)
            {
                return _armedHandoff != null;
            }
        }
    }

    internal static bool IsPanicPollTimerActive
    {
        get
        {
            lock (SyncRoot)
            {
                return _panicPollActive;
            }
        }
    }

    internal static long HandoffGeneration => Volatile.Read(ref _handoffGeneration);

    internal static long ReleaseEpoch => Volatile.Read(ref _releaseEpoch);

    public static int NormalizeMaxHoldMs(int? requestedHoldMs)
    {
        int effective = requestedHoldMs is > 0 ? requestedHoldMs.Value : DefaultMaxHoldMs;
        return Math.Clamp(effective, 1, AbsoluteMaxHoldMs);
    }

    public static bool IsKeyHeld(int vk)
    {
        lock (SyncRoot)
        {
            foreach (var kv in HeldKeys)
            {
                if (kv.Value.Vk == vk)
                {
                    return true;
                }
            }
            return false;
        }
    }

    public static bool IsAnyCtrlHeld()
    {
        lock (SyncRoot)
        {
            foreach (var kv in HeldKeys)
            {
                if (PanicBrake.IsCtrlVk(kv.Value.Vk))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public static bool IsManualKeyHeld(bool isHardware, IntPtr targetHwnd, int vk)
    {
        lock (SyncRoot)
        {
            IntPtr lookupHwnd = isHardware ? IntPtr.Zero : targetHwnd;
            return HeldKeys.TryGetValue(new KeyRegistryKey(isHardware, lookupHwnd, vk), out var entry) &&
                   entry.Owner == InputHoldOwner.Manual;
        }
    }

    public static bool IsManualMouseButtonHeld(bool isHardware, IntPtr targetHwnd, string button)
    {
        string normBtn = NormalizeButtonName(button);
        lock (SyncRoot)
        {
            IntPtr lookupHwnd = isHardware ? IntPtr.Zero : targetHwnd;
            return HeldMouseButtons.TryGetValue(new MouseRegistryKey(isHardware, lookupHwnd, normBtn), out var entry) &&
                   entry.Owner == InputHoldOwner.Manual;
        }
    }

    public static void RegisterHardwareKey(
        int vk,
        int? maxHoldMs = null,
        string? label = null,
        InputHoldOwner owner = InputHoldOwner.Manual,
        string? canonicalToken = null)
    {
        int clampedMs = NormalizeMaxHoldMs(maxHoldMs);
        string resolvedLabel = string.IsNullOrWhiteSpace(label) ? FormatVkName(vk) : label.Trim();
        string resolvedCanonical = string.IsNullOrWhiteSpace(canonicalToken)
            ? resolvedLabel.ToLowerInvariant()
            : canonicalToken.Trim().ToLowerInvariant();

        var key = new KeyRegistryKey(true, IntPtr.Zero, vk);
        var entry = new HeldKeyEntry(
            true,
            IntPtr.Zero,
            IntPtr.Zero,
            vk,
            resolvedLabel,
            resolvedCanonical,
            owner,
            DateTime.UtcNow.AddMilliseconds(clampedMs));

        lock (SyncRoot)
        {
            if (owner == InputHoldOwner.Timeslice &&
                HeldKeys.TryGetValue(key, out var existing) &&
                existing.Owner == InputHoldOwner.Manual)
            {
                // Never downgrade or overwrite a Manual hold from Timeslice Set-Diff
                return;
            }

            HeldKeys[key] = entry;
            EnsureTimersRunningLocked();
        }
    }

    public static void RegisterBackgroundKey(
        IntPtr rootHwnd,
        IntPtr targetHwnd,
        int vk,
        int? maxHoldMs = null,
        string? label = null,
        InputHoldOwner owner = InputHoldOwner.Manual,
        string? canonicalToken = null)
    {
        if (targetHwnd == IntPtr.Zero)
        {
            return;
        }

        int clampedMs = NormalizeMaxHoldMs(maxHoldMs);
        string resolvedLabel = string.IsNullOrWhiteSpace(label) ? FormatVkName(vk) : label.Trim();
        string resolvedCanonical = string.IsNullOrWhiteSpace(canonicalToken)
            ? resolvedLabel.ToLowerInvariant()
            : canonicalToken.Trim().ToLowerInvariant();

        var key = new KeyRegistryKey(false, targetHwnd, vk);
        var entry = new HeldKeyEntry(
            false,
            rootHwnd,
            targetHwnd,
            vk,
            resolvedLabel,
            resolvedCanonical,
            owner,
            DateTime.UtcNow.AddMilliseconds(clampedMs));

        lock (SyncRoot)
        {
            if (owner == InputHoldOwner.Timeslice &&
                HeldKeys.TryGetValue(key, out var existing) &&
                existing.Owner == InputHoldOwner.Manual)
            {
                return;
            }

            HeldKeys[key] = entry;
            EnsureTimersRunningLocked();
        }
    }

    public static IntPtr UnregisterKeyAndResolveTarget(
        bool isHardware,
        IntPtr rootHwnd,
        IntPtr fallbackTargetHwnd,
        int vk,
        bool timesliceOnly = false)
    {
        lock (SyncRoot)
        {
            if (isHardware)
            {
                var hwKey = new KeyRegistryKey(true, IntPtr.Zero, vk);
                if (HeldKeys.TryGetValue(hwKey, out var hwEntry) &&
                    (!timesliceOnly || hwEntry.Owner == InputHoldOwner.Timeslice))
                {
                    HeldKeys.Remove(hwKey);
                }
                StopTimersIfIdleLocked();
                return IntPtr.Zero;
            }

            if (fallbackTargetHwnd != IntPtr.Zero)
            {
                var bgKey = new KeyRegistryKey(false, fallbackTargetHwnd, vk);
                if (HeldKeys.TryGetValue(bgKey, out var exact))
                {
                    if (!timesliceOnly || exact.Owner == InputHoldOwner.Timeslice)
                    {
                        HeldKeys.Remove(bgKey);
                        StopTimersIfIdleLocked();
                        return exact.TargetHwnd;
                    }
                    return IntPtr.Zero;
                }
            }

            KeyRegistryKey? matchedKey = null;
            IntPtr matchedHwnd = IntPtr.Zero;
            foreach (var kv in HeldKeys)
            {
                if (!kv.Key.IsHardware &&
                    kv.Value.Vk == vk &&
                    kv.Value.RootHwnd == rootHwnd &&
                    (!timesliceOnly || kv.Value.Owner == InputHoldOwner.Timeslice))
                {
                    matchedKey = kv.Key;
                    matchedHwnd = kv.Value.TargetHwnd;
                    break;
                }
            }

            if (matchedKey.HasValue)
            {
                HeldKeys.Remove(matchedKey.Value);
                StopTimersIfIdleLocked();
                return matchedHwnd;
            }

            StopTimersIfIdleLocked();
            return timesliceOnly ? IntPtr.Zero : fallbackTargetHwnd;
        }
    }

    public static void RegisterHardwareMouseButton(
        string button,
        int screenX,
        int screenY,
        int? maxHoldMs = null,
        InputHoldOwner owner = InputHoldOwner.Manual,
        string? canonicalToken = null)
    {
        string normBtn = NormalizeButtonName(button);
        int clampedMs = NormalizeMaxHoldMs(maxHoldMs);
        string resolvedCanonical = string.IsNullOrWhiteSpace(canonicalToken)
            ? ButtonToTimesliceToken(normBtn)
            : canonicalToken.Trim().ToLowerInvariant();

        var key = new MouseRegistryKey(true, IntPtr.Zero, normBtn);
        var entry = new HeldMouseEntry(
            true,
            IntPtr.Zero,
            IntPtr.Zero,
            normBtn,
            resolvedCanonical,
            owner,
            screenX,
            screenY,
            IntPtr.Zero,
            DateTime.UtcNow.AddMilliseconds(clampedMs));

        lock (SyncRoot)
        {
            if (owner == InputHoldOwner.Timeslice &&
                HeldMouseButtons.TryGetValue(key, out var existing) &&
                existing.Owner == InputHoldOwner.Manual)
            {
                return;
            }

            HeldMouseButtons[key] = entry;
            EnsureTimersRunningLocked();
        }
    }

    public static void RegisterBackgroundMouseButton(
        IntPtr rootHwnd,
        IntPtr targetHwnd,
        string button,
        int screenX,
        int screenY,
        IntPtr clientLParam,
        int? maxHoldMs = null,
        InputHoldOwner owner = InputHoldOwner.Manual,
        string? canonicalToken = null)
    {
        if (targetHwnd == IntPtr.Zero)
        {
            return;
        }

        string normBtn = NormalizeButtonName(button);
        int clampedMs = NormalizeMaxHoldMs(maxHoldMs);
        string resolvedCanonical = string.IsNullOrWhiteSpace(canonicalToken)
            ? ButtonToTimesliceToken(normBtn)
            : canonicalToken.Trim().ToLowerInvariant();

        var key = new MouseRegistryKey(false, targetHwnd, normBtn);
        var entry = new HeldMouseEntry(
            false,
            rootHwnd,
            targetHwnd,
            normBtn,
            resolvedCanonical,
            owner,
            screenX,
            screenY,
            clientLParam,
            DateTime.UtcNow.AddMilliseconds(clampedMs));

        lock (SyncRoot)
        {
            if (owner == InputHoldOwner.Timeslice &&
                HeldMouseButtons.TryGetValue(key, out var existing) &&
                existing.Owner == InputHoldOwner.Manual)
            {
                return;
            }

            HeldMouseButtons[key] = entry;
            EnsureTimersRunningLocked();
        }
    }

    public static (IntPtr TargetHwnd, IntPtr ClientLParam, int ScreenX, int ScreenY, bool Found) UnregisterMouseButtonAndResolveTarget(
        bool isHardware,
        IntPtr rootHwnd,
        IntPtr fallbackTargetHwnd,
        string button,
        bool timesliceOnly = false)
    {
        string normBtn = NormalizeButtonName(button);
        lock (SyncRoot)
        {
            if (isHardware)
            {
                var hwKey = new MouseRegistryKey(true, IntPtr.Zero, normBtn);
                if (HeldMouseButtons.TryGetValue(hwKey, out var hwEntry))
                {
                    if (!timesliceOnly || hwEntry.Owner == InputHoldOwner.Timeslice)
                    {
                        HeldMouseButtons.Remove(hwKey);
                        StopTimersIfIdleLocked();
                        return (IntPtr.Zero, IntPtr.Zero, hwEntry.ScreenX, hwEntry.ScreenY, true);
                    }
                    return (IntPtr.Zero, IntPtr.Zero, 0, 0, false);
                }

                StopTimersIfIdleLocked();
                return (IntPtr.Zero, IntPtr.Zero, 0, 0, false);
            }

            if (fallbackTargetHwnd != IntPtr.Zero)
            {
                var bgKey = new MouseRegistryKey(false, fallbackTargetHwnd, normBtn);
                if (HeldMouseButtons.TryGetValue(bgKey, out var exact))
                {
                    if (!timesliceOnly || exact.Owner == InputHoldOwner.Timeslice)
                    {
                        HeldMouseButtons.Remove(bgKey);
                        StopTimersIfIdleLocked();
                        return (exact.TargetHwnd, exact.ClientLParam, exact.ScreenX, exact.ScreenY, true);
                    }
                    return (IntPtr.Zero, IntPtr.Zero, 0, 0, false);
                }
            }

            MouseRegistryKey? matchedKey = null;
            HeldMouseEntry? matchedVal = null;
            foreach (var kv in HeldMouseButtons)
            {
                if (!kv.Key.IsHardware &&
                    string.Equals(kv.Value.Button, normBtn, StringComparison.OrdinalIgnoreCase) &&
                    kv.Value.RootHwnd == rootHwnd &&
                    (!timesliceOnly || kv.Value.Owner == InputHoldOwner.Timeslice))
                {
                    matchedKey = kv.Key;
                    matchedVal = kv.Value;
                    break;
                }
            }

            if (matchedKey.HasValue && matchedVal != null)
            {
                HeldMouseButtons.Remove(matchedKey.Value);
                StopTimersIfIdleLocked();
                return (matchedVal.TargetHwnd, matchedVal.ClientLParam, matchedVal.ScreenX, matchedVal.ScreenY, true);
            }

            StopTimersIfIdleLocked();
            return (timesliceOnly ? IntPtr.Zero : fallbackTargetHwnd, IntPtr.Zero, 0, 0, false);
        }
    }

    /// <summary>
    /// Arms a non-blocking post-ActionLock handoff snapshot for <paramref name="handoffGraceMs"/>.
    /// Caller MUST hold ReleaseDispatchGate or invoke from within ActionLock after slice completion.
    /// </summary>
    internal static bool ArmHandoff(
        bool isHardware,
        IntPtr rootHwnd,
        int targetPid,
        int handoffGraceMs,
        IReadOnlyList<string> retainedTokens,
        long expectedReleaseEpoch)
    {
        if (handoffGraceMs <= 0 || retainedTokens.Count == 0)
        {
            return false;
        }

        lock (SyncRoot)
        {
            if (_releaseEpoch != expectedReleaseEpoch)
            {
                return false;
            }

            // Confirm at least one Timeslice-owned entry actually remains registered
            bool anyTimeslice = false;
            foreach (var kv in HeldKeys)
            {
                if (kv.Value.Owner == InputHoldOwner.Timeslice)
                {
                    anyTimeslice = true;
                    break;
                }
            }
            if (!anyTimeslice)
            {
                foreach (var kv in HeldMouseButtons)
                {
                    if (kv.Value.Owner == InputHoldOwner.Timeslice)
                    {
                        anyTimeslice = true;
                        break;
                    }
                }
            }

            if (!anyTimeslice)
            {
                return false;
            }

            long gen = ++_handoffGeneration;
            _armedTimerGeneration = gen;
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            long expiresQpc = Stopwatch.GetTimestamp() + (long)Math.Round(handoffGraceMs * ticksPerMs);

            RefreshTimesliceHoldDeadlinesLocked(handoffGraceMs + 2000);

            _armedHandoff = new HandoffSnapshot(
                Generation: gen,
                IsHardware: isHardware,
                RootHwnd: rootHwnd,
                TargetPid: targetPid,
                ExpiresQpcTicks: expiresQpc,
                RetainedTokens: [.. retainedTokens]);

            EnsureTimersRunningLocked();
            HandoffTimer.Change(handoffGraceMs, Timeout.Infinite);
            return true;
        }
    }

    /// <summary>
    /// Attempts to claim an armed post-ActionLock handoff snapshot for Batch N+1.
    /// If scope matches and snapshot has not expired, disarms the timer and returns the retained canonical tokens (0 syscalls).
    /// If scope mismatches or snapshot expired prior to timer execution, immediately dispatches UP under ReleaseDispatchGate.
    /// </summary>
    internal static bool TryClaimHandoff(
        bool isHardware,
        IntPtr rootHwnd,
        int targetPid,
        double plannedDurationMs,
        out HashSet<string> claimedCanonicalTokens)
    {
        claimedCanonicalTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (ReleaseDispatchGate)
        {
            List<HeldKeyEntry>? incompatibleKeys = null;
            List<HeldMouseEntry>? incompatibleButtons = null;

            lock (SyncRoot)
            {
                var snap = _armedHandoff;
                if (snap == null)
                {
                    return false;
                }

                _handoffGeneration++;
                _armedTimerGeneration = 0;
                _armedHandoff = null;
                HandoffTimer.Change(Timeout.Infinite, Timeout.Infinite);

                bool compatible =
                    snap.IsHardware == isHardware &&
                    snap.RootHwnd == rootHwnd &&
                    snap.TargetPid == targetPid;
                bool notExpired = Stopwatch.GetTimestamp() <= snap.ExpiresQpcTicks;

                if (compatible && notExpired)
                {
                    int newTtlMs = Math.Clamp((int)Math.Ceiling(plannedDurationMs) + 5000, 2000, AbsoluteMaxHoldMs);
                    RefreshTimesliceHoldDeadlinesLocked(newTtlMs);

                    foreach (var kv in HeldKeys)
                    {
                        if (kv.Value.Owner == InputHoldOwner.Timeslice)
                        {
                            claimedCanonicalTokens.Add(kv.Value.CanonicalToken);
                        }
                    }
                    foreach (var kv in HeldMouseButtons)
                    {
                        if (kv.Value.Owner == InputHoldOwner.Timeslice)
                        {
                            claimedCanonicalTokens.Add(kv.Value.CanonicalToken);
                        }
                    }

                    EnsureTimersRunningLocked();
                    return claimedCanonicalTokens.Count > 0;
                }

                ExtractTimesliceEntriesLocked(out incompatibleKeys, out incompatibleButtons);
                StopTimersIfIdleLocked();
            }

            if (incompatibleKeys != null || incompatibleButtons != null)
            {
                DispatchReleases(incompatibleKeys ?? [], incompatibleButtons ?? [], [], [], []);
            }

            return false;
        }
    }

    public static void RefreshHoldDeadlines(int extendMs)
    {
        int clamped = NormalizeMaxHoldMs(extendMs);
        lock (SyncRoot)
        {
            RefreshTimesliceHoldDeadlinesLocked(clamped);
        }
    }

    /// <summary>
    /// Synchronously revokes and drains any pending post-ActionLock handoff holds under ReleaseDispatchGate
    /// before a non-timeslice injecting tool executes. Manual holds (Owner == Manual) are preserved.
    /// </summary>
    public static int CancelAndDrainPendingHandoff()
    {
        lock (ReleaseDispatchGate)
        {
            List<HeldKeyEntry>? keysToRelease = null;
            List<HeldMouseEntry>? buttonsToRelease = null;

            lock (SyncRoot)
            {
                if (_armedHandoff == null)
                {
                    return 0;
                }

                _handoffGeneration++;
                _armedTimerGeneration = 0;
                _armedHandoff = null;
                HandoffTimer.Change(Timeout.Infinite, Timeout.Infinite);

                ExtractTimesliceEntriesLocked(out keysToRelease, out buttonsToRelease);
                StopTimersIfIdleLocked();
            }

            if (keysToRelease == null && buttonsToRelease == null)
            {
                return 0;
            }

            var releasedKeys = new List<string>();
            var releasedButtons = new List<string>();
            DispatchReleases(keysToRelease ?? [], buttonsToRelease ?? [], releasedKeys, releasedButtons, []);
            return releasedKeys.Count + releasedButtons.Count;
        }
    }

    /// <summary>
    /// Releases only Timeslice-owned entries (used on timeslice completion with grace=0, handoff_release_keys subset,
    /// focus_lost, pause_and_resume, focus_timeout, target_closed, or cancellation) while leaving Manual holds untouched.
    /// </summary>
    public static ReleaseInputsResult ReleaseSubset(IReadOnlySet<string>? canonicalTokensFilter = null)
    {
        lock (ReleaseDispatchGate)
        {
            List<HeldKeyEntry>? keysToRelease = null;
            List<HeldMouseEntry>? buttonsToRelease = null;

            lock (SyncRoot)
            {
                if (canonicalTokensFilter == null)
                {
                    _handoffGeneration++;
                    _armedTimerGeneration = 0;
                    _armedHandoff = null;
                    HandoffTimer.Change(Timeout.Infinite, Timeout.Infinite);
                }

                ExtractTimesliceEntriesLocked(out keysToRelease, out buttonsToRelease, canonicalTokensFilter);
                StopTimersIfIdleLocked();
            }

            var releasedKeyNames = new List<string>();
            var releasedButtonNames = new List<string>();
            if (keysToRelease != null || buttonsToRelease != null)
            {
                DispatchReleases(keysToRelease ?? [], buttonsToRelease ?? [], releasedKeyNames, releasedButtonNames, []);
            }

            return new ReleaseInputsResult
            {
                ReleasedKeys = releasedKeyNames,
                ReleasedMouseButtons = releasedButtonNames,
                Count = releasedKeyNames.Count + releasedButtonNames.Count
            };
        }
    }

    internal static ReleaseInputsResult EmergencyReleaseAllFromPanic() =>
        ReleaseAllCore();

    public static ReleaseInputsResult ReleaseAll() =>
        ReleaseAllCore();

    private static ReleaseInputsResult ReleaseAllCore()
    {
        lock (ReleaseDispatchGate)
        {
            List<HeldKeyEntry> keysToRelease;
            List<HeldMouseEntry> buttonsToRelease;

            lock (SyncRoot)
            {
                _handoffGeneration++;
                _armedTimerGeneration = 0;
                _armedHandoff = null;
                _releaseEpoch++;
                HandoffTimer.Change(Timeout.Infinite, Timeout.Infinite);

                keysToRelease = [.. HeldKeys.Values];
                buttonsToRelease = [.. HeldMouseButtons.Values];
                HeldKeys.Clear();
                HeldMouseButtons.Clear();
                StopTimersIfIdleLocked();
            }

            var releasedKeyNames = new List<string>();
            var releasedButtonNames = new List<string>();
            var releasedHardwareVks = new HashSet<int>();

            DispatchReleases(keysToRelease, buttonsToRelease, releasedKeyNames, releasedButtonNames, releasedHardwareVks);

            // Safety sweep: check physical/synthetic modifier VKs (0x10..0x12, 0x5B..0x5C, 0xA0..0xA5) via GetAsyncKeyState
            if (!SuppressPhysicalModifierSweepForTests)
            {
                var stuckModInputs = new List<NativeMethods.INPUT>();
                foreach (int modVk in WatchedModifierVks)
                {
                    if (releasedHardwareVks.Contains(modVk))
                    {
                        continue;
                    }

                    try
                    {
                        if ((NativeMethods.GetAsyncKeyState(modVk) & 0x8000) != 0)
                        {
                            stuckModInputs.Add(BuildHardwareKeyUpInput(modVk));
                            releasedHardwareVks.Add(modVk);
                            releasedKeyNames.Add(FormatVkName(modVk));
                        }
                    }
                    catch
                    {
                        // Ignore in headless/non-interactive station
                    }
                }

                if (stuckModInputs.Count > 0)
                {
                    DispatchSendInput([.. stuckModInputs]);
                }
            }

            return new ReleaseInputsResult
            {
                ReleasedKeys = releasedKeyNames,
                ReleasedMouseButtons = releasedButtonNames,
                Count = releasedKeyNames.Count + releasedButtonNames.Count
            };
        }
    }

    private static void OnHandoffTimerExpired()
    {
        try
        {
            long callbackGen = Volatile.Read(ref _armedTimerGeneration);
            if (callbackGen == 0)
            {
                return;
            }

            lock (ReleaseDispatchGate)
            {
                List<HeldKeyEntry>? keysToRelease = null;
                List<HeldMouseEntry>? buttonsToRelease = null;

                lock (SyncRoot)
                {
                    if (_armedHandoff == null || _handoffGeneration != callbackGen || _armedHandoff.Generation != callbackGen)
                    {
                        // Stale timer callback; generation was already claimed or cancelled
                        return;
                    }

                    _handoffGeneration++;
                    _armedTimerGeneration = 0;
                    _armedHandoff = null;
                    ExtractTimesliceEntriesLocked(out keysToRelease, out buttonsToRelease);
                    StopTimersIfIdleLocked();
                }

                if (keysToRelease != null || buttonsToRelease != null)
                {
                    DispatchReleases(keysToRelease ?? [], buttonsToRelease ?? [], [], [], []);
                }
            }
        }
        catch
        {
            // Never allow background timer exceptions to surface
        }
    }

    private static void PollActivePanicSafe()
    {
        try
        {
            bool shouldCheck;
            lock (SyncRoot)
            {
                shouldCheck = HeldKeys.Count > 0 || HeldMouseButtons.Count > 0 || _armedHandoff != null;
                if (!shouldCheck)
                {
                    StopTimersIfIdleLocked();
                    return;
                }
            }

            _ = PanicBrake.PollAndTripIfPressed();
        }
        catch
        {
            // Never allow background timer exceptions to surface
        }
    }

    private static void ReleaseExpiredSafe()
    {
        try
        {
            lock (ReleaseDispatchGate)
            {
                DateTime now = DateTime.UtcNow;
                List<HeldKeyEntry>? expiredKeys = null;
                List<HeldMouseEntry>? expiredButtons = null;

                lock (SyncRoot)
                {
                    foreach (var kv in HeldKeys)
                    {
                        if (now >= kv.Value.DeadlineUtc)
                        {
                            expiredKeys ??= [];
                            expiredKeys.Add(kv.Value);
                        }
                    }

                    if (expiredKeys != null)
                    {
                        foreach (var entry in expiredKeys)
                        {
                            HeldKeys.Remove(new KeyRegistryKey(entry.IsHardware, entry.TargetHwnd, entry.Vk));
                        }
                    }

                    foreach (var kv in HeldMouseButtons)
                    {
                        if (now >= kv.Value.DeadlineUtc)
                        {
                            expiredButtons ??= [];
                            expiredButtons.Add(kv.Value);
                        }
                    }

                    if (expiredButtons != null)
                    {
                        foreach (var entry in expiredButtons)
                        {
                            HeldMouseButtons.Remove(new MouseRegistryKey(entry.IsHardware, entry.TargetHwnd, entry.Button));
                        }
                    }

                    if (_armedHandoff != null && Stopwatch.GetTimestamp() > _armedHandoff.ExpiresQpcTicks + Stopwatch.Frequency)
                    {
                        _handoffGeneration++;
                        _armedTimerGeneration = 0;
                        _armedHandoff = null;
                    }

                    StopTimersIfIdleLocked();
                }

                if (expiredKeys != null || expiredButtons != null)
                {
                    DispatchReleases(
                        expiredKeys ?? [],
                        expiredButtons ?? [],
                        [],
                        [],
                        []);
                }
            }
        }
        catch
        {
            // Never allow background timer exceptions to surface
        }
    }

    private static void RefreshTimesliceHoldDeadlinesLocked(int ttlMs)
    {
        DateTime newDeadline = DateTime.UtcNow.AddMilliseconds(ttlMs);

        if (HeldKeys.Count > 0)
        {
            var updates = new List<(KeyRegistryKey Key, HeldKeyEntry Entry)>(HeldKeys.Count);
            foreach (var kv in HeldKeys)
            {
                if (kv.Value.Owner == InputHoldOwner.Timeslice)
                {
                    updates.Add((kv.Key, kv.Value with { DeadlineUtc = newDeadline }));
                }
            }
            for (int i = 0; i < updates.Count; i++)
            {
                HeldKeys[updates[i].Key] = updates[i].Entry;
            }
        }

        if (HeldMouseButtons.Count > 0)
        {
            var updates = new List<(MouseRegistryKey Key, HeldMouseEntry Entry)>(HeldMouseButtons.Count);
            foreach (var kv in HeldMouseButtons)
            {
                if (kv.Value.Owner == InputHoldOwner.Timeslice)
                {
                    updates.Add((kv.Key, kv.Value with { DeadlineUtc = newDeadline }));
                }
            }
            for (int i = 0; i < updates.Count; i++)
            {
                HeldMouseButtons[updates[i].Key] = updates[i].Entry;
            }
        }
    }

    private static void ExtractTimesliceEntriesLocked(
        out List<HeldKeyEntry>? keysToRelease,
        out List<HeldMouseEntry>? buttonsToRelease,
        IReadOnlySet<string>? canonicalFilter = null)
    {
        keysToRelease = null;
        buttonsToRelease = null;

        if (HeldKeys.Count > 0)
        {
            List<KeyRegistryKey>? removeKeys = null;
            foreach (var kv in HeldKeys)
            {
                if (kv.Value.Owner == InputHoldOwner.Timeslice &&
                    (canonicalFilter == null || canonicalFilter.Contains(kv.Value.CanonicalToken)))
                {
                    keysToRelease ??= [];
                    keysToRelease.Add(kv.Value);
                    removeKeys ??= [];
                    removeKeys.Add(kv.Key);
                }
            }
            if (removeKeys != null)
            {
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    HeldKeys.Remove(removeKeys[i]);
                }
            }
        }

        if (HeldMouseButtons.Count > 0)
        {
            List<MouseRegistryKey>? removeBtns = null;
            foreach (var kv in HeldMouseButtons)
            {
                if (kv.Value.Owner == InputHoldOwner.Timeslice &&
                    (canonicalFilter == null || canonicalFilter.Contains(kv.Value.CanonicalToken)))
                {
                    buttonsToRelease ??= [];
                    buttonsToRelease.Add(kv.Value);
                    removeBtns ??= [];
                    removeBtns.Add(kv.Key);
                }
            }
            if (removeBtns != null)
            {
                for (int i = 0; i < removeBtns.Count; i++)
                {
                    HeldMouseButtons.Remove(removeBtns[i]);
                }
            }
        }
    }

    private static void DispatchReleases(
        List<HeldKeyEntry> keysToRelease,
        List<HeldMouseEntry> buttonsToRelease,
        List<string> releasedKeyNames,
        List<string> releasedButtonNames,
        HashSet<int> releasedHardwareVks)
    {
        var hwInputs = new List<NativeMethods.INPUT>();

        // Release non-modifiers first, then modifiers last for clean chord teardown
        foreach (var keyEntry in keysToRelease.OrderBy(static k => IsModifierVk(k.Vk) ? 1 : 0))
        {
            if (keyEntry.IsHardware)
            {
                hwInputs.Add(BuildHardwareKeyUpInput(keyEntry.Vk));
                releasedHardwareVks.Add(keyEntry.Vk);
                releasedKeyNames.Add(keyEntry.KeyLabel);
            }
            else if (keyEntry.TargetHwnd != IntPtr.Zero &&
                     (PostMessageOverride != null || NativeMethods.IsWindow(keyEntry.TargetHwnd)))
            {
                DispatchPostMessage(
                    keyEntry.TargetHwnd,
                    NativeMethods.WM_KEYUP,
                    new IntPtr(keyEntry.Vk),
                    NativeMethods.BuildKeyUpLParam(keyEntry.Vk, InputInjector.IsExtendedKey(keyEntry.Vk)));
                releasedKeyNames.Add(keyEntry.KeyLabel);
            }
            else
            {
                releasedKeyNames.Add(keyEntry.KeyLabel);
            }
        }

        foreach (var btnEntry in buttonsToRelease)
        {
            if (btnEntry.IsHardware)
            {
                hwInputs.Add(BuildHardwareMouseUpInput(btnEntry.Button, btnEntry.ScreenX, btnEntry.ScreenY));
                releasedButtonNames.Add(btnEntry.Button);
            }
            else if (btnEntry.TargetHwnd != IntPtr.Zero &&
                     (PostMessageOverride != null || NativeMethods.IsWindow(btnEntry.TargetHwnd)))
            {
                uint upMsg = btnEntry.Button switch
                {
                    "right" => NativeMethods.WM_RBUTTONUP,
                    "middle" => NativeMethods.WM_MBUTTONUP,
                    _ => NativeMethods.WM_LBUTTONUP
                };
                DispatchPostMessage(btnEntry.TargetHwnd, upMsg, IntPtr.Zero, btnEntry.ClientLParam);
                releasedButtonNames.Add(btnEntry.Button);
            }
            else
            {
                releasedButtonNames.Add(btnEntry.Button);
            }
        }

        if (hwInputs.Count > 0)
        {
            DispatchSendInput([.. hwInputs]);
        }
    }

    internal static void DispatchSendInput(NativeMethods.INPUT[] inputs)
    {
        if (inputs.Length == 0)
        {
            return;
        }

        int inputSize = Marshal.SizeOf<NativeMethods.INPUT>();
        try
        {
            var overrideFn = Volatile.Read(ref SendInputOverride);
            if (overrideFn != null)
            {
                _ = overrideFn((uint)inputs.Length, inputs, inputSize);
            }
            else
            {
                _ = NativeMethods.SendInput((uint)inputs.Length, inputs, inputSize);
            }
        }
        catch
        {
        }
    }

    internal static void DispatchPostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            var overrideFn = Volatile.Read(ref PostMessageOverride);
            if (overrideFn != null)
            {
                _ = overrideFn(hwnd, msg, wParam, lParam);
            }
            else
            {
                _ = NativeMethods.PostMessage(hwnd, msg, wParam, lParam);
            }
        }
        catch
        {
        }
    }

    internal static NativeMethods.INPUT BuildHardwareKeyUpInput(int vk)
    {
        uint scan = InputInjector.GetScanCode(vk);
        uint flags = NativeMethods.KEYEVENTF_SCANCODE | NativeMethods.KEYEVENTF_KEYUP;
        if (InputInjector.IsExtendedKey(vk))
        {
            flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        }

        ushort sendVk = scan == 0 ? (ushort)vk : (ushort)0;
        if (scan == 0)
        {
            flags &= ~NativeMethods.KEYEVENTF_SCANCODE;
        }

        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = sendVk,
                    wScan = (ushort)scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };
    }

    internal static NativeMethods.INPUT BuildHardwareMouseUpInput(string button, int screenX, int screenY)
    {
        uint upFlag = button switch
        {
            "right" => NativeMethods.MOUSEEVENTF_RIGHTUP,
            "middle" => NativeMethods.MOUSEEVENTF_MIDDLEUP,
            _ => NativeMethods.MOUSEEVENTF_LEFTUP
        };

        var (normX, normY, absFlags) = InputInjector.NormalizeScreenPointForSendInput(screenX, screenY);
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = normX,
                    dy = normY,
                    mouseData = 0,
                    dwFlags = upFlag | (absFlags & ~NativeMethods.MOUSEEVENTF_MOVE),
                    time = 0,
                    dwExtraInfo = UIntPtr.Zero
                }
            }
        };
    }

    private static void EnsureTimersRunningLocked()
    {
        if (!_watchdogActive)
        {
            _watchdogActive = true;
            WatchdogTimer.Change(WatchdogIntervalMs, WatchdogIntervalMs);
        }

        if (!_panicPollActive)
        {
            _panicPollActive = true;
            ActivePanicTimer.Change(ActivePanicPollIntervalMs, ActivePanicPollIntervalMs);
        }
    }

    private static void StopTimersIfIdleLocked()
    {
        bool isIdle = HeldKeys.Count == 0 && HeldMouseButtons.Count == 0 && _armedHandoff == null;
        if (isIdle)
        {
            if (_watchdogActive)
            {
                _watchdogActive = false;
                WatchdogTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            if (_panicPollActive)
            {
                _panicPollActive = false;
                ActivePanicTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    internal static bool IsModifierVk(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    internal static string ButtonToTimesliceToken(string normBtn) =>
        normBtn switch
        {
            "right" => "rmb",
            "middle" => "mmb",
            _ => "lmb"
        };

    internal static string NormalizeButtonName(string? button)
    {
        if (string.IsNullOrWhiteSpace(button))
        {
            return "left";
        }

        string norm = button.Trim().ToLowerInvariant();
        return norm switch
        {
            "left" or "right" or "middle" => norm,
            _ => throw new ArgumentException($"Unsupported mouse_button '{button}'. Valid options are: left, right, middle.")
        };
    }

    internal static string FormatVkName(int vk)
    {
        return vk switch
        {
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x5B => "LWin",
            0x5C => "RWin",
            0xA0 => "LShift",
            0xA1 => "RShift",
            0xA2 => "LCtrl",
            0xA3 => "RCtrl",
            0xA4 => "LAlt",
            0xA5 => "RAlt",
            0x0D => "Return",
            0x09 => "Tab",
            0x1B => "Escape",
            0x20 => "Space",
            0x08 => "Backspace",
            0x2E => "Delete",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            >= '0' and <= '9' => ((char)vk).ToString(),
            >= 'A' and <= 'Z' => ((char)vk).ToString(),
            >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
            _ => $"VK_0x{vk:X2}"
        };
    }

    internal static void ResetTestHooks()
    {
        Volatile.Write(ref SendInputOverride, null);
        Volatile.Write(ref PostMessageOverride, null);
        SuppressPhysicalModifierSweepForTests = false;
    }
}
