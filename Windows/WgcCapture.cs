using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TerkirdoComputer.Windows;

public enum WgcCaptureStatus
{
    Success,
    Unsupported,
    WindowInvalid,
    WindowMinimized,
    DeviceLost,
    Timeout,
    Failed
}

/// <summary>
/// Zero-NuGet pure C# COM/WinRT VTable Windows Graphics Capture (WGC) engine for occluded or off-Z-order windows.
/// Backed by a dedicated D3D11 device (separate from <see cref="DxgiCapture"/>), per-window
/// <see cref="DxgiFrameSlotRing"/> POH ring buffers, dual LRU session/VRAM eviction caps, and strict
/// lock hierarchy (<c>RegistryLock (C1) -&gt; WgcSession.SyncRoot (C2) -&gt; WgcDevice.ContextLock (C3)</c>).
/// </summary>
public static unsafe class WgcCapture
{
    internal const int MinWgcOsBuild = 18362;
    internal const int MinCursorCaptureToggleBuild = 19041;
    internal const int MinBorderRequiredToggleBuild = 20348;

    internal const int MaxSessions = 4;
    internal const long MaxPoolVramBytes = 192L * 1024 * 1024;
    internal const double IdleTtlSeconds = 10.0;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_ACCESSDENIED = unchecked((int)0x80070005);
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    private const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;
    private const int FramePoolBufferCount = 2;

    private const string GraphicsCaptureItemClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";
    private const string Direct3D11CaptureFramePoolClassName = "Windows.Graphics.Capture.Direct3D11CaptureFramePool";

    // =========================================================================
    // Exact COM / WinRT IIDs & VTable Slot Constants
    // =========================================================================

    // IUnknown-derived interfaces (custom methods start at vtbl[3])
    internal static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    internal const int Slot_CreateForWindow = 3;

    internal static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    internal const int Slot_GetInterface = 3;

    internal static readonly Guid IID_ID3D10Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    internal const int Slot_SetMultithreadProtected = 5;

    internal static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    internal static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    // IInspectable-derived WinRT interfaces (custom methods start at vtbl[6])
    internal static readonly Guid IID_IClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
    internal const int Slot_Close = 6;

    internal static readonly Guid IID_IDirect3DDevice = new("A37624AB-8D5F-4650-9D3E-9EAE3D9BC670");

    internal static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    internal const int Slot_Item_GetSize = 7;

    internal static readonly Guid IID_IDirect3D11CaptureFramePoolStatics2 = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
    internal const int Slot_FramePoolStatics2_CreateFreeThreaded = 6;

    internal static readonly Guid IID_IDirect3D11CaptureFramePool = new("24EB6D22-1975-422E-82E7-780DBD8DDF24");
    internal const int Slot_FramePool_Recreate = 6;
    internal const int Slot_FramePool_TryGetNextFrame = 7;
    internal const int Slot_FramePool_CreateCaptureSession = 10;

    internal static readonly Guid IID_IDirect3D11CaptureFrame = new("FA50C623-38DA-4B32-ACF3-FA9734AD800E");
    internal const int Slot_Frame_GetSurface = 6;
    internal const int Slot_Frame_GetContentSize = 8;

    internal static readonly Guid IID_IGraphicsCaptureSession = new("814E42A9-F70F-4AD7-939B-FDDCC6EB880D");
    internal const int Slot_Session_StartCapture = 6;

    internal static readonly Guid IID_IGraphicsCaptureSession2 = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
    internal const int Slot_Session2_PutIsCursorCaptureEnabled = 7;

    internal static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
    internal const int Slot_Session3_PutIsBorderRequired = 7;

    // D3D11 VTable slots
    internal const int Slot_D3D11Device_CreateTexture2D = 5;
    internal const int Slot_D3D11Device_GetDeviceRemovedReason = 39;
    internal const int Slot_D3D11Texture2D_GetDesc = 10;
    internal const int Slot_D3D11Context_Map = 14;
    internal const int Slot_D3D11Context_Unmap = 15;
    internal const int Slot_D3D11Context_CopySubresourceRegion = 46;

    private static readonly long IdleTtlTicks = (long)(IdleTtlSeconds * Stopwatch.Frequency);

    // Lock Hierarchy: DeviceLock (standalone) | RegistryLock (C1, dict-only, 0 COM) -> WgcSession.SyncRoot (C2) -> WgcDevice.ContextLock (C3 leaf)
    private static readonly object DeviceLock = new();
    private static readonly object RegistryLock = new();
    private static readonly Dictionary<WgcSessionKey, WgcSession> Sessions = new();
    private static WgcDevice? _sharedDevice;

