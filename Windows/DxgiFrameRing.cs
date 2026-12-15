using System.Runtime.InteropServices;

namespace TerkirdoComputer.Windows;

/// <summary>
/// Pinned Object Heap (POH) BGRA32 desktop frame buffer slot with reference-counted reader lease tracking.
/// Resident slots (0..2) stay warm per monitor session; ephemeral overflow slots (IsResident = false) prevent
/// producer blocking when all 3 resident slots are simultaneously leased across VSync boundaries.
/// </summary>
internal sealed class DxgiFrameSlot
{
    public readonly byte[] Buffer;
    public readonly nint BasePtr;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public bool IsResident { get; }

    public long FrameGeneration;
    private int _refCount;

    public DxgiFrameSlot(int width, int height, bool isResident)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Frame slot width must be > 0.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Frame slot height must be > 0.");
        }

        int byteLength = checked((int)((long)width * height * 4L));
        Width = width;
        Height = height;
        Stride = width * 4;
        IsResident = isResident;
        Buffer = GC.AllocateUninitializedArray<byte>(byteLength, pinned: true);
        BasePtr = Marshal.UnsafeAddrOfPinnedArrayElement(Buffer, 0);
    }

    public int RefCount => Volatile.Read(ref _refCount);

    /// <summary>
    /// Increments the active reader count. MUST be called exclusively while holding the owning ring/DXGI SyncRoot.
    /// </summary>
    public void AddRef()
    {
        Interlocked.Increment(ref _refCount);
    }

    /// <summary>
    /// Lock-free reader release invoked at most once per lease via <see cref="DxgiFrameLease.Dispose"/>.
    /// </summary>
    public void ReleaseRef()
    {
        Interlocked.Decrement(ref _refCount);
    }
}

/// <summary>
/// Stack-only zero-allocation read-only lease over a POH-pinned <see cref="DxgiFrameSlot"/> sub-region.
/// Being a <c>ref struct</c> without interface implementation guarantees 0 heap bytes, 0 boxing,
/// 0 closure capture, and compile-time impossibility of holding a slot across <c>await</c>.
/// </summary>
internal ref struct DxgiFrameLease
{
    private DxgiFrameSlot? _slot;
    private readonly nint _roiPtr;
    private readonly int _roiX;
    private readonly int _roiY;
    private readonly int _roiWidth;
    private readonly int _roiHeight;
    private readonly long _frameGeneration;
    private readonly string _monitorKey;

    internal DxgiFrameLease(
        DxgiFrameSlot slot,
        int roiX,
        int roiY,
        int roiWidth,
        int roiHeight,
        string monitorKey)
    {
        _slot = slot;
        _roiX = roiX;
        _roiY = roiY;
        _roiWidth = roiWidth;
        _roiHeight = roiHeight;
        _frameGeneration = Volatile.Read(ref slot.FrameGeneration);
        _monitorKey = monitorKey;
        _roiPtr = slot.BasePtr + (nint)(((long)roiY * slot.Stride) + ((long)roiX * 4L));
    }

    public readonly bool IsValid => _slot != null;
    public readonly byte[]? Buffer => _slot?.Buffer;
    public readonly nint BasePtr => _slot != null ? _slot.BasePtr : 0;
    public readonly nint RoiPtr => _slot != null ? _roiPtr : 0;
    public readonly int FrameWidth => _slot != null ? _slot.Width : 0;
    public readonly int FrameHeight => _slot != null ? _slot.Height : 0;
    public readonly int Stride => _slot != null ? _slot.Stride : 0;
    public readonly int RoiX => _roiX;
    public readonly int RoiY => _roiY;
    public readonly int RoiWidth => _roiWidth;
    public readonly int RoiHeight => _roiHeight;
    public readonly long FrameGeneration => _slot != null ? _frameGeneration : 0;
    public readonly string MonitorKey => _monitorKey ?? string.Empty;

    public void Dispose() => Interlocked.Exchange(ref _slot, null)?.ReleaseRef();
}

/// <summary>
/// 3-slot lazy resident POH ring with non-blocking ephemeral POH overflow fallback.
/// Enforces immutable <see cref="ActiveSlot"/> semantics: write-target selection strictly excludes
/// <see cref="ActiveSlot"/> and any slot with <c>RefCount &gt; 0</c>, publishing a new monotonic
/// <see cref="GlobalFrameGeneration"/> only after staging readback and alpha normalization succeed.
/// </summary>
internal sealed class DxgiFrameSlotRing
{
    public const int ResidentSlotCapacity = 3;

    private static long _globalFrameGeneration;

    public static long GlobalFrameGeneration => Volatile.Read(ref _globalFrameGeneration);

    public string MonitorKey { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }

    public readonly DxgiFrameSlot?[] RingSlots = new DxgiFrameSlot?[ResidentSlotCapacity];

    private DxgiFrameSlot? _activeSlot;
    private long _surfaceFrameGeneration;
    private long _overflowAllocationCount;
    private bool _detached;

    public DxgiFrameSlotRing(string monitorKey, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(monitorKey))
        {
            throw new ArgumentException("Monitor key cannot be empty.", nameof(monitorKey));
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Ring width must be > 0.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Ring height must be > 0.");
        }

