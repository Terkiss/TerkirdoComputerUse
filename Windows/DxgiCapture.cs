using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

internal readonly record struct MonitorTopologyEntry(
    int Index,
    string DeviceName,
    string RawDisplayName,
    IntPtr MonitorHandle,
    NativeMethods.RECT Bounds,
    bool IsPrimary);

internal sealed class CachedMonitorTopology
{
    public required int MonitorCount { get; init; }
    public required int VirtualX { get; init; }
    public required int VirtualY { get; init; }
    public required int VirtualWidth { get; init; }
    public required int VirtualHeight { get; init; }
    public required long CapturedTimestampTicks { get; init; }
    public required string Signature { get; init; }
    public required MonitorTopologyEntry[] Monitors { get; init; }
    public required DisplayDescriptor[] DisplayDescriptors { get; init; }
}

/// <summary>
/// Zero-dependency pure C# COM VTable DirectX 11 + DXGI 1.2 Multi-Adapter Desktop Duplication engine.
/// Backed by a 3-slot lazy POH ring (<see cref="DxgiFrameSlotRing"/>), 1-pass <see cref="Vector256{T}"/>
/// alpha normalization, 5-metric + 1,000 ms lock-free topology cache, and zero-allocation <see cref="DxgiFrameLease"/>.
/// </summary>
public static unsafe class DxgiCapture
{
    private const int S_OK = 0;
    private const int E_ACCESSDENIED = unchecked((int)0x80070005);
    private const int DXGI_ERROR_INVALID_CALL = unchecked((int)0x887A0001);
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);

    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const int DXGI_MODE_ROTATION_IDENTITY = 1;

    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    private const uint InitialFrameTimeoutMs = 150;
    private const uint SubsequentFrameTimeoutMs = 35;

    private static readonly long TopologyCacheTtlTicks = Stopwatch.Frequency; // Exact 1,000 ms QPC TTL

    private static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    internal static readonly object SyncRoot = new();
    private static readonly Dictionary<string, OutputDuplicationSession> Sessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> UnsupportedCooldownUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan UnsupportedRetryCooldown = TimeSpan.FromSeconds(60);
    private static DateTime _accessDeniedCooldownUntilUtc = DateTime.MinValue;
    private static string _lastTopologySignature = string.Empty;

    private static CachedMonitorTopology? _cachedTopology;
    private static long _enumDisplayMonitorsCallCount;

    internal static long EnumDisplayMonitorsCallCount => Volatile.Read(ref _enumDisplayMonitorsCallCount);

    static DxgiCapture()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAllSessions();
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int DriverType,
        IntPtr Software,
        uint Flags,
        uint* pFeatureLevels,
        uint FeatureLevels,
        uint SDKVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [StructLayout(LayoutKind.Sequential)]
    internal struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public LUID AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public NativeMethods.RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_MODE_DESC
    {
        public uint Width;
        public uint Height;
        public uint RefreshRateNumerator;
        public uint RefreshRateDenominator;
        public uint Format;
        public int ScanlineOrdering;
        public int Scaling;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_OUTDUPL_DESC
    {
        public DXGI_MODE_DESC ModeDesc;
        public int Rotation;
        public int DesktopImageInSystemMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_OUTDUPL_POINTER_POSITION
    {
        public NativeMethods.POINT Position;
        public int Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private sealed class OutputDuplicationSession : IDisposable
    {
        public required string Key { get; init; }
        public required IntPtr MonitorHandle { get; init; }
        public required NativeMethods.RECT Bounds { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required DxgiFrameSlotRing SlotRing { get; init; }
        public IntPtr Device;
        public IntPtr Context;
        public IntPtr Duplication;
        public IntPtr StagingTexture;

        public bool Matches(in MonitorTopologyEntry target) =>
            MonitorHandle == target.MonitorHandle &&
            Bounds.Left == target.Bounds.Left &&
            Bounds.Top == target.Bounds.Top &&
            Bounds.Right == target.Bounds.Right &&
            Bounds.Bottom == target.Bounds.Bottom;

        public void Dispose()
        {
            ComRelease(ref Duplication);
            ComRelease(ref StagingTexture);
            ComRelease(ref Context);
            ComRelease(ref Device);
            SlotRing.DetachLocked();
        }
    }

    internal static void InvalidateTopologyCache()
    {
        Volatile.Write(ref _cachedTopology, null);
    }

    /// <summary>
    /// Returns the shared lock-free monitor topology snapshot keyed by the 5-integer <c>GetSystemMetrics</c> tuple
    /// (<c>SM_CMONITORS</c>, <c>SM_X/Y/CX/CYVIRTUALSCREEN</c>) and a 1,000 ms QPC TTL.
    /// </summary>
    internal static CachedMonitorTopology GetCachedTopology()
    {
        int cMon = NativeMethods.GetSystemMetrics(NativeMethods.SM_CMONITORS);
        int vX = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vY = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        long nowTicks = Stopwatch.GetTimestamp();

        var cached = Volatile.Read(ref _cachedTopology);
        if (cached != null &&
            cached.MonitorCount == cMon &&
            cached.VirtualX == vX &&
            cached.VirtualY == vY &&
            cached.VirtualWidth == vW &&
            cached.VirtualHeight == vH &&
            (ulong)(nowTicks - cached.CapturedTimestampTicks) < (ulong)TopologyCacheTtlTicks)
        {
            return cached;
        }

        return RefreshTopologyCache(cMon, vX, vY, vW, vH);
    }

    private static CachedMonitorTopology RefreshTopologyCache(int cMon, int vX, int vY, int vW, int vH)
    {
        Interlocked.Increment(ref _enumDisplayMonitorsCallCount);

        var rawItems = new List<(bool IsPrimary, string RawName, string TrimName, IntPtr Handle, NativeMethods.RECT Bounds)>(Math.Max(1, cMon));
        int enumCount = 0;

        NativeMethods.MonitorEnumProc proc = (IntPtr hMonitor, IntPtr hdcMonitor, ref NativeMethods.RECT lprcMonitor, IntPtr dwData) =>
        {
            var mi = new NativeMethods.MONITORINFOEX
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
            };
            if (NativeMethods.GetMonitorInfo(hMonitor, ref mi))
            {
                enumCount++;
                bool isPrimary = (mi.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
                string rawName = string.IsNullOrWhiteSpace(mi.szDevice) ? $"DISPLAY{enumCount}" : mi.szDevice;
                string trimName = string.IsNullOrWhiteSpace(mi.szDevice) ? $"DISPLAY{enumCount}" : mi.szDevice.Trim();
                rawItems.Add((isPrimary, rawName, trimName, hMonitor, mi.rcMonitor));
            }
            return true;
        };

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);

        long capturedAt = Stopwatch.GetTimestamp();

        if (rawItems.Count == 0)
        {
            int fallbackW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            int fallbackH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            int safeW = fallbackW > 0 ? fallbackW : 1920;
            int safeH = fallbackH > 0 ? fallbackH : 1080;

            var emptySnapshot = new CachedMonitorTopology
            {
                MonitorCount = cMon,
                VirtualX = vX,
                VirtualY = vY,
                VirtualWidth = vW,
                VirtualHeight = vH,
                CapturedTimestampTicks = capturedAt,
                Signature = "0",
                Monitors = [],
                DisplayDescriptors =
                [
                    new DisplayDescriptor
                    {
                        Index = 1,
                        Name = "DISPLAY1",
                        IsPrimary = true,
                        Bounds = new Frame(0, 0, safeW, safeH)
                    }
                ]
            };

            Volatile.Write(ref _cachedTopology, emptySnapshot);
            return emptySnapshot;
        }

        // Primary display MUST be first in the returned list
        var ordered = rawItems
            .OrderByDescending(x => x.IsPrimary)
            .ToArray();

        var descriptors = new DisplayDescriptor[ordered.Length];
        var validMonitors = new List<MonitorTopologyEntry>(ordered.Length);
        var sigBuilder = new System.Text.StringBuilder(ordered.Length * 48);
        sigBuilder.Append(ordered.Length);

        for (int i = 0; i < ordered.Length; i++)
        {
            var item = ordered[i];
            int idx = i + 1;
            int w = item.Bounds.Right - item.Bounds.Left;
            int h = item.Bounds.Bottom - item.Bounds.Top;

            descriptors[i] = new DisplayDescriptor
            {
                Index = idx,
                Name = item.RawName,
                IsPrimary = item.IsPrimary,
                Bounds = new Frame(item.Bounds.Left, item.Bounds.Top, w, h)
            };

            if (w > 0 && h > 0)
            {
                validMonitors.Add(new MonitorTopologyEntry(
                    idx,
                    item.TrimName,
                    item.RawName,
                    item.Handle,
                    item.Bounds,
                    item.IsPrimary));

                sigBuilder.Append('|')
                    .Append(item.TrimName)
                    .Append(':')
                    .Append(item.Bounds.Left).Append(',')
                    .Append(item.Bounds.Top).Append(',')
                    .Append(item.Bounds.Right).Append(',')
                    .Append(item.Bounds.Bottom);
            }
        }

        var snapshot = new CachedMonitorTopology
        {
            MonitorCount = cMon,
            VirtualX = vX,
            VirtualY = vY,
            VirtualWidth = vW,
            VirtualHeight = vH,
            CapturedTimestampTicks = capturedAt,
            Signature = sigBuilder.ToString(),
            Monitors = validMonitors.ToArray(),
            DisplayDescriptors = descriptors
        };

        Volatile.Write(ref _cachedTopology, snapshot);
        return snapshot;
    }

    public static bool IsDisabledByEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable("OPEN_COMPUTER_USE_DISABLE_DXGI");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    /// <summary>
    /// Checks whether DXGI Desktop Duplication is enabled and supported on at least one attached desktop output.
    /// </summary>
    public static bool IsSupported()
    {
        if (IsDisabledByEnvironment())
        {
            return false;
        }

        try
        {
            var topology = GetCachedTopology();
            if (topology.Monitors.Length == 0)
            {
                return false;
            }

            lock (SyncRoot)
            {
                RefreshTopologyStateLocked(topology);
                if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
                {
                    return false;
                }

                for (int i = 0; i < topology.Monitors.Length; i++)
                {
                    var session = GetOrCreateSessionLocked(in topology.Monitors[i], ignoreCooldown: true);
                    if (session != null)
                    {
                        return true;
                    }
                    if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
                    {
                        return false;
                    }
                }
            }
        }
        catch
        {
            // Fall through to false
        }

        return false;
    }

    /// <summary>
    /// Resolves the attached monitor having maximum intersection area with <paramref name="hwnd"/>
    /// (falling back to <c>MonitorFromWindow(MONITOR_DEFAULTTONEAREST)</c> if the window is currently minimized).
    /// </summary>
    internal static bool TryResolveDominantMonitorForWindow(IntPtr hwnd, out MonitorTopologyEntry monitor)
    {
        monitor = default;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        var topology = GetCachedTopology();
        var monitors = topology.Monitors;
        if (monitors.Length == 0)
        {
            return false;
        }

        if (!NativeMethods.IsIconic(hwnd) &&
            NativeMethods.GetWindowRect(hwnd, out var winRect) &&
            winRect.Right > winRect.Left &&
            winRect.Bottom > winRect.Top)
        {
            long bestArea = 0;
            int bestIdx = -1;

            for (int i = 0; i < monitors.Length; i++)
            {
                ref readonly var mon = ref monitors[i];
                int il = Math.Max(winRect.Left, mon.Bounds.Left);
                int it = Math.Max(winRect.Top, mon.Bounds.Top);
                int ir = Math.Min(winRect.Right, mon.Bounds.Right);
                int ib = Math.Min(winRect.Bottom, mon.Bounds.Bottom);
                if (ir > il && ib > it)
                {
                    long area = (long)(ir - il) * (ib - it);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx >= 0)
            {
                monitor = monitors[bestIdx];
                return true;
            }
        }

        IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon != IntPtr.Zero)
        {
            for (int i = 0; i < monitors.Length; i++)
            {
                if (monitors[i].MonitorHandle == hMon)
                {
                    monitor = monitors[i];
                    return true;
                }
            }
        }

        monitor = monitors[0];
        return true;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    internal static bool TryResolveMonitorByDisplay(string? display, out MonitorTopologyEntry monitor)
    {
        monitor = default;
        var topology = GetCachedTopology();
        var monitors = topology.Monitors;
        if (monitors.Length == 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(display) || string.Equals(display.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            monitor = monitors[0];
            return true;
        }

        string norm = display.Trim();
        if (int.TryParse(norm, out int dispIdx))
        {
            for (int i = 0; i < monitors.Length; i++)
            {
                if (monitors[i].Index == dispIdx)
                {
                    monitor = monitors[i];
                    return true;
                }
            }
        }

        for (int i = 0; i < monitors.Length; i++)
        {
            if (string.Equals(monitors[i].DeviceName, norm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(monitors[i].RawDisplayName, norm, StringComparison.OrdinalIgnoreCase))
            {
                monitor = monitors[i];
                return true;
            }
        }

        return false;
    }

    internal static bool TrySampleMonitorSurfaceBaseline(in MonitorTopologyEntry monitor, out long preSurfaceGen)
    {
        preSurfaceGen = 0;
        if (IsDisabledByEnvironment())
        {
            return false;
        }

        var topology = GetCachedTopology();
        lock (SyncRoot)
        {
            RefreshTopologyStateLocked(topology);
            if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
            {
                return false;
            }

            var session = GetOrCreateSessionLocked(in monitor, ignoreCooldown: false);
            if (session == null)
            {
                return false;
            }

            // Non-blocking 0ms drain of any already-queued pre-focus desktop frame so post-focus pump only counts new frames
            _ = TryPumpSingleSurfaceSliceLocked(session, 0u);
            preSurfaceGen = session.SlotRing.SurfaceFrameGeneration;
            return true;
        }
    }

    /// <summary>
    /// Actively pumps <c>IDXGIOutputDuplication::AcquireNextFrame</c> for at most <paramref name="timeoutMs"/> (&lt;= 16ms)
    /// under <see cref="SyncRoot"/> and releases <see cref="SyncRoot"/> immediately on return.
    /// Increments <see cref="DxgiFrameSlotRing.SurfaceFrameGeneration"/> ONLY when <c>LastPresentTime &gt; 0</c>.
    /// </summary>
    internal static bool TryPumpMonitorSurfaceGeneration(string monitorKey, uint timeoutMs, out long currentSurfaceGen)
    {
        currentSurfaceGen = 0;
        if (IsDisabledByEnvironment() || string.IsNullOrWhiteSpace(monitorKey))
        {
            return false;
        }

        var topology = GetCachedTopology();
        var monitors = topology.Monitors;
        int matchedIndex = -1;
        for (int i = 0; i < monitors.Length; i++)
        {
            if (string.Equals(monitors[i].DeviceName, monitorKey, StringComparison.OrdinalIgnoreCase))
            {
                matchedIndex = i;
                break;
            }
        }

        if (matchedIndex < 0)
        {
            return false;
        }

        uint clampedTimeout = Math.Clamp(timeoutMs, 0u, 16u);
        ref readonly var targetMon = ref monitors[matchedIndex];

        lock (SyncRoot)
        {
            RefreshTopologyStateLocked(topology);
            if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
            {
                return false;
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                var session = GetOrCreateSessionLocked(in targetMon, ignoreCooldown: attempt > 0);
                if (session == null)
                {
                    return false;
                }

                var status = TryPumpSingleSurfaceSliceLocked(session, clampedTimeout);
                if (status == FrameCaptureStatus.SessionLost)
                {
                    InvalidateTopologyCache();
                    RemoveAndDisposeSessionLocked(targetMon.DeviceName);
                    continue;
                }

                if (status == FrameCaptureStatus.Failed)
                {
                    return false;
                }

                currentSurfaceGen = session.SlotRing.SurfaceFrameGeneration;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Acquires a zero-allocation POH <see cref="DxgiFrameLease"/> if and only if <c>[screenX, screenY, screenX + width, screenY + height]</c>
    /// lies 100% within a single attached DXGI monitor's bounds (4-edge containment) and, when <paramref name="targetHwnd"/>
    /// is non-zero, is unoccluded in Z-order and not DWM-cloaked.
    /// </summary>
    internal static bool TryAcquireRegionLease(
        int screenX,
        int screenY,
        int width,
        int height,
        IntPtr targetHwnd,
        uint? subsequentTimeoutOverrideMs,
        out DxgiFrameLease lease)
    {
        lease = default;
        if (width <= 0 || height <= 0 || IsDisabledByEnvironment())
        {
            return false;
        }

        long reqRight = (long)screenX + width;
        long reqBottom = (long)screenY + height;
        if (reqRight > int.MaxValue || reqBottom > int.MaxValue)
        {
            return false;
        }

        if (targetHwnd != IntPtr.Zero && (!NativeMethods.IsWindow(targetHwnd) || NativeMethods.IsIconic(targetHwnd)))
        {
            return false;
        }

        var topology = GetCachedTopology();
        var monitors = topology.Monitors;
        if (monitors.Length == 0)
        {
            return false;
        }

        int matchedIndex = -1;
        for (int i = 0; i < monitors.Length; i++)
        {
            ref readonly var mon = ref monitors[i];
            if (screenX >= mon.Bounds.Left &&
                screenY >= mon.Bounds.Top &&
                reqRight <= mon.Bounds.Right &&
                reqBottom <= mon.Bounds.Bottom)
            {
                matchedIndex = i;
                break;
            }
        }

        if (matchedIndex < 0)
        {
            return false;
        }

        ref readonly var targetMonitor = ref monitors[matchedIndex];

        // On 0ms fast-nonblocking polls, avoid redundant Z-order + DwmGetWindowAttribute(DWMWA_CLOAKED) IPC walks
        // when this monitor is already in unsupported/access-denied DXGI cooldown and has no live session.
        if (subsequentTimeoutOverrideMs is 0u)
        {
            lock (SyncRoot)
            {
                RefreshTopologyStateLocked(topology);
                if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
                {
                    return false;
                }

                if (!Sessions.ContainsKey(targetMonitor.DeviceName) &&
                    UnsupportedCooldownUntilUtc.TryGetValue(targetMonitor.DeviceName, out var cdUntil) &&
                    DateTime.UtcNow < cdUntil)
                {
                    return false;
                }
            }
        }

        if (targetHwnd != IntPtr.Zero)
        {
            if (!ScreenCapture.IsRectUnoccludedInZOrder(targetHwnd, screenX, screenY, (int)reqRight, (int)reqBottom) ||
                NativeMethods.IsCloaked(targetHwnd))
            {
                return false;
            }
        }

        lock (SyncRoot)
        {
            RefreshTopologyStateLocked(topology);
            if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
            {
                return false;
            }

            if (!TryCaptureMonitorSlotLocked(in targetMonitor, subsequentTimeoutOverrideMs, out var session) || session == null)
            {
                return false;
            }

            int roiX = screenX - session.Bounds.Left;
            int roiY = screenY - session.Bounds.Top;
            return session.SlotRing.TryAcquireLeaseLocked(roiX, roiY, width, height, out lease);
        }
    }

    /// <summary>
    /// Captures an arbitrary virtual-screen rectangle (single monitor, multi-monitor virtual desktop, or window bounds)
    /// using DXGI Desktop Duplication for all supported GPU outputs and per-subrect GDI fallback for virtual adapters.
    /// Blits from reference-counted POH slots strictly outside <see cref="SyncRoot"/>.
    /// </summary>
    public static bool TryCaptureRegion(
        int x,
        int y,
        int width,
        int height,
        out Bitmap? bitmap,
        uint? subsequentTimeoutOverrideMs = null)
    {
        bitmap = null;
        if (width <= 0 || height <= 0 || IsDisabledByEnvironment())
        {
            return false;
        }

        long reqRightLong = (long)x + width;
        long reqBottomLong = (long)y + height;
        if (reqRightLong > int.MaxValue || reqBottomLong > int.MaxValue)
        {
            return false;
        }

        var topology = GetCachedTopology();
        var monitors = topology.Monitors;
        if (monitors.Length == 0)
        {
            return false;
        }

        int reqLeft = x;
        int reqTop = y;
        int reqRight = (int)reqRightLong;
        int reqBottom = (int)reqBottomLong;

        // Fast path: single-monitor 4-edge containment blits via stack DxgiFrameLease completely outside SyncRoot
        for (int i = 0; i < monitors.Length; i++)
        {
            ref readonly var mon = ref monitors[i];
            if (reqLeft >= mon.Bounds.Left &&
                reqTop >= mon.Bounds.Top &&
                reqRight <= mon.Bounds.Right &&
                reqBottom <= mon.Bounds.Bottom)
            {
                DxgiFrameLease singleLease = default;
                bool singleAcquired = false;
                lock (SyncRoot)
                {
                    RefreshTopologyStateLocked(topology);
                    if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
                    {
                        return false;
                    }

                    if (TryCaptureMonitorSlotLocked(in mon, subsequentTimeoutOverrideMs, out var session) && session != null)
                    {
                        singleAcquired = session.SlotRing.TryAcquireLeaseLocked(
                            reqLeft - session.Bounds.Left,
                            reqTop - session.Bounds.Top,
                            width,
                            height,
                            out singleLease);
                    }
                }

                if (!singleAcquired)
                {
                    return false;
                }

                using (singleLease)
                {
                    var singleBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    try
                    {
                        BlitFromPinnedPointer(
                            singleLease.RoiPtr,
                            singleLease.Stride,
                            singleBmp,
                            dstX: 0,
                            dstY: 0,
                            copyWidth: width,
                            copyHeight: height);
                        GC.KeepAlive(singleLease.Buffer);
                        bitmap = singleBmp;
                        return true;
                    }
                    catch
                    {
                        singleBmp.Dispose();
                        bitmap = null;
                        return false;
                    }
                }
            }
        }

        // Multi-monitor or partial virtual-screen intersection path
        var intersecting = new List<(MonitorTopologyEntry Monitor, NativeMethods.RECT Intersection)>(monitors.Length);
        for (int i = 0; i < monitors.Length; i++)
        {
            var mon = monitors[i];
            int il = Math.Max(reqLeft, mon.Bounds.Left);
            int it = Math.Max(reqTop, mon.Bounds.Top);
            int ir = Math.Min(reqRight, mon.Bounds.Right);
            int ib = Math.Min(reqBottom, mon.Bounds.Bottom);
            if (ir > il && ib > it)
            {
                intersecting.Add((mon, new NativeMethods.RECT
                {
                    Left = il,
                    Top = it,
                    Right = ir,
                    Bottom = ib
                }));
            }
        }

        if (intersecting.Count == 0)
        {
            return false;
        }

        var leasedSlices = new List<(DxgiFrameSlot Slot, NativeMethods.RECT MonitorBounds, NativeMethods.RECT Intersection)>(intersecting.Count);
        var gdiFallbackRects = new List<NativeMethods.RECT>();

        try
        {
            lock (SyncRoot)
            {
                RefreshTopologyStateLocked(topology);
                if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
                {
                    return false;
                }

                foreach (var (monitor, inter) in intersecting)
                {
                    if (TryCaptureMonitorSlotLocked(in monitor, subsequentTimeoutOverrideMs, out var session) &&
                        session?.SlotRing.ActiveSlot is { } activeSlot)
                    {
                        activeSlot.AddRef();
                        leasedSlices.Add((activeSlot, session.Bounds, inter));
                    }
                    else
                    {
                        gdiFallbackRects.Add(inter);
                    }
                }
            }

            if (leasedSlices.Count == 0)
            {
                return false;
            }

            var resultBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                bool coversFullTarget = intersecting.Count == 1 &&
                                        (intersecting[0].Intersection.Right - intersecting[0].Intersection.Left) == width &&
                                        (intersecting[0].Intersection.Bottom - intersecting[0].Intersection.Top) == height;
                if (!coversFullTarget)
                {
                    using var clearGraphics = Graphics.FromImage(resultBitmap);
                    clearGraphics.Clear(Color.Black);
                }

                foreach (var (slot, monBounds, inter) in leasedSlices)
                {
                    int srcX = inter.Left - monBounds.Left;
                    int srcY = inter.Top - monBounds.Top;
                    int copyW = inter.Right - inter.Left;
                    int copyH = inter.Bottom - inter.Top;
                    if (srcX >= 0 && srcY >= 0 && srcX + copyW <= slot.Width && srcY + copyH <= slot.Height)
                    {
                        nint slicePtr = slot.BasePtr + (nint)(((long)srcY * slot.Stride) + ((long)srcX * 4L));
                        BlitFromPinnedPointer(
                            slicePtr,
                            slot.Stride,
                            resultBitmap,
                            dstX: inter.Left - reqLeft,
                            dstY: inter.Top - reqTop,
                            copyWidth: copyW,
                            copyHeight: copyH);
                        GC.KeepAlive(slot.Buffer);
                    }
                }

                if (gdiFallbackRects.Count > 0)
                {
                    using var graphics = Graphics.FromImage(resultBitmap);
                    foreach (var inter in gdiFallbackRects)
                    {
                        int copyW = inter.Right - inter.Left;
                        int copyH = inter.Bottom - inter.Top;
                        int dstX = inter.Left - reqLeft;
                        int dstY = inter.Top - reqTop;
                        graphics.CopyFromScreen(inter.Left, inter.Top, dstX, dstY, new Size(copyW, copyH), CopyPixelOperation.SourceCopy);
                    }
                }

                bitmap = resultBitmap;
                return true;
            }
            catch
            {
                resultBitmap.Dispose();
                bitmap = null;
                return false;
            }
        }
        finally
        {
            for (int i = 0; i < leasedSlices.Count; i++)
            {
                leasedSlices[i].Slot.ReleaseRef();
            }
        }
    }

    public static void DisposeAllSessions()
    {
        InvalidateTopologyCache();
        lock (SyncRoot)
        {
            foreach (var session in Sessions.Values)
            {
                session.Dispose();
            }
            Sessions.Clear();
            UnsupportedCooldownUntilUtc.Clear();
            _accessDeniedCooldownUntilUtc = DateTime.MinValue;
            _lastTopologySignature = string.Empty;
        }
    }

    /// <summary>
    /// 1-pass staging-to-POH copy and forced <c>0xFF</c> alpha normalization using <see cref="Vector256{T}"/> AVX2/SIMD
    /// (8 pixels per 32-byte vector) with scalar <c>ulong</c>/<c>uint</c> tail. Never reads row padding beyond <c>width * 4</c>.
    /// </summary>
    internal static void CopyStagingRowsNormalizeAlpha(
        nint srcBase,
        uint srcRowPitch,
        nint dstBase,
        int width,
        int height,
        bool allowSimd = true)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        int dstStride = checked(width * 4);
        if (srcRowPitch < (uint)dstStride)
        {
            throw new ArgumentOutOfRangeException(nameof(srcRowPitch), "Source RowPitch cannot be smaller than destination stride.");
        }

        byte* pSrcBase = (byte*)srcBase;
        byte* pDstBase = (byte*)dstBase;
        bool useSimd = allowSimd && Vector256.IsHardwareAccelerated && BitConverter.IsLittleEndian;
        Vector256<byte> alphaMask = Vector256.Create(0xFF000000u).AsByte();

        for (int row = 0; row < height; row++)
        {
            byte* srcRow = pSrcBase + ((nuint)row * srcRowPitch);
            byte* dstRow = pDstBase + ((nuint)row * (nuint)dstStride);
            int x = 0;

            if (useSimd)
            {
                for (; x + 32 <= dstStride; x += 32)
                {
                    Vector256<byte> vec = Vector256.LoadUnsafe(ref srcRow[x]);
                    Vector256.StoreUnsafe(Vector256.BitwiseOr(vec, alphaMask), ref dstRow[x]);
                }
            }

            if (BitConverter.IsLittleEndian)
            {
                for (; x + 8 <= dstStride; x += 8)
                {
                    ulong pair = Unsafe.ReadUnaligned<ulong>(srcRow + x);
                    Unsafe.WriteUnaligned(dstRow + x, pair | 0xFF000000_FF000000UL);
                }

                for (; x + 4 <= dstStride; x += 4)
                {
                    uint px = Unsafe.ReadUnaligned<uint>(srcRow + x);
                    Unsafe.WriteUnaligned(dstRow + x, px | 0xFF000000u);
                }
            }
            else
            {
                for (; x + 4 <= dstStride; x += 4)
                {
                    dstRow[x] = srcRow[x];
                    dstRow[x + 1] = srcRow[x + 1];
                    dstRow[x + 2] = srcRow[x + 2];
                    dstRow[x + 3] = 0xFF;
                }
            }
        }
    }

    private static void RefreshTopologyStateLocked(CachedMonitorTopology topology)
    {
        if (!string.Equals(_lastTopologySignature, topology.Signature, StringComparison.Ordinal))
        {
            _lastTopologySignature = topology.Signature;
            UnsupportedCooldownUntilUtc.Clear();
            _accessDeniedCooldownUntilUtc = DateTime.MinValue;
        }
    }

    private static bool TryCaptureMonitorSlotLocked(
        in MonitorTopologyEntry monitor,
        uint? subsequentTimeoutOverrideMs,
        out OutputDuplicationSession? activeSession)
    {
        activeSession = null;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            // Never bypass unsupported/access cooldown on 0ms fast-nonblocking polls so 120Hz loops never thrash D3D11 device creation
            bool bypassCooldown = attempt > 0 && subsequentTimeoutOverrideMs is not 0u;
            var session = GetOrCreateSessionLocked(in monitor, ignoreCooldown: bypassCooldown);
            if (session == null)
            {
                return false;
            }

            var status = AcquireOrReuseFrameLocked(session, subsequentTimeoutOverrideMs);
            if (status == FrameCaptureStatus.Success && session.SlotRing.ActiveSlot != null)
            {
                activeSession = session;
                return true;
            }

            if (status == FrameCaptureStatus.SessionLost)
            {
                InvalidateTopologyCache();
                RemoveAndDisposeSessionLocked(monitor.DeviceName);
                if (subsequentTimeoutOverrideMs is 0u)
                {
                    return false;
                }
                continue;
            }

            // ColdWaitTimeout or UnsupportedFormat: keep session alive for next frame if valid, fall back to GDI now
            return false;
        }

        return false;
    }

    private enum FrameCaptureStatus
    {
        Success,
        ColdWaitTimeout,
        SessionLost,
        Failed
    }

    private static FrameCaptureStatus AcquireOrReuseFrameLocked(
        OutputDuplicationSession session,
        uint? subsequentTimeoutOverrideMs = null)
    {
        bool isCold = session.SlotRing.ActiveSlot == null;
        uint timeoutMs = isCold
            ? (subsequentTimeoutOverrideMs.HasValue
                ? Math.Min(InitialFrameTimeoutMs, subsequentTimeoutOverrideMs.Value)
                : InitialFrameTimeoutMs)
            : (subsequentTimeoutOverrideMs ?? SubsequentFrameTimeoutMs);

        // Allow up to 2 iterations in case the first returned frame is a cursor-only metadata update (LastPresentTime == 0);
        // when subsequentTimeoutOverrideMs == 0u (fastNonBlocking), keep pass 1 non-blocking (0u) as well so 120Hz loops never stall.
        for (int pass = 0; pass < 2; pass++)
        {
            uint fallbackPassTimeout = isCold ? 35u : 15u;
            uint effectiveTimeout = pass == 0
                ? timeoutMs
                : (subsequentTimeoutOverrideMs.HasValue
                    ? Math.Min(fallbackPassTimeout, subsequentTimeoutOverrideMs.Value)
                    : fallbackPassTimeout);
            int hr = DuplicationAcquireNextFrame(session.Duplication, effectiveTimeout, out var frameInfo, out IntPtr desktopResource);

            if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            {
                return session.SlotRing.ActiveSlot != null
                    ? FrameCaptureStatus.Success
                    : FrameCaptureStatus.ColdWaitTimeout;
            }

            if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
            {
                ComRelease(ref desktopResource);
                return FrameCaptureStatus.SessionLost;
            }

            if (hr < 0)
            {
                ComRelease(ref desktopResource);
                return FrameCaptureStatus.Failed;
            }

            // hr == S_OK: frame lock is held; MUST call ReleaseFrame before returning or acquiring again
            bool copied = false;
            bool cursorOnly = frameInfo.LastPresentTime == 0;
            bool mismatchOrInvalid = false;

            try
            {
                if (desktopResource != IntPtr.Zero && (!cursorOnly || isCold))
                {
                    int qiHr = ComQueryInterface(desktopResource, in IID_ID3D11Texture2D, out IntPtr gpuTexture);
                    if (qiHr >= 0 && gpuTexture != IntPtr.Zero)
                    {
                        try
                        {
                            Texture2DGetDesc(gpuTexture, out var texDesc);
                            if (texDesc.Width != (uint)session.Width || texDesc.Height != (uint)session.Height)
                            {
                                mismatchOrInvalid = true;
                            }
                            else if (texDesc.Format == DXGI_FORMAT_B8G8R8A8_UNORM)
                            {
                                ContextCopyResource(session.Context, session.StagingTexture, gpuTexture);
                                copied = true;
                            }
                            else
                            {
                                return FrameCaptureStatus.Failed;
                            }
                        }
                        finally
                        {
                            ComRelease(ref gpuTexture);
                        }
                    }
                }
            }
            finally
            {
                ComRelease(ref desktopResource);
                _ = DuplicationReleaseFrame(session.Duplication);
            }

            if (mismatchOrInvalid)
            {
                return FrameCaptureStatus.SessionLost;
            }

            if (copied)
            {
                bool isSurfaceCommit = frameInfo.LastPresentTime > 0;
                if (!ReadStagingTextureIntoSlotLocked(
                        session,
                        requireNonZeroWhenColdCursorOnly: isCold && cursorOnly,
                        isSurfaceUpdate: isSurfaceCommit))
                {
                    if (isCold && cursorOnly && pass == 0)
                    {
                        continue;
                    }
                    return session.SlotRing.ActiveSlot != null ? FrameCaptureStatus.Success : FrameCaptureStatus.ColdWaitTimeout;
                }
                return FrameCaptureStatus.Success;
            }

            if (cursorOnly && pass == 0)
            {
                continue;
            }

            return session.SlotRing.ActiveSlot != null
                ? FrameCaptureStatus.Success
                : FrameCaptureStatus.ColdWaitTimeout;
        }

        return session.SlotRing.ActiveSlot != null
            ? FrameCaptureStatus.Success
            : FrameCaptureStatus.ColdWaitTimeout;
    }

    private static FrameCaptureStatus TryPumpSingleSurfaceSliceLocked(
        OutputDuplicationSession session,
        uint timeoutMs)
    {
        int hr = DuplicationAcquireNextFrame(session.Duplication, timeoutMs, out var frameInfo, out IntPtr desktopResource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            return FrameCaptureStatus.Success;
        }

        if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
        {
            ComRelease(ref desktopResource);
            return FrameCaptureStatus.SessionLost;
        }

        if (hr < 0)
        {
            ComRelease(ref desktopResource);
            return FrameCaptureStatus.Failed;
        }

        bool copied = false;
        bool isSurfaceUpdate = frameInfo.LastPresentTime > 0;
        bool mismatchOrInvalid = false;

        try
        {
            if (desktopResource != IntPtr.Zero && isSurfaceUpdate)
            {
                int qiHr = ComQueryInterface(desktopResource, in IID_ID3D11Texture2D, out IntPtr gpuTexture);
                if (qiHr >= 0 && gpuTexture != IntPtr.Zero)
                {
                    try
                    {
                        Texture2DGetDesc(gpuTexture, out var texDesc);
                        if (texDesc.Width != (uint)session.Width || texDesc.Height != (uint)session.Height)
                        {
                            mismatchOrInvalid = true;
                        }
                        else if (texDesc.Format == DXGI_FORMAT_B8G8R8A8_UNORM)
                        {
                            ContextCopyResource(session.Context, session.StagingTexture, gpuTexture);
                            copied = true;
                        }
                        else
                        {
                            return FrameCaptureStatus.Failed;
                        }
                    }
                    finally
                    {
                        ComRelease(ref gpuTexture);
                    }
                }
            }
        }
        finally
        {
            ComRelease(ref desktopResource);
            _ = DuplicationReleaseFrame(session.Duplication);
        }

        if (mismatchOrInvalid)
        {
            return FrameCaptureStatus.SessionLost;
        }

        if (copied)
        {
            _ = ReadStagingTextureIntoSlotLocked(session, requireNonZeroWhenColdCursorOnly: false, isSurfaceUpdate: true);
        }

        return FrameCaptureStatus.Success;
    }

    private static bool ReadStagingTextureIntoSlotLocked(
        OutputDuplicationSession session,
        bool requireNonZeroWhenColdCursorOnly,
        bool isSurfaceUpdate = true)
    {
        int mapHr = ContextMap(session.Context, session.StagingTexture, 0, D3D11_MAP_READ, 0, out var mapped);
        if (mapHr < 0 || mapped.pData == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            int width = session.Width;
            int height = session.Height;
            int dstStride = width * 4;
            if (mapped.RowPitch < (uint)dstStride)
            {
                return false;
            }

            if (requireNonZeroWhenColdCursorOnly)
            {
                bool hasAnyColor = false;
                byte* probeBase = (byte*)mapped.pData;
                int stepY = Math.Max(1, height / 16);
                int stepX = Math.Max(1, width / 16);
                for (int py = 0; py < height && !hasAnyColor; py += stepY)
                {
                    byte* row = probeBase + ((nuint)py * mapped.RowPitch);
                    for (int px = 0; px < width; px += stepX)
                    {
                        int off = px * 4;
                        if (row[off] != 0 || row[off + 1] != 0 || row[off + 2] != 0)
                        {
                            hasAnyColor = true;
                            break;
                        }
                    }
                }

                if (!hasAnyColor)
                {
                    return false;
                }
            }

            return session.SlotRing.TryPublishStagingFrameLocked(
                mapped.pData,
                mapped.RowPitch,
                allowSimd: true,
                isSurfaceUpdate: isSurfaceUpdate);
        }
        finally
        {
            ContextUnmap(session.Context, session.StagingTexture, 0);
        }
    }

    private static void BlitFromPinnedPointer(
        nint srcRoiPtr,
        int srcStride,
        Bitmap dstBitmap,
        int dstX,
        int dstY,
        int copyWidth,
        int copyHeight)
    {
        if (copyWidth <= 0 || copyHeight <= 0 || srcRoiPtr == 0)
        {
            return;
        }

        long rowBytesLong = (long)copyWidth * 4L;
        var lockRect = new Rectangle(dstX, dstY, copyWidth, copyHeight);
        var bmpData = dstBitmap.LockBits(lockRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* srcBase = (byte*)srcRoiPtr;
            byte* dstBase = (byte*)bmpData.Scan0;
            for (int row = 0; row < copyHeight; row++)
            {
                byte* srcRow = srcBase + ((long)row * srcStride);
                byte* dstRow = dstBase + ((long)row * bmpData.Stride);
                Buffer.MemoryCopy(srcRow, dstRow, rowBytesLong, rowBytesLong);
            }
        }
        finally
        {
            dstBitmap.UnlockBits(bmpData);
        }
    }

    private static OutputDuplicationSession? GetOrCreateSessionLocked(in MonitorTopologyEntry monitor, bool ignoreCooldown)
    {
        if (Sessions.TryGetValue(monitor.DeviceName, out var existing))
        {
            if (existing.Matches(in monitor))
            {
                return existing;
            }
            RemoveAndDisposeSessionLocked(monitor.DeviceName);
        }

        if (DateTime.UtcNow < _accessDeniedCooldownUntilUtc)
        {
            return null;
        }

        if (!ignoreCooldown &&
            UnsupportedCooldownUntilUtc.TryGetValue(monitor.DeviceName, out var cooldownUntil) &&
            DateTime.UtcNow < cooldownUntil)
        {
            return null;
        }

        var created = CreateSessionForMonitor(in monitor, out bool accessDenied);
        if (created != null)
        {
            UnsupportedCooldownUntilUtc.Remove(monitor.DeviceName);
            Sessions[monitor.DeviceName] = created;
            return created;
        }

        DateTime expiry = DateTime.UtcNow.Add(UnsupportedRetryCooldown);
        UnsupportedCooldownUntilUtc[monitor.DeviceName] = expiry;
        if (accessDenied)
        {
            _accessDeniedCooldownUntilUtc = expiry;
        }
        return null;
    }

    private static void RemoveAndDisposeSessionLocked(string key)
    {
        if (Sessions.Remove(key, out var existing))
        {
            existing.Dispose();
        }
    }

    private static OutputDuplicationSession? CreateSessionForMonitor(in MonitorTopologyEntry target, out bool accessDenied)
    {
        accessDenied = false;
        int hrFactory = CreateDXGIFactory1(in IID_IDXGIFactory1, out IntPtr factory);
        if (hrFactory < 0 || factory == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                int hrAdapter = FactoryEnumAdapters1(factory, adapterIndex, out IntPtr adapter);
                if (hrAdapter == DXGI_ERROR_NOT_FOUND || hrAdapter < 0 || adapter == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    if (AdapterGetDesc1(adapter, out var adapterDesc) >= 0 && (adapterDesc.Flags & 2u) != 0)
                    {
                        // Skip DXGI_ADAPTER_FLAG_SOFTWARE (Microsoft Basic Render Driver WARP adapter)
                        continue;
                    }

                    for (uint outputIndex = 0; ; outputIndex++)
                    {
                        int hrOutput = AdapterEnumOutputs(adapter, outputIndex, out IntPtr output);
                        if (hrOutput == DXGI_ERROR_NOT_FOUND || hrOutput < 0 || output == IntPtr.Zero)
                        {
                            break;
                        }

                        try
                        {
                            if (OutputGetDesc(output, out var outDesc) < 0)
                            {
                                continue;
                            }

                            if (outDesc.AttachedToDesktop == 0 || outDesc.Rotation != DXGI_MODE_ROTATION_IDENTITY)
                            {
                                continue;
                            }

                            string outputName = ReadFixedChar32(ref outDesc);
                            bool sameMonitor =
                                (target.MonitorHandle != IntPtr.Zero && outDesc.Monitor == target.MonitorHandle) ||
                                string.Equals(outputName, target.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                                (outDesc.DesktopCoordinates.Left == target.Bounds.Left &&
                                 outDesc.DesktopCoordinates.Top == target.Bounds.Top &&
                                 outDesc.DesktopCoordinates.Right == target.Bounds.Right &&
                                 outDesc.DesktopCoordinates.Bottom == target.Bounds.Bottom);

                            if (!sameMonitor)
                            {
                                continue;
                            }

                            int outWidth = outDesc.DesktopCoordinates.Right - outDesc.DesktopCoordinates.Left;
                            int outHeight = outDesc.DesktopCoordinates.Bottom - outDesc.DesktopCoordinates.Top;
                            if (outWidth <= 0 || outHeight <= 0)
                            {
                                continue;
                            }

                            var session = TryCreateDuplicationOnAdapterOutput(
                                adapter,
                                output,
                                target.DeviceName,
                                outDesc.Monitor,
                                outDesc.DesktopCoordinates,
                                outWidth,
                                outHeight,
                                out bool outputAccessDenied);

                            if (session != null)
                            {
                                return session;
                            }

                            if (outputAccessDenied)
                            {
                                accessDenied = true;
                                return null;
                            }
                        }
                        finally
                        {
                            ComRelease(ref output);
                        }
                    }
                }
                finally
                {
                    ComRelease(ref adapter);
                }
            }
        }
        finally
        {
            ComRelease(ref factory);
        }

        return null;
    }

    private static OutputDuplicationSession? TryCreateDuplicationOnAdapterOutput(
        IntPtr adapter,
        IntPtr output,
        string key,
        IntPtr monitorHandle,
        NativeMethods.RECT bounds,
        int width,
        int height,
        out bool accessDenied)
    {
        accessDenied = false;
        IntPtr device = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        IntPtr output1 = IntPtr.Zero;
        IntPtr duplication = IntPtr.Zero;
        IntPtr stagingTexture = IntPtr.Zero;

        try
        {
            // When pAdapter is non-null, DriverType MUST be D3D_DRIVER_TYPE_UNKNOWN (0).
            uint* featureLevels = stackalloc uint[3] { 0xB000u, 0xA100u, 0xA000u };
            int hrDevice = D3D11CreateDevice(
                adapter,
                D3D_DRIVER_TYPE_UNKNOWN,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                featureLevels,
                3u,
                D3D11_SDK_VERSION,
                out device,
                out _,
                out context);

            if (hrDevice < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
            {
                return null;
            }

            int hrQi = ComQueryInterface(output, in IID_IDXGIOutput1, out output1);
            if (hrQi < 0 || output1 == IntPtr.Zero)
            {
                return null;
            }

            int hrDup = Output1DuplicateOutput(output1, device, out duplication);
            if (hrDup < 0 || duplication == IntPtr.Zero)
            {
                if (hrDup == E_ACCESSDENIED)
                {
                    accessDenied = true;
                }
                return null;
            }

            DuplicationGetDesc(duplication, out var duplDesc);
            if (duplDesc.ModeDesc.Format != 0 && duplDesc.ModeDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
            {
                return null;
            }

            var stagingDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                MiscFlags = 0
            };

            int hrTex = DeviceCreateTexture2D(device, in stagingDesc, IntPtr.Zero, out stagingTexture);
            if (hrTex < 0 || stagingTexture == IntPtr.Zero)
            {
                return null;
            }

            var session = new OutputDuplicationSession
            {
                Key = key,
                MonitorHandle = monitorHandle,
                Bounds = bounds,
                Width = width,
                Height = height,
                SlotRing = new DxgiFrameSlotRing(key, width, height),
                Device = device,
                Context = context,
                Duplication = duplication,
                StagingTexture = stagingTexture
            };

            // Ownership transferred to session
            device = IntPtr.Zero;
            context = IntPtr.Zero;
            duplication = IntPtr.Zero;
            stagingTexture = IntPtr.Zero;
            return session;
        }
        finally
        {
            ComRelease(ref output1);
            ComRelease(ref duplication);
            ComRelease(ref stagingTexture);
            ComRelease(ref context);
            ComRelease(ref device);
        }
    }

    private static string ReadFixedChar32(ref DXGI_OUTPUT_DESC desc)
    {
        fixed (char* ptr = desc.DeviceName)
        {
            int len = 0;
            while (len < 32 && ptr[len] != '\0')
            {
                len++;
            }
            return new string(ptr, 0, len);
        }
    }

    // =========================================================================
    // Exact x64 COM VTable Unmanaged Function-Pointer Wrappers
    // =========================================================================

    private static int ComQueryInterface(IntPtr thisPtr, in Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;
        if (thisPtr == IntPtr.Zero) return -1;

        void** vtbl = *(void***)thisPtr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0];
        fixed (Guid* pRiid = &riid)
        fixed (IntPtr* ppv = &ppvObject)
        {
            return fn(thisPtr, pRiid, ppv);
        }
    }

    private static void ComRelease(ref IntPtr comPtr)
    {
        IntPtr ptr = comPtr;
        if (ptr == IntPtr.Zero)
        {
            return;
        }

        comPtr = IntPtr.Zero;
        void** vtbl = *(void***)ptr;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2];
        _ = fn(ptr);
    }

    // IDXGIFactory1::EnumAdapters1 -> VTable[12]
    private static int FactoryEnumAdapters1(IntPtr factory, uint adapterIndex, out IntPtr ppAdapter)
    {
        ppAdapter = IntPtr.Zero;
        void** vtbl = *(void***)factory;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[12];
        fixed (IntPtr* pOut = &ppAdapter)
        {
            return fn(factory, adapterIndex, pOut);
        }
    }

    // IDXGIAdapter::EnumOutputs -> VTable[7]
    private static int AdapterEnumOutputs(IntPtr adapter, uint outputIndex, out IntPtr ppOutput)
    {
        ppOutput = IntPtr.Zero;
        void** vtbl = *(void***)adapter;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)vtbl[7];
        fixed (IntPtr* pOut = &ppOutput)
        {
            return fn(adapter, outputIndex, pOut);
        }
    }

    // IDXGIAdapter1::GetDesc1 -> VTable[10]
    private static int AdapterGetDesc1(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc)
    {
        desc = default;
        void** vtbl = *(void***)adapter;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_ADAPTER_DESC1*, int>)vtbl[10];
        fixed (DXGI_ADAPTER_DESC1* pDesc = &desc)
        {
            return fn(adapter, pDesc);
        }
    }

    // IDXGIOutput::GetDesc -> VTable[7]
    private static int OutputGetDesc(IntPtr output, out DXGI_OUTPUT_DESC desc)
    {
        desc = default;
        void** vtbl = *(void***)output;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)vtbl[7];
        fixed (DXGI_OUTPUT_DESC* pDesc = &desc)
        {
            return fn(output, pDesc);
        }
    }

    // IDXGIOutput1::DuplicateOutput -> VTable[22]
    private static int Output1DuplicateOutput(IntPtr output1, IntPtr device, out IntPtr ppOutputDuplication)
    {
        ppOutputDuplication = IntPtr.Zero;
        void** vtbl = *(void***)output1;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[22];
        fixed (IntPtr* pOut = &ppOutputDuplication)
        {
            return fn(output1, device, pOut);
        }
    }

    // IDXGIOutputDuplication::GetDesc -> VTable[7] (void return)
    private static void DuplicationGetDesc(IntPtr duplication, out DXGI_OUTDUPL_DESC desc)
    {
        desc = default;
        void** vtbl = *(void***)duplication;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTDUPL_DESC*, void>)vtbl[7];
        fixed (DXGI_OUTDUPL_DESC* pDesc = &desc)
        {
            fn(duplication, pDesc);
        }
    }

    // IDXGIOutputDuplication::AcquireNextFrame -> VTable[8]
    private static int DuplicationAcquireNextFrame(
        IntPtr duplication,
        uint timeoutMs,
        out DXGI_OUTDUPL_FRAME_INFO frameInfo,
        out IntPtr ppDesktopResource)
    {
        frameInfo = default;
        ppDesktopResource = IntPtr.Zero;
        void** vtbl = *(void***)duplication;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)vtbl[8];
        fixed (DXGI_OUTDUPL_FRAME_INFO* pInfo = &frameInfo)
        fixed (IntPtr* pRes = &ppDesktopResource)
        {
            return fn(duplication, timeoutMs, pInfo, pRes);
        }
    }

    // IDXGIOutputDuplication::ReleaseFrame -> VTable[14]
    private static int DuplicationReleaseFrame(IntPtr duplication)
    {
        void** vtbl = *(void***)duplication;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[14];
        return fn(duplication);
    }

    // ID3D11Device::CreateTexture2D -> VTable[5]
    private static int DeviceCreateTexture2D(
        IntPtr device,
        in D3D11_TEXTURE2D_DESC desc,
        IntPtr initialData,
        out IntPtr ppTexture2D)
    {
        ppTexture2D = IntPtr.Zero;
        void** vtbl = *(void***)device;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)vtbl[5];
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        fixed (IntPtr* pOut = &ppTexture2D)
        {
            return fn(device, pDesc, initialData, pOut);
        }
    }

    // ID3D11Texture2D::GetDesc -> VTable[10] (void return)
    private static void Texture2DGetDesc(IntPtr texture2D, out D3D11_TEXTURE2D_DESC desc)
    {
        desc = default;
        void** vtbl = *(void***)texture2D;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)vtbl[10];
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        {
            fn(texture2D, pDesc);
        }
    }

    // ID3D11DeviceContext::Map -> VTable[14]
    private static int ContextMap(
        IntPtr context,
        IntPtr resource,
        uint subresource,
        uint mapType,
        uint mapFlags,
        out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        mapped = default;
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)vtbl[14];
        fixed (D3D11_MAPPED_SUBRESOURCE* pMapped = &mapped)
        {
            return fn(context, resource, subresource, mapType, mapFlags, pMapped);
        }
    }

    // ID3D11DeviceContext::Unmap -> VTable[15] (void return)
    private static void ContextUnmap(IntPtr context, IntPtr resource, uint subresource)
    {
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtbl[15];
        fn(context, resource, subresource);
    }

    // ID3D11DeviceContext::CopyResource -> VTable[47] (void return)
    private static void ContextCopyResource(IntPtr context, IntPtr dstResource, IntPtr srcResource)
    {
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)vtbl[47];
        fn(context, dstResource, srcResource);
    }
}
