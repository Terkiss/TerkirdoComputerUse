using System.Collections.Concurrent;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

public enum PanicBrakeState
{
    Armed = 0,
    Tripped = 1,
    Draining = 2
}

public sealed record PanicEmergencyEvent(
    string Event,
    string Chord,
    long TsMs,
    string[] Released,
    string? AbortedOp);

/// <summary>
/// Lock-free edge-triggered physical Ctrl+F12 emergency brake.
/// Polls GetAsyncKeyState MSB (0x8000) ONLY while active synthetic waits, injections, or tracked holds exist
/// (never calling RegisterHotKey or installing WH_KEYBOARD_LL), and enforces synthetic Ctrl+F12 mutual exclusion
/// across all keyboard injection entry points so the agent can never self-trigger panic.
/// </summary>
public static class PanicBrake
{
    public const int VK_CONTROL = 0x11;
    public const int VK_LCONTROL = 0xA2;
    public const int VK_RCONTROL = 0xA3;
    public const int VK_F12 = 0x7B;

    private static int _state = (int)PanicBrakeState.Armed;
    private static long _tripCount;
    private static string? _activeOperation;
    private static readonly ConcurrentDictionary<Guid, Action<PanicEmergencyEvent>> WsBroadcasters = new();

    /// <summary>
    /// Deterministic unit-test seam replacing physical GetAsyncKeyState polling without touching real OS keys.
    /// </summary>
    internal static Func<bool>? ProbeOverride;

    public static PanicBrakeState CurrentState => (PanicBrakeState)Volatile.Read(ref _state);

    public static bool IsTripped => Volatile.Read(ref _state) != (int)PanicBrakeState.Armed;

    internal static long TripCount => Volatile.Read(ref _tripCount);

    public static Guid RegisterBroadcaster(Action<PanicEmergencyEvent> broadcaster)
    {
        var id = Guid.NewGuid();
        WsBroadcasters[id] = broadcaster;
        return id;
    }

    public static void UnregisterBroadcaster(Guid id)
    {
        WsBroadcasters.TryRemove(id, out _);
    }

    internal static ActiveOperationScope EnterOperation(string operationName)
    {
        string? previous = Volatile.Read(ref _activeOperation);
        Volatile.Write(ref _activeOperation, operationName);
        return new ActiveOperationScope(previous);
    }

    internal readonly struct ActiveOperationScope(string? previous) : IDisposable
    {
        public void Dispose()
        {
            Volatile.Write(ref _activeOperation, previous);
        }
    }

    public static bool IsCtrlVk(int vk) =>
        vk is VK_CONTROL or VK_LCONTROL or VK_RCONTROL;

    /// <summary>
    /// Rejects any single-call {0x11, 0xA2, 0xA3} + 0x7B chord AND any split-call where 0x7B is requested
    /// while {0x11, 0xA2, 0xA3} is held in ActiveInputTracker (or vice versa) with 0 OS syscalls.
    /// </summary>
    public static void EnsureNotReservedPanicChord(ReadOnlySpan<int> candidateDownVks)
    {
        if (candidateDownVks.IsEmpty)
        {
            return;
        }

        bool hasCtrlCandidate = false;
        bool hasF12Candidate = false;

        for (int i = 0; i < candidateDownVks.Length; i++)
        {
            int vk = candidateDownVks[i];
            if (IsCtrlVk(vk))
            {
                hasCtrlCandidate = true;
            }
            else if (vk == VK_F12)
            {
                hasF12Candidate = true;
            }
        }

        if (hasCtrlCandidate && hasF12Candidate)
        {
            throw new ReservedChordException(
                "Synthetic 'Ctrl+F12' is reserved exclusively for the physical emergency stop brake and cannot be injected.");
        }

        if (hasF12Candidate && ActiveInputTracker.IsAnyCtrlHeld())
        {
            throw new ReservedChordException(
                "Synthetic 'F12' cannot be injected while Ctrl (0x11/0xA2/0xA3) is synthetically held because 'Ctrl+F12' is reserved for the emergency stop brake.");
        }

        if (hasCtrlCandidate && ActiveInputTracker.IsKeyHeld(VK_F12))
        {
            throw new ReservedChordException(
                "Synthetic 'Ctrl' cannot be injected while F12 (0x7B) is synthetically held because 'Ctrl+F12' is reserved for the emergency stop brake.");
        }
    }