        MonitorKey = monitorKey;
        Width = width;
        Height = height;
        Stride = checked(width * 4);
    }

    public DxgiFrameSlot? ActiveSlot => Volatile.Read(ref _activeSlot);

    public long SurfaceFrameGeneration => Volatile.Read(ref _surfaceFrameGeneration);

    public long OverflowAllocationCount => Volatile.Read(ref _overflowAllocationCount);

    public bool IsDetached => Volatile.Read(ref _detached);

    /// <summary>
    /// Selects a write target under the caller's <c>SyncRoot</c> without touching <see cref="ActiveSlot"/>:
    /// 1. First allocated resident slot where <c>!ReferenceEquals(slot, ActiveSlot) &amp;&amp; slot.RefCount == 0</c>.
    /// 2. First unallocated resident slot (<c>null</c>), lazily allocating on the POH.
    /// 3. Ephemeral POH overflow slot (<c>isResident: false</c>, never rented from unpinned <see cref="FramePool"/>).
    /// </summary>
    public DxgiFrameSlot SelectWriteTargetLocked()
    {
        var currentActive = _activeSlot;

        for (int i = 0; i < ResidentSlotCapacity; i++)
        {
            var candidate = RingSlots[i];
            if (candidate != null &&
                !ReferenceEquals(candidate, currentActive) &&
                candidate.RefCount == 0)
            {
                return candidate;
            }
        }

        for (int i = 0; i < ResidentSlotCapacity; i++)
        {
            if (RingSlots[i] == null)
            {
                var resident = new DxgiFrameSlot(Width, Height, isResident: true);
                RingSlots[i] = resident;
                return resident;
            }
        }

        Interlocked.Increment(ref _overflowAllocationCount);
        return new DxgiFrameSlot(Width, Height, isResident: false);
    }

    /// <summary>
    /// Atomically publishes <paramref name="writtenSlot"/> as <see cref="ActiveSlot"/> with a strictly monotonic
    /// process-wide <c>FrameGeneration &gt;= 1</c>, and increments per-monitor <see cref="SurfaceFrameGeneration"/>
    /// strictly when <paramref name="isSurfaceUpdate"/> is true (<c>LastPresentTime &gt; 0</c>).
    /// Called under <c>SyncRoot</c> strictly after readback succeeds.
    /// </summary>
    public long CommitWriteTargetLocked(DxgiFrameSlot writtenSlot, bool isSurfaceUpdate = true)
    {
        long gen = Interlocked.Increment(ref _globalFrameGeneration);
        if (isSurfaceUpdate)
        {
            Interlocked.Increment(ref _surfaceFrameGeneration);
        }
        Volatile.Write(ref writtenSlot.FrameGeneration, gen);
        Volatile.Write(ref _activeSlot, writtenSlot);
        return gen;
    }

    /// <summary>
    /// Validates staging pitch, copies rows with 1-pass <c>0xFF</c> alpha normalization into a non-active slot,
    /// and publishes <see cref="ActiveSlot"/> only on success. Failed pitch/null source leaves <see cref="ActiveSlot"/>
    /// and <see cref="GlobalFrameGeneration"/> 100% unchanged.
    /// </summary>
    public bool TryPublishStagingFrameLocked(nint srcBase, uint srcRowPitch, bool allowSimd = true, bool isSurfaceUpdate = true)
    {
        if (_detached || srcBase == 0 || srcRowPitch < (uint)Stride)
        {
            return false;
        }

        DxgiFrameSlot targetSlot = SelectWriteTargetLocked();
        DxgiCapture.CopyStagingRowsNormalizeAlpha(
            srcBase,
            srcRowPitch,
            targetSlot.BasePtr,
            Width,
            Height,
            allowSimd);
        GC.KeepAlive(targetSlot.Buffer);
        CommitWriteTargetLocked(targetSlot, isSurfaceUpdate);
        return true;
    }

    /// <summary>
    /// Acquires a reference-counted <see cref="DxgiFrameLease"/> over <see cref="ActiveSlot"/> under <c>SyncRoot</c>.
    /// </summary>
    public bool TryAcquireLeaseLocked(
        int roiX,
        int roiY,
        int roiWidth,
        int roiHeight,
        out DxgiFrameLease lease)
    {
        var slot = _activeSlot;
        if (_detached ||
            slot == null ||
            roiWidth <= 0 ||
            roiHeight <= 0 ||
            roiX < 0 ||
            roiY < 0 ||
            (long)roiX + roiWidth > slot.Width ||
            (long)roiY + roiHeight > slot.Height)
        {
            lease = default;
            return false;
        }

        slot.AddRef();
        lease = new DxgiFrameLease(slot, roiX, roiY, roiWidth, roiHeight, MonitorKey);
        return true;
    }

    /// <summary>
    /// Detaches managed slot references on session teardown without mutating or zeroing any in-flight POH buffer.
    /// </summary>
    public void DetachLocked()
    {
        Volatile.Write(ref _detached, true);
        Volatile.Write(ref _activeSlot, null);
        for (int i = 0; i < ResidentSlotCapacity; i++)
        {
            RingSlots[i] = null;
        }
    }
}

/// <summary>
/// 7-tuple monotonic static-frame cache key (<c>FrameGeneration == 0</c> acts as the never-matching sentinel).
/// Compares <see cref="FrameGeneration"/> first for single-cycle dynamic-frame rejection.
/// </summary>
internal readonly record struct StaticFrameKey(
    string MonitorKey,
    long FrameGeneration,
    int ScreenX,
    int ScreenY,
    int Width,
    int Height,
    string CoordinateSpace)
{
    public bool Equals(StaticFrameKey other) =>
        FrameGeneration == other.FrameGeneration &&
        ScreenX == other.ScreenX &&
        ScreenY == other.ScreenY &&
        Width == other.Width &&
        Height == other.Height &&
        string.Equals(MonitorKey, other.MonitorKey, StringComparison.Ordinal) &&
        string.Equals(CoordinateSpace, other.CoordinateSpace, StringComparison.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(FrameGeneration, ScreenX, ScreenY, Width, Height, MonitorKey, CoordinateSpace);
}