    static WgcCapture()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAllSessions();
    }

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
    internal struct SizeInt32
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_BOX
    {
        public uint left;
        public uint top;
        public uint front;
        public uint right;
        public uint bottom;
        public uint back;
    }

    internal readonly record struct WgcSessionKey(IntPtr Hwnd, uint OwnerPid, long ProcessCreationFileTime);

    private sealed class WgcDevice
    {
        public readonly object ContextLock = new();
        public IntPtr D3DDevice;
        public IntPtr Context;
        public IntPtr WinrtDevice;
        private int _refCount = 1;

        public WgcDevice(IntPtr d3dDevice, IntPtr context, IntPtr winrtDevice)
        {
            D3DDevice = d3dDevice;
            Context = context;
            WinrtDevice = winrtDevice;
        }

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                lock (ContextLock)
                {
                    ComRelease(ref WinrtDevice);
                    ComRelease(ref Context);
                    ComRelease(ref D3DDevice);
                }
            }
        }
    }

    private sealed class WgcSession : IDisposable
    {
        public readonly object SyncRoot = new();
        public WgcSessionKey Key { get; }
        public WgcDevice Device { get; }

        public IntPtr CaptureItem;
        public IntPtr FramePool;
        public IntPtr CaptureSession;
        public IntPtr StagingTexture;
        public DxgiFrameSlotRing SlotRing;
        public int Width;
        public int Height;

        private long _lastAccessTicks;
        private long _estimatedVramBytes;
        private bool _disposed;

        public WgcSession(
            WgcSessionKey key,
            WgcDevice device,
            IntPtr captureItem,
            IntPtr framePool,
            IntPtr captureSession,
            IntPtr stagingTexture,
            DxgiFrameSlotRing slotRing,
            int width,
            int height)
        {
            Key = key;
            Device = device;
            CaptureItem = captureItem;
            FramePool = framePool;
            CaptureSession = captureSession;
            StagingTexture = stagingTexture;
            SlotRing = slotRing;
            Width = width;
            Height = height;
            _estimatedVramBytes = ComputeSessionVramBytes(width, height);
            _lastAccessTicks = Stopwatch.GetTimestamp();
        }

        public long LastAccessTicks => Volatile.Read(ref _lastAccessTicks);
        public long EstimatedVramBytes => Volatile.Read(ref _estimatedVramBytes);
        public bool IsDisposed => Volatile.Read(ref _disposed);

        public void Touch()
        {
            Volatile.Write(ref _lastAccessTicks, Stopwatch.GetTimestamp());
        }

        public void UpdateDimensionsLocked(int width, int height)
        {
            Width = width;
            Height = height;
            Volatile.Write(ref _estimatedVramBytes, ComputeSessionVramBytes(width, height));
        }

        public void Dispose()
        {
            lock (SyncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                Volatile.Write(ref _disposed, true);
                SlotRing.DetachLocked();
                CloseAndRelease(ref CaptureSession);
                CloseAndRelease(ref FramePool);
                ComRelease(ref CaptureItem);
                ComRelease(ref StagingTexture);
                Volatile.Write(ref _estimatedVramBytes, 0L);
            }

            Device.Release();
        }
    }

    public static bool IsDisabledByEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable("OPEN_COMPUTER_USE_DISABLE_WGC");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
    }

    public static bool IsSupported =>
        OperatingSystem.IsWindows() &&
        Environment.OSVersion.Version.Build >= MinWgcOsBuild &&
        !IsDisabledByEnvironment();

    public static int ActiveSessionCount
    {
        get
        {
            lock (RegistryLock)
            {
                return Sessions.Count;
            }
        }
    }

    public static long EstimatedPoolVramBytes
    {
        get
        {
            lock (RegistryLock)
            {
                long total = 0;
                foreach (var session in Sessions.Values)
                {
                    total += session.EstimatedVramBytes;
                }
                return total;
            }
        }
    }

    internal static long ComputeSessionVramBytes(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0L;
        }

        return (long)width * height * 4L * 3L;
    }

    internal static int ReapIdleSessions()
    {
        List<WgcSession>? toDispose = null;

        lock (RegistryLock)
        {
            if (Sessions.Count == 0)
            {
                return 0;
            }

            long now = Stopwatch.GetTimestamp();
            List<WgcSessionKey>? expiredKeys = null;
            foreach (var kvp in Sessions)
            {
                long idleTicks = now - kvp.Value.LastAccessTicks;
                if (idleTicks >= IdleTtlTicks ||
                    !NativeMethods.IsWindow(kvp.Key.Hwnd))
                {
                    expiredKeys ??= new List<WgcSessionKey>();
                    expiredKeys.Add(kvp.Key);
                }
            }

            if (expiredKeys != null)
            {
                toDispose = new List<WgcSession>(expiredKeys.Count);
                for (int i = 0; i < expiredKeys.Count; i++)
                {
                    if (Sessions.Remove(expiredKeys[i], out var removed))
                    {
                        toDispose.Add(removed);
                    }
                }
            }
        }

        if (toDispose == null || toDispose.Count == 0)
        {
            return 0;
        }

        RunInMta(() =>
        {
            for (int i = 0; i < toDispose.Count; i++)
            {
                toDispose[i].Dispose();
            }
        });

        return toDispose.Count;
    }

    public static void DisposeAllSessions()
    {
        List<WgcSession>? sessionsToDispose = null;
        WgcDevice? deviceToRelease = null;

        lock (RegistryLock)
        {
            if (Sessions.Count > 0)
            {
                sessionsToDispose = new List<WgcSession>(Sessions.Values);
                Sessions.Clear();
            }
        }

        lock (DeviceLock)
        {
            deviceToRelease = _sharedDevice;
            _sharedDevice = null;
        }

        if ((sessionsToDispose == null || sessionsToDispose.Count == 0) && deviceToRelease == null)
        {
            return;
        }

        RunInMta(() =>
        {
            if (sessionsToDispose != null)
            {
                for (int i = 0; i < sessionsToDispose.Count; i++)
                {
                    sessionsToDispose[i].Dispose();
                }
            }

            deviceToRelease?.Release();
        });
    }

    public static bool TryCaptureWindowBitmap(
        IntPtr hwnd,
        bool clientOnly,
        out Bitmap? bitmap,
        out WgcCaptureStatus status,
        uint initialFrameTimeoutMs = 250)
    {
        bitmap = null;
        if (!IsSupported)
        {
            status = WgcCaptureStatus.Unsupported;
            return false;
        }

        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            status = WgcCaptureStatus.WindowInvalid;
            return false;
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            status = WgcCaptureStatus.WindowMinimized;
            return false;
        }

        NativeMethods.RECT targetRect;
        if (clientOnly)
        {
            if (!NativeMethods.TryGetClientScreenRect(hwnd, out targetRect))
            {
                status = NativeMethods.IsIconic(hwnd)
                    ? WgcCaptureStatus.WindowMinimized
                    : WgcCaptureStatus.WindowInvalid;
                return false;
            }
        }
        else
        {
            if (!WindowManager.TryGetExtendedFrameBounds(hwnd, out targetRect))
            {
                status = NativeMethods.IsIconic(hwnd)
                    ? WgcCaptureStatus.WindowMinimized
                    : WgcCaptureStatus.WindowInvalid;
                return false;
            }
        }

        int width = targetRect.Right - targetRect.Left;
        int height = targetRect.Bottom - targetRect.Top;
        if (width <= 0 || height <= 0)
        {
            status = NativeMethods.IsIconic(hwnd)
                ? WgcCaptureStatus.WindowMinimized
                : WgcCaptureStatus.WindowInvalid;
            return false;
        }

        return TryCaptureWindowBitmap(
            hwnd,
            targetRect.Left,
            targetRect.Top,
            width,
            height,
            out bitmap,
            out status,
            initialFrameTimeoutMs);
    }

    public static bool TryCaptureWindowBitmap(
        IntPtr hwnd,
        int screenX,
        int screenY,
        int width,
        int height,
        out Bitmap? bitmap,
        out WgcCaptureStatus status,
        uint initialFrameTimeoutMs = 250)
    {
        bitmap = null;
        if (!TryAcquireWindowLease(hwnd, screenX, screenY, width, height, out var lease, out status, initialFrameTimeoutMs))
        {
            return false;
        }

        using (lease)
        {
            if (!lease.IsValid || lease.RoiWidth <= 0 || lease.RoiHeight <= 0)
            {
                status = WgcCaptureStatus.Failed;
                return false;
            }

            var bmp = new Bitmap(lease.RoiWidth, lease.RoiHeight, PixelFormat.Format32bppArgb);
            try
            {
                BlitFromPinnedPointer(
                    lease.RoiPtr,
                    lease.Stride,
                    bmp,
                    lease.RoiWidth,
                    lease.RoiHeight);
                GC.KeepAlive(lease.Buffer);
                bitmap = bmp;
                status = WgcCaptureStatus.Success;
                return true;
            }
            catch
            {
                bmp.Dispose();
                bitmap = null;
                status = WgcCaptureStatus.Failed;
                return false;
            }
        }
    }

    internal static bool TryAcquireWindowLease(
        IntPtr hwnd,
        int screenX,
        int screenY,
        int width,
        int height,
        out DxgiFrameLease lease,
        out WgcCaptureStatus status,
        uint initialFrameTimeoutMs = 250)
    {
        lease = default;
        if (!IsSupported)
        {
            status = WgcCaptureStatus.Unsupported;
            return false;
        }

        if (width <= 0 || height <= 0)
        {
            status = WgcCaptureStatus.Failed;
            return false;
        }

        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            status = WgcCaptureStatus.WindowInvalid;
            return false;
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            status = WgcCaptureStatus.WindowMinimized;
            return false;
        }

        if (!TryBuildSessionKey(hwnd, out var key))
        {
            status = WgcCaptureStatus.WindowInvalid;
            return false;
        }

        // Perform all WinRT/COM initialization, session creation, and frame pumping in MTA.
        var pumpResult = RunInMta(() => EnsureSessionAndPumpInMta(key, initialFrameTimeoutMs));
        if (pumpResult.Status != WgcCaptureStatus.Success || pumpResult.Session == null)
        {
            status = pumpResult.Status;
            return false;
        }

        WgcSession session = pumpResult.Session;
        if (!WindowManager.TryGetExtendedFrameBounds(hwnd, out var extRect))
        {
            status = NativeMethods.IsIconic(hwnd)
                ? WgcCaptureStatus.WindowMinimized
                : WgcCaptureStatus.WindowInvalid;
            return false;
        }

        lock (session.SyncRoot)
        {
            if (session.IsDisposed || session.SlotRing.ActiveSlot == null)
            {
                status = !NativeMethods.IsWindow(hwnd)
                    ? WgcCaptureStatus.WindowInvalid
                    : WgcCaptureStatus.Failed;
                return false;
            }

            int slotW = session.SlotRing.Width;
            int slotH = session.SlotRing.Height;
            if (slotW <= 0 || slotH <= 0)
            {
                status = WgcCaptureStatus.WindowMinimized;
                return false;
            }

            int rawCropX = screenX - extRect.Left;
            int rawCropY = screenY - extRect.Top;
            int rawRight = rawCropX + width;
            int rawBottom = rawCropY + height;

            int roiX = Math.Clamp(rawCropX, 0, slotW - 1);
            int roiY = Math.Clamp(rawCropY, 0, slotH - 1);
            int roiRight = Math.Clamp(rawRight, roiX + 1, slotW);
            int roiBottom = Math.Clamp(rawBottom, roiY + 1, slotH);
            int roiW = roiRight - roiX;
            int roiH = roiBottom - roiY;

            if (!session.SlotRing.TryAcquireLeaseLocked(roiX, roiY, roiW, roiH, out lease))
            {
                status = WgcCaptureStatus.Failed;
                return false;
            }

            session.Touch();
            status = WgcCaptureStatus.Success;
            return true;
        }
    }

    private static (WgcSession? Session, WgcCaptureStatus Status) EnsureSessionAndPumpInMta(
        WgcSessionKey key,
        uint initialFrameTimeoutMs)
    {
        WgcDevice? device = GetOrCreateSharedDevice();
        if (device == null)
        {
            return (null, WgcCaptureStatus.Failed);
        }

        try
        {
            // Evict expired idle sessions (outside C1)
            ReapIdleSessions();

            WgcSession? session = null;
            List<WgcSession>? toDispose = null;

            lock (RegistryLock)
            {
                if (Sessions.TryGetValue(key, out var existing))
                {
                    if (!existing.IsDisposed && ReferenceEquals(existing.Device, device))
                    {
                        existing.Touch();
                        session = existing;
                    }
                    else
                    {
                        Sessions.Remove(key);
                        toDispose = new List<WgcSession>(1) { existing };
                    }
                }
            }

            DisposeSessionList(toDispose);

            if (session == null)
            {
                var createdResult = TryCreateSessionInMta(key, device);
                if (createdResult.Status != WgcCaptureStatus.Success || createdResult.Session == null)
                {
                    if (createdResult.Status == WgcCaptureStatus.DeviceLost)
                    {
                        ResetSharedDeviceAndEvictSessions(device);
                    }
                    return (null, createdResult.Status);
                }

                WgcSession candidate = createdResult.Session;
                WgcSession? redundant = null;
                List<WgcSession>? evicted = null;

                lock (RegistryLock)
                {
                    if (Sessions.TryGetValue(key, out var winner) &&
                        !winner.IsDisposed &&
                        ReferenceEquals(winner.Device, device))
                    {
                        winner.Touch();
                        session = winner;
                        redundant = candidate;
                    }
                    else
                    {
                        if (Sessions.Remove(key, out var stale))
                        {
                            evicted ??= new List<WgcSession>();
                            evicted.Add(stale);
                        }

                        candidate.Touch();
                        Sessions[key] = candidate;
                        session = candidate;
                        CollectLruEvictionsLocked(protectedKey: key, ref evicted);
                    }
                }

                redundant?.Dispose();
                DisposeSessionList(evicted);
            }

            bool resized = false;
            WgcCaptureStatus pumpStatus;
            lock (session.SyncRoot)
            {
                if (session.IsDisposed)
                {
                    return (null, NativeMethods.IsWindow(key.Hwnd) ? WgcCaptureStatus.Failed : WgcCaptureStatus.WindowInvalid);
                }

                pumpStatus = PumpLatestFrameLocked(session, initialFrameTimeoutMs, out resized);
            }

            if (pumpStatus == WgcCaptureStatus.DeviceLost)
            {
                ResetSharedDeviceAndEvictSessions(device);
                return (null, WgcCaptureStatus.DeviceLost);
            }

            if (pumpStatus == WgcCaptureStatus.WindowInvalid)
            {
                RemoveAndDisposeSession(key, session);
                return (null, WgcCaptureStatus.WindowInvalid);
            }

            if (resized)
            {
                List<WgcSession>? vramEvicted = null;
                lock (RegistryLock)
                {
                    CollectLruEvictionsLocked(protectedKey: key, ref vramEvicted);
                }
                DisposeSessionList(vramEvicted);
            }

            return pumpStatus == WgcCaptureStatus.Success
                ? (session, WgcCaptureStatus.Success)
                : (null, pumpStatus);
        }
        finally
        {
            device.Release();
        }
    }

    private static WgcCaptureStatus PumpLatestFrameLocked(
        WgcSession session,
        uint initialFrameTimeoutMs,
        out bool resized)
    {
        resized = false;
        IntPtr hwnd = session.Key.Hwnd;

        if (!NativeMethods.IsWindow(hwnd))
        {
            return WgcCaptureStatus.WindowInvalid;
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            return WgcCaptureStatus.WindowMinimized;
        }

        IntPtr latestFrame = IntPtr.Zero;
        try
        {
            // Drain all currently queued frames, keeping only the latest
            DrainToLatestFrame(session.FramePool, ref latestFrame);

            if (latestFrame == IntPtr.Zero && session.SlotRing.ActiveSlot == null)
            {
                long deadline = Stopwatch.GetTimestamp() + (long)(initialFrameTimeoutMs * (Stopwatch.Frequency / 1000.0));
                while (latestFrame == IntPtr.Zero)
                {
                    if (!NativeMethods.IsWindow(hwnd))
                    {
                        return WgcCaptureStatus.WindowInvalid;
                    }

                    if (NativeMethods.IsIconic(hwnd))
                    {
                        return WgcCaptureStatus.WindowMinimized;
                    }

                    if (Stopwatch.GetTimestamp() >= deadline)
                    {
                        return WgcCaptureStatus.Timeout;
                    }

                    Thread.Sleep(2);
                    DrainToLatestFrame(session.FramePool, ref latestFrame);
                }
            }

            if (latestFrame == IntPtr.Zero)
            {
                // Already have a valid cached slot in SlotRing and no newer frame was produced yet
                return session.SlotRing.ActiveSlot != null
                    ? WgcCaptureStatus.Success
                    : WgcCaptureStatus.Timeout;
            }

            int hrSize = FrameGetContentSize(latestFrame, out SizeInt32 contentSize);
            if (hrSize < 0)
            {
                return IsDeviceLostHr(hrSize) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
            }

            if (contentSize.Width <= 0 || contentSize.Height <= 0 || NativeMethods.IsIconic(hwnd))
            {
                // Minimized or zero-size frame: close frame cleanly and NEVER call Recreate(0, 0)
                return WgcCaptureStatus.WindowMinimized;
            }

            IntPtr surface = IntPtr.Zero;
            IntPtr dxgiAccess = IntPtr.Zero;
            IntPtr srcTex = IntPtr.Zero;
            try
            {
                int hrSurf = FrameGetSurface(latestFrame, out surface);
                if (hrSurf < 0 || surface == IntPtr.Zero)
                {
                    return IsDeviceLostHr(hrSurf) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
                }

                int hrQi = ComQueryInterface(surface, in IID_IDirect3DDxgiInterfaceAccess, out dxgiAccess);
                if (hrQi < 0 || dxgiAccess == IntPtr.Zero)
                {
                    return WgcCaptureStatus.Failed;
                }

                int hrTex = DxgiAccessGetInterface(dxgiAccess, in IID_ID3D11Texture2D, out srcTex);
                if (hrTex < 0 || srcTex == IntPtr.Zero)
                {
                    return IsDeviceLostHr(hrTex) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
                }

                Texture2DGetDesc(srcTex, out var srcDesc);
                int copyW = Math.Min((int)srcDesc.Width, contentSize.Width);
                int copyH = Math.Min((int)srcDesc.Height, contentSize.Height);
                if (copyW <= 0 || copyH <= 0)
                {
                    return WgcCaptureStatus.WindowMinimized;
                }

                bool sizeChanged = contentSize.Width != session.Width || contentSize.Height != session.Height;
                if (sizeChanged)
                {
                    int newW = contentSize.Width;
                    int newH = contentSize.Height;

                    IntPtr newStaging = IntPtr.Zero;
                    int hrCreateStaging;
                    lock (session.Device.ContextLock)
                    {
                        hrCreateStaging = CreateStagingTextureLocked(session.Device.D3DDevice, newW, newH, out newStaging);
                    }

                    if (hrCreateStaging < 0 || newStaging == IntPtr.Zero)
                    {
                        ComRelease(ref newStaging);
                        return IsDeviceLostHr(hrCreateStaging) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
                    }

                    var newRing = new DxgiFrameSlotRing($"wgc:{hwnd.ToInt64():X}", newW, newH);
                    int hrCopy = CopyAndPublishFrameLocked(session.Device, newStaging, srcTex, copyW, copyH, newRing);
                    if (hrCopy < 0)
                    {
                        newRing.DetachLocked();
                        ComRelease(ref newStaging);
                        return IsDeviceLostHr(hrCopy) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
                    }

                    session.SlotRing.DetachLocked();
                    ComRelease(ref session.StagingTexture);
                    session.StagingTexture = newStaging;
                    session.SlotRing = newRing;
                    session.UpdateDimensionsLocked(newW, newH);
                    resized = true;
                }
                else
                {
                    int hrCopy = CopyAndPublishFrameLocked(session.Device, session.StagingTexture, srcTex, copyW, copyH, session.SlotRing);
                    if (hrCopy < 0)
                    {
                        return IsDeviceLostHr(hrCopy) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed;
                    }
                }
            }
            finally
            {
                ComRelease(ref srcTex);
                ComRelease(ref dxgiAccess);
                ComRelease(ref surface);
            }

            // Close the frame BEFORE calling FramePool::Recreate on resize
            CloseAndRelease(ref latestFrame);

            if (resized)
            {
                int hrRecreate = FramePoolRecreate(
                    session.FramePool,
                    session.Device.WinrtDevice,
                    (int)DXGI_FORMAT_B8G8R8A8_UNORM,
                    FramePoolBufferCount,
                    contentSize);

                if (hrRecreate < 0 && IsDeviceLostHr(hrRecreate))
                {
                    return WgcCaptureStatus.DeviceLost;
                }
            }

            session.Touch();
            return WgcCaptureStatus.Success;
        }
        finally
        {
            CloseAndRelease(ref latestFrame);
        }
    }

    private static void DrainToLatestFrame(IntPtr framePool, ref IntPtr latestFrame)
    {
        while (true)
        {
            int hr = FramePoolTryGetNextFrame(framePool, out IntPtr nextFrame);
            if (hr < 0 || nextFrame == IntPtr.Zero)
            {
                break;
            }

            CloseAndRelease(ref latestFrame);
            latestFrame = nextFrame;
        }
    }

    private static int CopyAndPublishFrameLocked(
        WgcDevice device,
        IntPtr stagingTexture,
        IntPtr srcTexture,
        int copyWidth,
        int copyHeight,
        DxgiFrameSlotRing targetRing)
    {
        var box = new D3D11_BOX
        {
            left = 0,
            top = 0,
            front = 0,
            right = (uint)copyWidth,
            bottom = (uint)copyHeight,
            back = 1
        };

        lock (device.ContextLock)
        {
            if (device.Context == IntPtr.Zero || device.D3DDevice == IntPtr.Zero)
            {
                return DXGI_ERROR_DEVICE_REMOVED;
            }

            ContextCopySubresourceRegion(
                device.Context,
                stagingTexture,
                0,
                0,
                0,
                0,
                srcTexture,
                0,
                in box);

            int hrMap = ContextMap(device.Context, stagingTexture, 0, D3D11_MAP_READ, 0, out var mapped);
            if (hrMap < 0)
            {
                int removedReason = DeviceGetDeviceRemovedReason(device.D3DDevice);
                return IsDeviceLostHr(removedReason) ? removedReason : hrMap;
            }

            try
            {
                if (!targetRing.TryPublishStagingFrameLocked(mapped.pData, mapped.RowPitch, allowSimd: true, isSurfaceUpdate: true))
                {
                    return unchecked((int)0x80004005); // E_FAIL
                }
            }
            finally
            {
                ContextUnmap(device.Context, stagingTexture, 0);
            }
        }

        return S_OK;
    }

    private static (WgcSession? Session, WgcCaptureStatus Status) TryCreateSessionInMta(
        WgcSessionKey key,
        WgcDevice device)
    {
        IntPtr hwnd = key.Hwnd;
        if (!NativeMethods.IsWindow(hwnd))
        {
            return (null, WgcCaptureStatus.WindowInvalid);
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            return (null, WgcCaptureStatus.WindowMinimized);
        }

        if (!device.TryAddRef())
        {
            return (null, WgcCaptureStatus.DeviceLost);
        }

        bool deviceTransferred = false;
        IntPtr itemInterop = IntPtr.Zero;
        IntPtr captureItem = IntPtr.Zero;
        IntPtr poolStatics2 = IntPtr.Zero;
        IntPtr framePool = IntPtr.Zero;
        IntPtr captureSession = IntPtr.Zero;
        IntPtr stagingTexture = IntPtr.Zero;

        try
        {
            int hrInterop = GetActivationFactory(GraphicsCaptureItemClassName, IID_IGraphicsCaptureItemInterop, out itemInterop);
            if (hrInterop < 0 || itemInterop == IntPtr.Zero)
            {
                return (null, WgcCaptureStatus.Unsupported);
            }

            int hrItem = CaptureItemInteropCreateForWindow(itemInterop, hwnd, in IID_IGraphicsCaptureItem, out captureItem);
            if (hrItem < 0 || captureItem == IntPtr.Zero)
            {
                if (!NativeMethods.IsWindow(hwnd))
                {
                    return (null, WgcCaptureStatus.WindowInvalid);
                }

                if (NativeMethods.IsIconic(hwnd))
                {
                    return (null, WgcCaptureStatus.WindowMinimized);
                }

                return (null, WgcCaptureStatus.Failed);
            }

            int hrSize = CaptureItemGetSize(captureItem, out SizeInt32 itemSize);
            if (hrSize < 0 || itemSize.Width <= 0 || itemSize.Height <= 0)
            {
                return (null, NativeMethods.IsIconic(hwnd) ? WgcCaptureStatus.WindowMinimized : WgcCaptureStatus.WindowInvalid);
            }

            int hrStatics = GetActivationFactory(Direct3D11CaptureFramePoolClassName, IID_IDirect3D11CaptureFramePoolStatics2, out poolStatics2);
            if (hrStatics < 0 || poolStatics2 == IntPtr.Zero)
            {
                return (null, WgcCaptureStatus.Unsupported);
            }

            int hrPool = FramePoolStatics2CreateFreeThreaded(
                poolStatics2,
                device.WinrtDevice,
                (int)DXGI_FORMAT_B8G8R8A8_UNORM,
                FramePoolBufferCount,
                itemSize,
                out framePool);

            if (hrPool < 0 || framePool == IntPtr.Zero)
            {
                return (null, IsDeviceLostHr(hrPool) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed);
            }

            int hrSession = FramePoolCreateCaptureSession(framePool, captureItem, out captureSession);
            if (hrSession < 0 || captureSession == IntPtr.Zero)
            {
                return (null, IsDeviceLostHr(hrSession) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed);
            }

            // Best-effort disable cursor capture (Win10 2004 / Build 19041+)
            int osBuild = Environment.OSVersion.Version.Build;
            if (osBuild >= MinCursorCaptureToggleBuild)
            {
                IntPtr session2 = IntPtr.Zero;
                try
                {
                    if (ComQueryInterface(captureSession, in IID_IGraphicsCaptureSession2, out session2) >= 0 && session2 != IntPtr.Zero)
                    {
                        _ = Session2PutIsCursorCaptureEnabled(session2, 0);
                    }
                }
                finally
                {
                    ComRelease(ref session2);
                }
            }

            // Best-effort disable yellow capture border (Win11 / Server 2022 / Build 20348+)
            if (osBuild >= MinBorderRequiredToggleBuild)
            {
                IntPtr session3 = IntPtr.Zero;
                try
                {
                    int hrQi3 = ComQueryInterface(captureSession, in IID_IGraphicsCaptureSession3, out session3);
                    if (hrQi3 >= 0 && session3 != IntPtr.Zero)
                    {
                        int hrBorder = Session3PutIsBorderRequired(session3, 0);
                        // Explicitly ignore E_NOINTERFACE / E_ACCESSDENIED (and any best-effort toggle refusal)
                        _ = hrBorder == E_NOINTERFACE || hrBorder == E_ACCESSDENIED;
                    }
                }
                finally
                {
                    ComRelease(ref session3);
                }
            }

            int hrStaging;
            lock (device.ContextLock)
            {
                hrStaging = CreateStagingTextureLocked(device.D3DDevice, itemSize.Width, itemSize.Height, out stagingTexture);
            }

            if (hrStaging < 0 || stagingTexture == IntPtr.Zero)
            {
                return (null, IsDeviceLostHr(hrStaging) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed);
            }

            int hrStart = SessionStartCapture(captureSession);
            if (hrStart < 0)
            {
                return (null, IsDeviceLostHr(hrStart) ? WgcCaptureStatus.DeviceLost : WgcCaptureStatus.Failed);
            }

            var slotRing = new DxgiFrameSlotRing($"wgc:{hwnd.ToInt64():X}", itemSize.Width, itemSize.Height);
            var session = new WgcSession(
                key,
                device,
                captureItem,
                framePool,
                captureSession,
                stagingTexture,
                slotRing,
                itemSize.Width,
                itemSize.Height);

            // Transfer ownership to session
            captureItem = IntPtr.Zero;
            framePool = IntPtr.Zero;
            captureSession = IntPtr.Zero;
            stagingTexture = IntPtr.Zero;
            deviceTransferred = true;
            return (session, WgcCaptureStatus.Success);
        }
        finally
        {
            ComRelease(ref poolStatics2);
            ComRelease(ref itemInterop);
            CloseAndRelease(ref captureSession);
            CloseAndRelease(ref framePool);
            ComRelease(ref captureItem);
            ComRelease(ref stagingTexture);
            if (!deviceTransferred)
            {
                device.Release();
            }
        }
    }

    private static WgcDevice? GetOrCreateSharedDevice()
    {
        lock (DeviceLock)
        {
            if (_sharedDevice != null && _sharedDevice.TryAddRef())
            {
                return _sharedDevice;
            }

            var created = CreateSharedDeviceInternal();
            if (created == null)
            {
                return null;
            }

            _sharedDevice = created;
            _ = created.TryAddRef(); // Caller ref
            return created;
        }
    }

    private static WgcDevice? CreateSharedDeviceInternal()
    {
        IntPtr d3dDevice = IntPtr.Zero;
        IntPtr context = IntPtr.Zero;
        IntPtr multithread = IntPtr.Zero;
        IntPtr dxgiDevice = IntPtr.Zero;
        IntPtr inspectableDevice = IntPtr.Zero;
        IntPtr winrtDevice = IntPtr.Zero;

        try
        {
            uint* featureLevels = stackalloc uint[3] { 0xB000u, 0xA100u, 0xA000u };
            int hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                featureLevels,
                3u,
                D3D11_SDK_VERSION,
                out d3dDevice,
                out _,
                out context);

            if (hr < 0 || d3dDevice == IntPtr.Zero || context == IntPtr.Zero)
            {
                ComRelease(ref context);
                ComRelease(ref d3dDevice);

                hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    featureLevels,
                    3u,
                    D3D11_SDK_VERSION,
                    out d3dDevice,
                    out _,
                    out context);

                if (hr < 0 || d3dDevice == IntPtr.Zero || context == IntPtr.Zero)
                {
                    return null;
                }
            }

            if (ComQueryInterface(d3dDevice, in IID_ID3D10Multithread, out multithread) >= 0 && multithread != IntPtr.Zero)
            {
                _ = MultithreadSetMultithreadProtected(multithread, 1);
            }

            int hrDxgi = ComQueryInterface(d3dDevice, in IID_IDXGIDevice, out dxgiDevice);
            if (hrDxgi < 0 || dxgiDevice == IntPtr.Zero)
            {
                return null;
            }

            int hrWinrt = NativeMethods.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out inspectableDevice);
            if (hrWinrt < 0 || inspectableDevice == IntPtr.Zero)
            {
                return null;
            }

            int hrQiDevice = ComQueryInterface(inspectableDevice, in IID_IDirect3DDevice, out winrtDevice);
            if (hrQiDevice < 0 || winrtDevice == IntPtr.Zero)
            {
                return null;
            }

            var device = new WgcDevice(d3dDevice, context, winrtDevice);
            d3dDevice = IntPtr.Zero;
            context = IntPtr.Zero;
            winrtDevice = IntPtr.Zero;
            return device;
        }
        finally
        {
            ComRelease(ref multithread);
            ComRelease(ref dxgiDevice);
            ComRelease(ref inspectableDevice);
            ComRelease(ref winrtDevice);
            ComRelease(ref context);
            ComRelease(ref d3dDevice);
        }
    }

    private static void ResetSharedDeviceAndEvictSessions(WgcDevice lostDevice)
    {
        List<WgcSession>? toDispose = null;
        WgcDevice? detachedDevice = null;

        lock (RegistryLock)
        {
            if (Sessions.Count > 0)
            {
                toDispose = new List<WgcSession>(Sessions.Values);
                Sessions.Clear();
            }
        }

        lock (DeviceLock)
        {
            if (ReferenceEquals(_sharedDevice, lostDevice))
            {
                detachedDevice = _sharedDevice;
                _sharedDevice = null;
            }
        }

        DisposeSessionList(toDispose);
        detachedDevice?.Release();
    }

    private static void RemoveAndDisposeSession(WgcSessionKey key, WgcSession expectedSession)
    {
        WgcSession? removed = null;
        lock (RegistryLock)
        {
            if (Sessions.TryGetValue(key, out var current) && ReferenceEquals(current, expectedSession))
            {
                Sessions.Remove(key);
                removed = current;
            }
        }

        removed?.Dispose();
    }

    private static void CollectLruEvictionsLocked(WgcSessionKey protectedKey, ref List<WgcSession>? evicted)
    {
        while (Sessions.Count > 1)
        {
            long totalVram = 0;
            foreach (var s in Sessions.Values)
            {
                totalVram += s.EstimatedVramBytes;
            }

            if (Sessions.Count <= MaxSessions && totalVram <= MaxPoolVramBytes)
            {
                break;
            }

            bool foundVictim = false;
            WgcSessionKey victimKey = default;
            long oldestTicks = long.MaxValue;

            foreach (var kvp in Sessions)
            {
                if (kvp.Key == protectedKey)
                {
                    continue;
                }

                long access = kvp.Value.LastAccessTicks;
                if (!foundVictim || access < oldestTicks)
                {
                    foundVictim = true;
                    oldestTicks = access;
                    victimKey = kvp.Key;
                }
            }

            if (!foundVictim)
            {
                break;
            }

            if (Sessions.Remove(victimKey, out var victim))
            {
                evicted ??= new List<WgcSession>();
                evicted.Add(victim);
            }
        }
    }

    private static void DisposeSessionList(List<WgcSession>? sessions)
    {
        if (sessions == null || sessions.Count == 0)
        {
            return;
        }

        for (int i = 0; i < sessions.Count; i++)
        {
            sessions[i].Dispose();
        }
    }

    private static bool TryBuildSessionKey(IntPtr hwnd, out WgcSessionKey key)
    {
        key = default;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0)
        {
            return false;
        }

        long creationFileTime = 0;
        IntPtr hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            bInheritHandle: false,
            unchecked((int)pid));

        if (hProcess != IntPtr.Zero)
        {
            try
            {
                _ = NativeMethods.GetProcessTimes(hProcess, out creationFileTime, out _, out _, out _);
            }
            finally
            {
                NativeMethods.CloseHandle(hProcess);
            }
        }

        key = new WgcSessionKey(hwnd, pid, creationFileTime);
        return true;
    }

    private static int CreateStagingTextureLocked(IntPtr d3dDevice, int width, int height, out IntPtr stagingTexture)
    {
        stagingTexture = IntPtr.Zero;
        if (d3dDevice == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return DXGI_ERROR_DEVICE_REMOVED;
        }

        var desc = new DxgiCapture.D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DxgiCapture.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        return DeviceCreateTexture2D(d3dDevice, in desc, IntPtr.Zero, out stagingTexture);
    }

    private static bool IsDeviceLostHr(int hr) =>
        hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET;

    private static void BlitFromPinnedPointer(
        nint srcRoiPtr,
        int srcStride,
        Bitmap dstBitmap,
        int copyWidth,
        int copyHeight)
    {
        var rect = new Rectangle(0, 0, copyWidth, copyHeight);
        BitmapData dstData = dstBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            long rowBytes = (long)copyWidth * 4L;
            byte* pSrc = (byte*)srcRoiPtr;
            byte* pDst = (byte*)dstData.Scan0;
            for (int y = 0; y < copyHeight; y++)
            {
                Buffer.MemoryCopy(
                    pSrc + ((long)y * srcStride),
                    pDst + ((long)y * dstData.Stride),
                    rowBytes,
                    rowBytes);
            }
        }
        finally
        {
            dstBitmap.UnlockBits(dstData);
        }
    }

    // =========================================================================
    // MTA Apartment Initialization Helpers
    // =========================================================================

    private static T RunInMta<T>(Func<T> action)
    {
        int hr = NativeMethods.RoInitialize(NativeMethods.RO_INIT_MULTITHREADED);
        if (hr == S_OK || hr == S_FALSE)
        {
            try
            {
                return action();
            }
            finally
            {
                NativeMethods.RoUninitialize();
            }
        }

        if (hr == RPC_E_CHANGED_MODE)
        {
            return Task.Run(() =>
            {
                int tpHr = NativeMethods.RoInitialize(NativeMethods.RO_INIT_MULTITHREADED);
                if (tpHr == S_OK || tpHr == S_FALSE)
                {
                    try
                    {
                        return action();
                    }
                    finally
                    {
                        NativeMethods.RoUninitialize();
                    }
                }

                return action();
            }).GetAwaiter().GetResult();
        }

        return action();
    }

    private static void RunInMta(Action action)
    {
        _ = RunInMta(() =>
        {
            action();
            return 0;
        });
    }

    private static int GetActivationFactory(string className, Guid iid, out IntPtr factory)
    {
        factory = IntPtr.Zero;
        int hrStr = NativeMethods.WindowsCreateString(className, (uint)className.Length, out IntPtr hString);
        if (hrStr < 0 || hString == IntPtr.Zero)
        {
            return hrStr;
        }

        try
        {
            return NativeMethods.RoGetActivationFactory(hString, ref iid, out factory);
        }
        finally
        {
            _ = NativeMethods.WindowsDeleteString(hString);
        }
    }

    // =========================================================================
    // Exact x64 COM / WinRT VTable Unmanaged Function-Pointer Wrappers
    // =========================================================================

    private static int ComQueryInterface(IntPtr thisPtr, in Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;
        if (thisPtr == IntPtr.Zero)
        {
            return -1;
        }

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

    /// <summary>
    /// Queries <c>IClosable</c>, invokes <c>IClosable::Close()</c> (<c>vtbl[6]</c>), releases <c>IClosable</c>,
    /// and then releases the underlying COM pointer. Required for WGC frames, sessions, and frame pools.
    /// </summary>
    private static void CloseAndRelease(ref IntPtr ptr)
    {
        IntPtr current = ptr;
        if (current == IntPtr.Zero)
        {
            return;
        }

        ptr = IntPtr.Zero;
        IntPtr closable = IntPtr.Zero;
        try
        {
            if (ComQueryInterface(current, in IID_IClosable, out closable) >= 0 && closable != IntPtr.Zero)
            {
                void** cVtbl = *(void***)closable;
                var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)cVtbl[Slot_Close];
                _ = closeFn(closable);
            }
        }
        finally
        {
            ComRelease(ref closable);
            ComRelease(ref current);
        }
    }

    // IGraphicsCaptureItemInterop::CreateForWindow -> VTable[3]
    private static int CaptureItemInteropCreateForWindow(
        IntPtr interop,
        IntPtr hwnd,
        in Guid riid,
        out IntPtr item)
    {
        item = IntPtr.Zero;
        void** vtbl = *(void***)interop;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[Slot_CreateForWindow];
        fixed (Guid* pRiid = &riid)
        fixed (IntPtr* pOut = &item)
        {
            return fn(interop, hwnd, pRiid, pOut);
        }
    }

    // IGraphicsCaptureItem::get_Size -> VTable[7]
    private static int CaptureItemGetSize(IntPtr item, out SizeInt32 size)
    {
        size = default;
        void** vtbl = *(void***)item;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, SizeInt32*, int>)vtbl[Slot_Item_GetSize];
        fixed (SizeInt32* pSize = &size)
        {
            return fn(item, pSize);
        }
    }

    // IDirect3D11CaptureFramePoolStatics2::CreateFreeThreaded -> VTable[6]
    private static int FramePoolStatics2CreateFreeThreaded(
        IntPtr statics2,
        IntPtr winrtDevice,
        int pixelFormat,
        int numberOfBuffers,
        SizeInt32 size,
        out IntPtr framePool)
    {
        framePool = IntPtr.Zero;
        void** vtbl = *(void***)statics2;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, IntPtr*, int>)vtbl[Slot_FramePoolStatics2_CreateFreeThreaded];
        fixed (IntPtr* pOut = &framePool)
        {
            return fn(statics2, winrtDevice, pixelFormat, numberOfBuffers, size, pOut);
        }
    }

    // IDirect3D11CaptureFramePool::Recreate -> VTable[6]
    private static int FramePoolRecreate(
        IntPtr framePool,
        IntPtr winrtDevice,
        int pixelFormat,
        int numberOfBuffers,
        SizeInt32 size)
    {
        void** vtbl = *(void***)framePool;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, int>)vtbl[Slot_FramePool_Recreate];
        return fn(framePool, winrtDevice, pixelFormat, numberOfBuffers, size);
    }

    // IDirect3D11CaptureFramePool::TryGetNextFrame -> VTable[7]
    private static int FramePoolTryGetNextFrame(IntPtr framePool, out IntPtr frame)
    {
        frame = IntPtr.Zero;
        void** vtbl = *(void***)framePool;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[Slot_FramePool_TryGetNextFrame];
        fixed (IntPtr* pOut = &frame)
        {
            return fn(framePool, pOut);
        }
    }

    // IDirect3D11CaptureFramePool::CreateCaptureSession -> VTable[10]
    private static int FramePoolCreateCaptureSession(IntPtr framePool, IntPtr item, out IntPtr session)
    {
        session = IntPtr.Zero;
        void** vtbl = *(void***)framePool;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)vtbl[Slot_FramePool_CreateCaptureSession];
        fixed (IntPtr* pOut = &session)
        {
            return fn(framePool, item, pOut);
        }
    }

    // IDirect3D11CaptureFrame::get_Surface -> VTable[6]
    private static int FrameGetSurface(IntPtr frame, out IntPtr surface)
    {
        surface = IntPtr.Zero;
        void** vtbl = *(void***)frame;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[Slot_Frame_GetSurface];
        fixed (IntPtr* pOut = &surface)
        {
            return fn(frame, pOut);
        }
    }

    // IDirect3D11CaptureFrame::get_ContentSize -> VTable[8]
    private static int FrameGetContentSize(IntPtr frame, out SizeInt32 size)
    {
        size = default;
        void** vtbl = *(void***)frame;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, SizeInt32*, int>)vtbl[Slot_Frame_GetContentSize];
        fixed (SizeInt32* pSize = &size)
        {
            return fn(frame, pSize);
        }
    }

    // IDirect3DDxgiInterfaceAccess::GetInterface -> VTable[3]
    private static int DxgiAccessGetInterface(IntPtr access, in Guid riid, out IntPtr ppvObject)
    {
        ppvObject = IntPtr.Zero;
        void** vtbl = *(void***)access;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[Slot_GetInterface];
        fixed (Guid* pRiid = &riid)
        fixed (IntPtr* ppv = &ppvObject)
        {
            return fn(access, pRiid, ppv);
        }
    }

    // IGraphicsCaptureSession::StartCapture -> VTable[6]
    private static int SessionStartCapture(IntPtr session)
    {
        void** vtbl = *(void***)session;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[Slot_Session_StartCapture];
        return fn(session);
    }

    // IGraphicsCaptureSession2::put_IsCursorCaptureEnabled -> VTable[7]
    private static int Session2PutIsCursorCaptureEnabled(IntPtr session2, byte enabled)
    {
        void** vtbl = *(void***)session2;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)vtbl[Slot_Session2_PutIsCursorCaptureEnabled];
        return fn(session2, enabled);
    }

    // IGraphicsCaptureSession3::put_IsBorderRequired -> VTable[7]
    private static int Session3PutIsBorderRequired(IntPtr session3, byte required)
    {
        void** vtbl = *(void***)session3;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)vtbl[Slot_Session3_PutIsBorderRequired];
        return fn(session3, required);
    }

    // ID3D10Multithread::SetMultithreadProtected -> VTable[5]
    private static int MultithreadSetMultithreadProtected(IntPtr multithread, int bMTProtect)
    {
        void** vtbl = *(void***)multithread;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[Slot_SetMultithreadProtected];
        return fn(multithread, bMTProtect);
    }

    // ID3D11Device::CreateTexture2D -> VTable[5]
    private static int DeviceCreateTexture2D(
        IntPtr device,
        in DxgiCapture.D3D11_TEXTURE2D_DESC desc,
        IntPtr initialData,
        out IntPtr ppTexture2D)
    {
        ppTexture2D = IntPtr.Zero;
        void** vtbl = *(void***)device;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, DxgiCapture.D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)vtbl[Slot_D3D11Device_CreateTexture2D];
        fixed (DxgiCapture.D3D11_TEXTURE2D_DESC* pDesc = &desc)
        fixed (IntPtr* pOut = &ppTexture2D)
        {
            return fn(device, pDesc, initialData, pOut);
        }
    }

    // ID3D11Device::GetDeviceRemovedReason -> VTable[39]
    private static int DeviceGetDeviceRemovedReason(IntPtr device)
    {
        void** vtbl = *(void***)device;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[Slot_D3D11Device_GetDeviceRemovedReason];
        return fn(device);
    }

    // ID3D11Texture2D::GetDesc -> VTable[10] (void return)
    private static void Texture2DGetDesc(IntPtr texture2D, out DxgiCapture.D3D11_TEXTURE2D_DESC desc)
    {
        desc = default;
        void** vtbl = *(void***)texture2D;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, DxgiCapture.D3D11_TEXTURE2D_DESC*, void>)vtbl[Slot_D3D11Texture2D_GetDesc];
        fixed (DxgiCapture.D3D11_TEXTURE2D_DESC* pDesc = &desc)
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
        out DxgiCapture.D3D11_MAPPED_SUBRESOURCE mapped)
    {
        mapped = default;
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, DxgiCapture.D3D11_MAPPED_SUBRESOURCE*, int>)vtbl[Slot_D3D11Context_Map];
        fixed (DxgiCapture.D3D11_MAPPED_SUBRESOURCE* pMapped = &mapped)
        {
            return fn(context, resource, subresource, mapType, mapFlags, pMapped);
        }
    }

    // ID3D11DeviceContext::Unmap -> VTable[15] (void return)
    private static void ContextUnmap(IntPtr context, IntPtr resource, uint subresource)
    {
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)vtbl[Slot_D3D11Context_Unmap];
        fn(context, resource, subresource);
    }

    // ID3D11DeviceContext::CopySubresourceRegion -> VTable[46] (void return)
    private static void ContextCopySubresourceRegion(
        IntPtr context,
        IntPtr dstResource,
        uint dstSubresource,
        uint dstX,
        uint dstY,
        uint dstZ,
        IntPtr srcResource,
        uint srcSubresource,
        in D3D11_BOX srcBox)
    {
        void** vtbl = *(void***)context;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, uint, IntPtr, uint, D3D11_BOX*, void>)vtbl[Slot_D3D11Context_CopySubresourceRegion];
        fixed (D3D11_BOX* pBox = &srcBox)
        {
            fn(context, dstResource, dstSubresource, dstX, dstY, dstZ, srcResource, srcSubresource, pBox);
        }
    }
}