    public static bool IsPhysicalChordPressed()
    {
        var probe = Volatile.Read(ref ProbeOverride);
        if (probe != null)
        {
            return probe();
        }

        try
        {
            ushort ctrlBits = (ushort)((ushort)NativeMethods.GetAsyncKeyState(VK_CONTROL) |
                                       (ushort)NativeMethods.GetAsyncKeyState(VK_LCONTROL) |
                                       (ushort)NativeMethods.GetAsyncKeyState(VK_RCONTROL));
            ushort f12Bits = (ushort)NativeMethods.GetAsyncKeyState(VK_F12);
            return (ctrlBits & 0x8000u) != 0 && (f12Bits & 0x8000u) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Auto-rearms on action entry once physical (Ctrl &amp; F12) are no longer both held;
    /// if still held (or newly pressed on entry), returns false / throws <see cref="EmergencyStoppedException"/> with 0 OS injection syscalls.
    /// </summary>
    public static void EnsureArmedOnActionEntry(string operationName)
    {
        bool pressedNow = IsPhysicalChordPressed();
        int cur = Volatile.Read(ref _state);

        if (cur == (int)PanicBrakeState.Armed)
        {
            if (pressedNow)
            {
                TripInternal(operationName);
                throw new EmergencyStoppedException(
                    $"Emergency stop (Ctrl+F12) triggered prior to '{operationName}'.");
            }
            return;
        }

        // Currently Tripped or Draining
        if (pressedNow)
        {
            throw new EmergencyStoppedException(
                $"Emergency stop (Ctrl+F12) remains physically held; '{operationName}' rejected with 0 syscalls.");
        }

        // Wait briefly if another thread is mid-transition from Draining -> Tripped
        for (int spin = 0; spin < 64 && Volatile.Read(ref _state) == (int)PanicBrakeState.Draining; spin++)
        {
            Thread.SpinWait(16);
        }

        if (!IsPhysicalChordPressed())
        {
            _ = Interlocked.CompareExchange(ref _state, (int)PanicBrakeState.Armed, (int)PanicBrakeState.Tripped);
        }

        if (Volatile.Read(ref _state) != (int)PanicBrakeState.Armed)
        {
            throw new EmergencyStoppedException(
                $"Emergency stop (Ctrl+F12) is still draining; '{operationName}' rejected with 0 syscalls.");
        }
    }

    /// <summary>
    /// Active-only poll invoked inside PrecisionTimer, before SendInput/PostMessage, and by ActiveInputTracker's 16ms hold watchdog.
    /// Returns true if PanicBrake is currently tripped or just tripped on this poll.
    /// </summary>
    public static bool PollAndTripIfPressed(string? operationName = null)
    {
        if (Volatile.Read(ref _state) != (int)PanicBrakeState.Armed)
        {
            return true;
        }

        if (!IsPhysicalChordPressed())
        {
            return false;
        }

        TripInternal(operationName);
        return true;
    }

    private static void TripInternal(string? operationName)
    {
        if (Interlocked.CompareExchange(
                ref _state,
                (int)PanicBrakeState.Draining,
                (int)PanicBrakeState.Armed) != (int)PanicBrakeState.Armed)
        {
            return;
        }

        Interlocked.Increment(ref _tripCount);
        string? effectiveOp = operationName ?? Volatile.Read(ref _activeOperation);
        long tsMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        ReleaseInputsResult released;
        try
        {
            released = ActiveInputTracker.EmergencyReleaseAllFromPanic();
        }
        catch
        {
            released = new ReleaseInputsResult();
        }
        finally
        {
            Volatile.Write(ref _state, (int)PanicBrakeState.Tripped);
        }

        var combined = new List<string>(released.ReleasedKeys.Count + released.ReleasedMouseButtons.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string k in released.ReleasedKeys)
        {
            if (!string.IsNullOrWhiteSpace(k) && seen.Add(k))
            {
                combined.Add(k);
            }
        }
        foreach (string b in released.ReleasedMouseButtons)
        {
            if (!string.IsNullOrWhiteSpace(b) && seen.Add(b))
            {
                combined.Add(b);
            }
        }

        var evt = new PanicEmergencyEvent(
            Event: "emergency_stopped",
            Chord: "Ctrl+F12",
            TsMs: tsMs,
            Released: [.. combined],
            AbortedOp: effectiveOp);

        foreach (var kv in WsBroadcasters)
        {
            try
            {
                kv.Value(evt);
            }
            catch
            {
                // Ignore individual socket enqueue failures
            }
        }
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref ProbeOverride, null);
        Volatile.Write(ref _activeOperation, null);
        Volatile.Write(ref _state, (int)PanicBrakeState.Armed);
    }
}
