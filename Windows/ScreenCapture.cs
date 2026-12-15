using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

public readonly record struct ScreenCaptureMetadata(
    int CaptureWidth,
    int CaptureHeight,
    int ImageWidth,
    int ImageHeight,
    double ScaleX,
    double ScaleY,
    string CaptureBackend,
    string? CaptureBackendFallbackReason,
    bool CursorDrawn,
    int PostClampRegionOffsetX,
    int PostClampRegionOffsetY,
    int OriginX,
    int OriginY);

public static class ScreenCapture
{
    private static readonly IReadOnlyList<string> ValidCaptureBackends = ["auto", "wgc", "dxgi", "print_window"];
    private static readonly ImageCodecInfo? CachedJpegEncoder =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    [ThreadStatic]
    internal static int LastZOrderCloakedQueryCount;

    [ThreadStatic]
    internal static IntPtr LastZOrderTrackedHwnd;

    [ThreadStatic]
    internal static int LastZOrderTrackedHwndCloakedQueries;

    /// <summary>
    /// Checks if DXGI Desktop Duplication / GPU display capture is supported and active in the current session.
    /// </summary>
    public static bool IsDxgiSupported() => DxgiCapture.IsSupported();

    /// <summary>
    /// Validates optional ROI region coordinates. If any of the 4 parameters is provided, all 4 must be finite
    /// and width/height must be strictly positive.
    /// </summary>
    public static bool ValidateOptionalRegion(
        double? x,
        double? y,
        double? width,
        double? height,
        string prefix = "")
    {
        bool anyProvided = x.HasValue || y.HasValue || width.HasValue || height.HasValue;
        if (!anyProvided)
        {
            return false;
        }

        if (!x.HasValue || !y.HasValue || !width.HasValue || !height.HasValue)
        {
            throw new ArgumentException(
                $"Region capture requires all four parameters: {prefix}x, {prefix}y, {prefix}width, and {prefix}height.");
        }

        if (!double.IsFinite(x.Value) || !double.IsFinite(y.Value) ||
            !double.IsFinite(width.Value) || !double.IsFinite(height.Value))
        {
            throw new ArgumentException($"Region parameters ({prefix}x, {prefix}y, {prefix}width, {prefix}height) must be finite numbers.");
        }

        if (width.Value <= 0 || height.Value <= 0)
        {
            throw new ArgumentException($"Region dimensions ({prefix}width, {prefix}height) must be > 0.");
        }

        return true;
    }

    public static ImageCaptureConfig ApplyOverrides(
        ImageCaptureConfig baseCfg,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool? drawCursorOverride = null)
    {
        string fmt = baseCfg.Format;
        if (!string.IsNullOrWhiteSpace(formatOverride))
        {
            string normFmt = formatOverride.Trim().ToLowerInvariant();
            fmt = normFmt switch
            {
                "png" => "png",
                "jpg" or "jpeg" => "jpg",
                _ => throw new ArgumentException($"Invalid format '{formatOverride}'. Supported formats are: png, jpg.")
            };
        }

        int? maxDim = baseCfg.MaxDimension;
        if (maxDimensionOverride.HasValue)
        {
            if (maxDimensionOverride.Value < ImageCaptureConfig.MinimumDimension)
            {
                throw new ArgumentException($"max_dimension must be >= {ImageCaptureConfig.MinimumDimension}.");
            }
            maxDim = maxDimensionOverride.Value;
        }

        return new ImageCaptureConfig
        {
            Format = fmt,
            JpegQuality = baseCfg.JpegQuality,
            MaxDimension = maxDim,
            ScaleDownAfterMaxSize = baseCfg.ScaleDownAfterMaxSize,
            DiscardBelowPixelCount = baseCfg.DiscardBelowPixelCount,
            CaptureTimeout = baseCfg.CaptureTimeout,
            DrawCursor = drawCursorOverride ?? baseCfg.DrawCursor
        };
    }

    internal static string ResolveRequestedCaptureBackend(string? captureBackendOverride)
    {
        string raw = string.IsNullOrWhiteSpace(captureBackendOverride)
            ? OcuConfig.LoadCaptureBackend()
            : captureBackendOverride;

        if (!OcuConfig.TryNormalizeCaptureBackend(raw, out string normalized))
        {
            throw new CoordinateTransformException(
                ProblemDetails.InvalidCaptureBackend(
                    $"Invalid capture_backend '{raw}'.",
                    allowed: ValidCaptureBackends,
                    hint: "Use one of: auto, wgc, dxgi, print_window."));
        }

        return normalized;
    }

    internal static IReadOnlyList<string> GetAvailableWindowBackends(IntPtr hwnd)
    {
        var list = new List<string>(4) { "auto" };
        if (DxgiCapture.IsSupported())
        {
            list.Add("dxgi");
        }
        if (WgcCapture.IsSupported && hwnd != IntPtr.Zero)
        {
            list.Add("wgc");
        }
        if (hwnd != IntPtr.Zero)
        {
            list.Add("print_window");
        }
        return list;
    }

    internal static IReadOnlyList<string> GetAvailableScreenBackends()
    {
        var list = new List<string>(2) { "auto" };
        if (DxgiCapture.IsSupported())
        {
            list.Add("dxgi");
        }
        return list;
    }

    internal static bool TryResolveWindowProcessIdentity(IntPtr hwnd, out int pid, out long creationFileTime)
    {
        pid = 0;
        creationFileTime = 0;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
        {
            return false;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint rawPid);
        if (rawPid == 0)
        {
            return false;
        }

        pid = unchecked((int)rawPid);
        IntPtr hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            bInheritHandle: false,
            pid);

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

        return true;
    }

    /// <summary>
    /// Enumerates all connected display monitors via the shared 5-metric + 1,000 ms QPC topology cache.
    /// Guarantees that the primary monitor is the first element in the returned list.
    /// </summary>
    public static List<DisplayDescriptor> GetDisplays()
    {
        var topology = DxgiCapture.GetCachedTopology();
        return [.. topology.DisplayDescriptors];
    }

    internal static void ResolveScreenCaptureRect(
        string display,
        double? regionX,
        double? regionY,
        double? regionWidth,
        double? regionHeight,
        out int captureX,
        out int captureY,
        out int captureWidth,
        out int captureHeight,
        out string normDisplay,
        out CachedMonitorTopology topology,
        out Frame? regionFrame,
        bool buildRegionFrame = false)
    {
        bool hasRegion = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight);
        topology = DxgiCapture.GetCachedTopology();
        normDisplay = string.IsNullOrWhiteSpace(display) ? "all" : display.Trim().ToLowerInvariant();

        int baseX;
        int baseY;
        int baseWidth;
        int baseHeight;

        if (normDisplay == "all")
        {
            baseX = topology.VirtualX;
            baseY = topology.VirtualY;
            baseWidth = topology.VirtualWidth;
            baseHeight = topology.VirtualHeight;

            if (baseWidth <= 0 || baseHeight <= 0)
            {
                baseX = 0;
                baseY = 0;
                baseWidth = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
                baseHeight = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            }
        }
        else
        {
            DisplayDescriptor? target = null;
            var descriptors = topology.DisplayDescriptors;
            if (int.TryParse(normDisplay, out int displayIdx))
            {
                for (int i = 0; i < descriptors.Length; i++)
                {
                    if (descriptors[i].Index == displayIdx)
                    {
                        target = descriptors[i];
                        break;
                    }
                }
            }

            if (target == null)
            {
                for (int i = 0; i < descriptors.Length; i++)
                {
                    if (string.Equals(descriptors[i].Name, normDisplay, StringComparison.OrdinalIgnoreCase))
                    {
                        target = descriptors[i];
                        break;
                    }
                }
            }

            if (target == null)
            {
                throw new ArgumentException($"displayNotFound(\"{display}\")");
            }

            baseX = (int)Math.Round(target.Bounds.X);
            baseY = (int)Math.Round(target.Bounds.Y);
            baseWidth = (int)Math.Round(target.Bounds.Width);
            baseHeight = (int)Math.Round(target.Bounds.Height);
        }

        if (baseWidth <= 0) baseWidth = 1920;
        if (baseHeight <= 0) baseHeight = 1080;

        regionFrame = null;
        if (hasRegion)
        {
            int relX = (int)Math.Round(regionX!.Value);
            int relY = (int)Math.Round(regionY!.Value);
            captureWidth = Math.Clamp((int)Math.Round(regionWidth!.Value), 1, 16384);
            captureHeight = Math.Clamp((int)Math.Round(regionHeight!.Value), 1, 16384);
            captureX = baseX + relX;
            captureY = baseY + relY;
            if (buildRegionFrame)
            {
                regionFrame = new Frame(relX, relY, captureWidth, captureHeight);
            }
        }
        else
        {
            captureX = baseX;
            captureY = baseY;
            captureWidth = baseWidth;
            captureHeight = baseHeight;
        }
    }

    internal static bool TryAcquireScreenRegionLease(
        string display,
        double? regionX,
        double? regionY,
        double? regionWidth,
        double? regionHeight,
        bool fastNonBlocking,
        out DxgiFrameLease lease,
        out int screenX,
        out int screenY)
    {
        ResolveScreenCaptureRect(
            display,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            out screenX,
            out screenY,
            out int captureWidth,
            out int captureHeight,
            out _,
            out _,
            out _,
            buildRegionFrame: false);

        uint? dxgiTimeout = fastNonBlocking ? 0u : null;
        return DxgiCapture.TryAcquireRegionLease(
            screenX,
            screenY,
            captureWidth,
            captureHeight,
            IntPtr.Zero,
            dxgiTimeout,
            out lease);
    }

    internal static bool TryAcquireWindowRegionLease(
        IntPtr hwnd,
        bool clientOnly,
        double? regionX,
        double? regionY,
        double? regionWidth,
        double? regionHeight,
        bool fastNonBlocking,
        out DxgiFrameLease lease,
        out int screenX,
        out int screenY)
    {
        lease = default;
        screenX = 0;
        screenY = 0;

        bool hasRegion = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight, "region_");
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        int baseScreenX;
        int baseScreenY;
        int baseWidth;
        int baseHeight;

        if (clientOnly)
        {
            if (!NativeMethods.TryGetCapturableWindowRect(hwnd, out _) ||
                !NativeMethods.TryGetClientScreenRect(hwnd, out var clientRect))
            {
                return false;
            }

            baseScreenX = clientRect.Left;
            baseScreenY = clientRect.Top;
            baseWidth = clientRect.Right - clientRect.Left;
            baseHeight = clientRect.Bottom - clientRect.Top;
        }
        else
        {
            if (!NativeMethods.TryGetWindowScreenRect(hwnd, out var winRect))
            {
                return false;
            }

            baseScreenX = winRect.Left;
            baseScreenY = winRect.Top;
            baseWidth = winRect.Right - winRect.Left;
            baseHeight = winRect.Bottom - winRect.Top;
        }

        if (baseWidth <= 0 || baseHeight <= 0)
        {
            return false;
        }

        int roiW;
        int roiH;
        if (hasRegion)
        {
            int relX = (int)Math.Round(regionX!.Value);
            int relY = (int)Math.Round(regionY!.Value);
            roiW = Math.Clamp((int)Math.Round(regionWidth!.Value), 1, 16384);
            roiH = Math.Clamp((int)Math.Round(regionHeight!.Value), 1, 16384);
            screenX = baseScreenX + relX;
            screenY = baseScreenY + relY;
        }
        else
        {
            screenX = baseScreenX;
            screenY = baseScreenY;
            roiW = baseWidth;
            roiH = baseHeight;
        }

        uint? dxgiTimeout = fastNonBlocking ? 0u : null;
        return DxgiCapture.TryAcquireRegionLease(
            screenX,
            screenY,
            roiW,
            roiH,
            hwnd,
            dxgiTimeout,
            out lease);
    }

    private static (Bitmap Bitmap, string NormDisplay, List<DisplayDescriptor> Displays, Frame? RegionFrame, string ResolvedBackend, string? FallbackReason, int CaptureX, int CaptureY, int VirtualX, int VirtualY, int VirtualWidth, int VirtualHeight) CaptureScreenBitmapCore(
        string display,
        double? regionX,
        double? regionY,
        double? regionWidth,
        double? regionHeight,
        bool fastNonBlocking = false,
        string? captureBackendOverride = null)
    {
        string requestedBackend = ResolveRequestedCaptureBackend(captureBackendOverride);
        if (requestedBackend == "print_window")
        {
            throw new CoordinateTransformException(
                ProblemDetails.InvalidCaptureBackend(
                    "capture_backend='print_window' requires a target window and cannot be used for screen-only capture.",
                    allowed: GetAvailableScreenBackends(),
                    hint: "Use 'auto' or 'dxgi' for screen capture."));
        }

        if (requestedBackend == "wgc")
        {
            throw new CoordinateTransformException(
                ProblemDetails.UnsupportedCaptureBackend(
                    "capture_backend='wgc' is only supported for window capture and cannot be used for screen-only capture.",
                    allowed: GetAvailableScreenBackends(),
                    hint: "Use 'auto' or 'dxgi' for screen capture."));
        }

        ResolveScreenCaptureRect(
            display,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            out int captureX,
            out int captureY,
            out int captureWidth,
            out int captureHeight,
            out string norm,
            out var topology,
            out var regionFrame,
            buildRegionFrame: true);

        int virtualX = topology.VirtualWidth > 0 && topology.VirtualHeight > 0 ? topology.VirtualX : 0;
        int virtualY = topology.VirtualWidth > 0 && topology.VirtualHeight > 0 ? topology.VirtualY : 0;
        int virtualW = topology.VirtualWidth > 0 ? topology.VirtualWidth : NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
        int virtualH = topology.VirtualHeight > 0 ? topology.VirtualHeight : NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        if (virtualW <= 0) virtualW = captureWidth;
        if (virtualH <= 0) virtualH = captureHeight;

        List<DisplayDescriptor> displays = [.. topology.DisplayDescriptors];

        uint? dxgiTimeout = fastNonBlocking ? 0u : null;
        Bitmap? capturedBitmap = null;
        string resolvedBackend;
        string? fallbackReason = null;

        if (requestedBackend == "dxgi")
        {
            if (!DxgiCapture.IsSupported() ||
                !DxgiCapture.TryCaptureRegion(captureX, captureY, captureWidth, captureHeight, out capturedBitmap, dxgiTimeout) ||
                capturedBitmap == null)
            {
                capturedBitmap?.Dispose();
                throw new CoordinateTransformException(
                    ProblemDetails.UnsupportedCaptureBackend(
                        "Explicit capture_backend='dxgi' failed or is unavailable in this environment.",
                        allowed: GetAvailableScreenBackends(),
                        hint: "Retry with capture_backend='auto' to allow GDI fallback."));
            }

            resolvedBackend = "dxgi";
        }
        else
        {
            if (DxgiCapture.TryCaptureRegion(captureX, captureY, captureWidth, captureHeight, out capturedBitmap, dxgiTimeout) &&
                capturedBitmap != null)
            {
                resolvedBackend = "dxgi";
            }
            else
            {
                capturedBitmap?.Dispose();
                capturedBitmap = new Bitmap(captureWidth, captureHeight, PixelFormat.Format32bppArgb);
                try
                {
                    using var graphics = Graphics.FromImage(capturedBitmap);
                    graphics.CopyFromScreen(captureX, captureY, 0, 0, new Size(captureWidth, captureHeight), CopyPixelOperation.SourceCopy);
                }
                catch
                {
                    using var graphics = Graphics.FromImage(capturedBitmap);
                    graphics.Clear(Color.Black);
                }

                resolvedBackend = "gdi";
                fallbackReason = DxgiCapture.IsSupported() ? "dxgi_capture_failed" : "dxgi_unsupported";
            }
        }

        return (capturedBitmap, norm, displays, regionFrame, resolvedBackend, fallbackReason, captureX, captureY, virtualX, virtualY, virtualW, virtualH);
    }

    /// <summary>
    /// Captures the full virtual desktop, a specific display, or an exact ROI sub-rectangle (allocating only the ROI size).
    /// Applies OcuConfig image format (png/jpg), maxDimension scaling, capture_backend routing, and optional cursor overlay.
    /// </summary>
    public static ScreenSnapshot CaptureScreen(
        string display = "all",
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool ensureFreshAfterFocus = false,
        string? captureBackend = null,
        bool? drawCursor = null,
        bool includeCursor = true)
    {
        var cfg = ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), formatOverride, maxDimensionOverride, drawCursor);
        _ = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight);

        bool? freshFrameAcquired = ensureFreshAfterFocus
            ? WindowManager.EnsureFreshFrameForObservation(IntPtr.Zero, display)
            : null;

        var (capturedBitmap, norm, displays, regionFrame, resolvedBackend, fallbackReason, captureX, captureY, virtualX, virtualY, virtualW, virtualH) =
            CaptureScreenBitmapCore(
                display,
                regionX,
                regionY,
                regionWidth,
                regionHeight,
                fastNonBlocking: false,
                captureBackendOverride: captureBackend);

        using (capturedBitmap)
        {
            Bitmap encodeSource = capturedBitmap;
            Bitmap? cursorOverlayBitmap = null;
            bool cursorDrawn = false;
            try
            {
                if (cfg.DrawCursor)
                {
                    cursorOverlayBitmap = CursorService.CopyAndDrawCursorOverlay(
                        capturedBitmap,
                        captureX,
                        captureY,
                        out cursorDrawn);
                    encodeSource = cursorOverlayBitmap;
                }

                int capW = encodeSource.Width;
                int capH = encodeSource.Height;
                string base64 = EncodeBitmapToBase64(encodeSource, cfg, out int finalWidth, out int finalHeight, out string mimeType);
                var (scaleX, scaleY) = CoordinateTransform.ComputeScale(capW, capH, finalWidth, finalHeight);

                var basis = new CaptureCoordinateBasis(
                    BaseSpace: "screen",
                    RegionOffsetX: captureX - virtualX,
                    RegionOffsetY: captureY - virtualY,
                    CaptureWidth: capW,
                    CaptureHeight: capH,
                    ImageWidth: finalWidth,
                    ImageHeight: finalHeight,
                    BasisContainerWidth: virtualW,
                    BasisContainerHeight: virtualH);
                CoordinateTransform.RecordScreenBasis(basis);

                CursorState? cursorState = includeCursor
                    ? CursorService.GetCursorState(
                        coordinateSpace: "screen",
                        targetWindowBounds: null,
                        targetClientBounds: null,
                        basis: basis,
                        drawn: cursorDrawn)
                    : null;

                return new ScreenSnapshot
                {
                    Display = norm,
                    MimeType = mimeType,
                    Region = regionFrame,
                    Frame = new ScreenFrame
                    {
                        Width = finalWidth,
                        Height = finalHeight,
                        Base64 = base64
                    },
                    Displays = displays,
                    FreshFrameAcquired = freshFrameAcquired,
                    CaptureWidth = capW,
                    CaptureHeight = capH,
                    ImageWidth = finalWidth,
                    ImageHeight = finalHeight,
                    ScaleX = scaleX,
                    ScaleY = scaleY,
                    CaptureBackend = resolvedBackend,
                    CaptureBackendFallbackReason = fallbackReason,
                    Cursor = cursorState,
                    CursorDrawn = cursorDrawn
                };
            }
            finally
            {
                cursorOverlayBitmap?.Dispose();
            }
        }
    }

    /// <summary>
    /// Caller-agnostic zero-Base64 binary fast path for GET /api/screens/screenshot?raw=true.
    /// Encodes directly to byte[] without Base64 string allocation or decoding overhead for 30-60 FPS OpenCV/HttpClient loops.
    /// </summary>
    public static byte[] CaptureScreenRawBytes(
        string display,
        out int finalWidth,
        out int finalHeight,
        out string mimeType,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool ensureFreshAfterFocus = false) =>
        CaptureScreenRawBytes(
            display,
            out finalWidth,
            out finalHeight,
            out mimeType,
            out _,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            formatOverride,
            maxDimensionOverride,
            ensureFreshAfterFocus,
            captureBackend: null,
            drawCursor: null);

    public static byte[] CaptureScreenRawBytes(
        string display,
        out int finalWidth,
        out int finalHeight,
        out string mimeType,
        out ScreenCaptureMetadata metadata,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool ensureFreshAfterFocus = false,
        string? captureBackend = null,
        bool? drawCursor = null)
    {
        var cfg = ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), formatOverride, maxDimensionOverride, drawCursor);
        _ = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight);
        if (ensureFreshAfterFocus)
        {
            _ = WindowManager.EnsureFreshFrameForObservation(IntPtr.Zero, display);
        }

        var (capturedBitmap, _, _, _, resolvedBackend, fallbackReason, captureX, captureY, virtualX, virtualY, virtualW, virtualH) =
            CaptureScreenBitmapCore(
                display,
                regionX,
                regionY,
                regionWidth,
                regionHeight,
                fastNonBlocking: false,
                captureBackendOverride: captureBackend);

        using (capturedBitmap)
        {
            Bitmap encodeSource = capturedBitmap;
            Bitmap? cursorOverlayBitmap = null;
            bool cursorDrawn = false;
            try
            {
                if (cfg.DrawCursor)
                {
                    cursorOverlayBitmap = CursorService.CopyAndDrawCursorOverlay(
                        capturedBitmap,
                        captureX,
                        captureY,
                        out cursorDrawn);
                    encodeSource = cursorOverlayBitmap;
                }

                int capW = encodeSource.Width;
                int capH = encodeSource.Height;
                byte[] bytes = EncodeBitmapToBytes(encodeSource, cfg, out finalWidth, out finalHeight, out mimeType);
                var (scaleX, scaleY) = CoordinateTransform.ComputeScale(capW, capH, finalWidth, finalHeight);

                int postClampOffsetX = captureX - virtualX;
                int postClampOffsetY = captureY - virtualY;
                var basis = new CaptureCoordinateBasis(
                    BaseSpace: "screen",
                    RegionOffsetX: postClampOffsetX,
                    RegionOffsetY: postClampOffsetY,
                    CaptureWidth: capW,
                    CaptureHeight: capH,
                    ImageWidth: finalWidth,
                    ImageHeight: finalHeight,
                    BasisContainerWidth: virtualW,
                    BasisContainerHeight: virtualH);
                CoordinateTransform.RecordScreenBasis(basis);

                metadata = new ScreenCaptureMetadata(
                    CaptureWidth: capW,
                    CaptureHeight: capH,
                    ImageWidth: finalWidth,
                    ImageHeight: finalHeight,
                    ScaleX: scaleX,
                    ScaleY: scaleY,
                    CaptureBackend: resolvedBackend,
                    CaptureBackendFallbackReason: fallbackReason,
                    CursorDrawn: cursorDrawn,
                    PostClampRegionOffsetX: postClampOffsetX,
                    PostClampRegionOffsetY: postClampOffsetY,
                    OriginX: captureX,
                    OriginY: captureY);

                return bytes;
            }
            finally
            {
                cursorOverlayBitmap?.Dispose();
            }
        }
    }

    /// <summary>
    /// Alias method for multi-monitor display capture.
    /// </summary>
    public static ScreenSnapshot CaptureDisplay(string displayIndexOrAll) =>
        CaptureScreen(displayIndexOrAll);

    /// <summary>
    /// Captures an unencoded Format32bppArgb Bitmap of a display or display-relative ROI for ScreenProbe.
    /// </summary>
    public static Bitmap CaptureScreenRegionBitmap(
        string display,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        bool fastNonBlocking = false)
    {
        var (capturedBitmap, _, _, _, _, _, _, _, _, _, _, _) = CaptureScreenBitmapCore(display, regionX, regionY, regionWidth, regionHeight, fastNonBlocking);
        return capturedBitmap;
    }

    /// <summary>
    /// Captures an unencoded Format32bppArgb Bitmap at absolute virtual-screen coordinates for ScreenProbe.
    /// </summary>
    public static Bitmap CaptureAbsoluteScreenRectBitmap(int screenX, int screenY, int width, int height, bool fastNonBlocking = false)
    {
        int w = Math.Clamp(width, 1, 16384);
        int h = Math.Clamp(height, 1, 16384);
        uint? dxgiTimeout = fastNonBlocking ? 0u : null;

        if (DxgiCapture.TryCaptureRegion(screenX, screenY, w, h, out Bitmap? dxgiBmp, dxgiTimeout) && dxgiBmp != null)
        {
            return dxgiBmp;
        }

        dxgiBmp?.Dispose();
        var gdiBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(gdiBmp);
            g.CopyFromScreen(screenX, screenY, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }
        catch
        {
            using var g = Graphics.FromImage(gdiBmp);
            g.Clear(Color.Black);
        }

        return gdiBmp;
    }

    /// <summary>
    /// Captures the specified window bounds and returns a Base64-encoded image string.
    /// </summary>
    public static string? CaptureWindowPngBase64(Frame? bounds, IntPtr hwnd = default) =>
        CaptureWindowImageBase64(bounds, hwnd, out _);

    public static string? CaptureWindowImageBase64(
        Frame? bounds,
        IntPtr hwnd,
        out string mimeType,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool clientOnly = false)
    {
        byte[]? bytes = CaptureWindowImageBytes(
            bounds,
            hwnd,
            out mimeType,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            formatOverride,
            maxDimensionOverride,
            clientOnly);

        return bytes != null ? Convert.ToBase64String(bytes) : null;
    }

    public static string? CaptureWindowImageBase64(
        Frame? bounds,
        IntPtr hwnd,
        out string mimeType,
        out ScreenCaptureMetadata metadata,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool clientOnly = false,
        string? captureBackend = null,
        bool? drawCursor = null)
    {
        byte[]? bytes = CaptureWindowImageBytes(
            bounds,
            hwnd,
            out mimeType,
            out metadata,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            formatOverride,
            maxDimensionOverride,
            clientOnly,
            captureBackend,
            drawCursor);

        return bytes != null ? Convert.ToBase64String(bytes) : null;
    }

    /// <summary>
    /// Walks upward in the Win32 top-level Z-order (GW_HWNDPREV) from hwnd's root window to verify that
    /// zero visible, non-iconic, non-cloaked higher-Z windows (including WS_EX_TOPMOST overlays) intersect
    /// [roiLeft, roiTop, roiRight, roiBottom], and that the ROI lies completely within virtual screen bounds.
    /// </summary>
    public static bool IsRectUnoccludedInZOrder(IntPtr hwnd, int roiLeft, int roiTop, int roiRight, int roiBottom)
    {
        LastZOrderCloakedQueryCount = 0;
        LastZOrderTrackedHwndCloakedQueries = 0;

        if (roiRight <= roiLeft || roiBottom <= roiTop)
        {
            return false;
        }

        int vX = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vY = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        if (vW <= 0 || vH <= 0)
        {
            vX = 0;
            vY = 0;
            vW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            vH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        }

        if (vW <= 0 || vH <= 0 ||
            roiLeft < vX ||
            roiTop < vY ||
            roiRight > ((long)vX + vW) ||
            roiBottom > ((long)vY + vH))
        {
            return false;
        }

        if (hwnd == IntPtr.Zero)
        {
            return true;
        }

        IntPtr rootHwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (rootHwnd == IntPtr.Zero)
        {
            rootHwnd = hwnd;
        }

        IntPtr above = NativeMethods.GetWindow(rootHwnd, NativeMethods.GW_HWNDPREV);
        int steps = 0;
        while (above != IntPtr.Zero)
        {
            if (++steps > 512)
            {
                return false;
            }

            if (NativeMethods.IsWindowVisible(above) &&
                !NativeMethods.IsIconic(above) &&
                NativeMethods.GetWindowRect(above, out var r) &&
                r.Right > r.Left &&
                r.Bottom > r.Top &&
                r.Left < roiRight &&
                r.Right > roiLeft &&
                r.Top < roiBottom &&
                r.Bottom > roiTop &&
                !QueryIsCloakedForZOrder(above))
            {
                return false;
            }

            above = NativeMethods.GetWindow(above, NativeMethods.GW_HWNDPREV);
        }

        return true;
    }

    private static bool QueryIsCloakedForZOrder(IntPtr hwnd)
    {
        LastZOrderCloakedQueryCount++;
        if (LastZOrderTrackedHwnd != IntPtr.Zero && hwnd == LastZOrderTrackedHwnd)
        {
            LastZOrderTrackedHwndCloakedQueries++;
        }
        return NativeMethods.IsCloaked(hwnd);
    }

    internal static bool EvaluateZOrderSequenceForTest(
        ReadOnlySpan<(bool Visible, bool Iconic, NativeMethods.RECT Rect, bool Cloaked)> higherWindows,
        int roiLeft,
        int roiTop,
        int roiRight,
        int roiBottom,
        out int cloakedQueries)
    {
        cloakedQueries = 0;
        if (roiRight <= roiLeft || roiBottom <= roiTop)
        {
            return false;
        }

        for (int i = 0; i < higherWindows.Length; i++)
        {
            ref readonly var w = ref higherWindows[i];
            if (w.Visible &&
                !w.Iconic &&
                w.Rect.Right > w.Rect.Left &&
                w.Rect.Bottom > w.Rect.Top &&
                w.Rect.Left < roiRight &&
                w.Rect.Right > roiLeft &&
                w.Rect.Top < roiBottom &&
                w.Rect.Bottom > roiTop)
            {
                cloakedQueries++;
                if (!w.Cloaked)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryCapturePrintWindowRegion(
        IntPtr hwnd,
        int fullWinWidth,
        int fullWinHeight,
        int pwCropX,
        int pwCropY,
        int roiW,
        int roiH,
        out Bitmap? resultBitmap)
    {
        resultBitmap = null;
        if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd) || fullWinWidth <= 0 || fullWinHeight <= 0)
        {
            return false;
        }

        if (pwCropX < 0 || pwCropY < 0 || pwCropX >= fullWinWidth || pwCropY >= fullWinHeight)
        {
            return false;
        }

        int clampedW = Math.Min(roiW, fullWinWidth - pwCropX);
        int clampedH = Math.Min(roiH, fullWinHeight - pwCropY);
        if (clampedW <= 0 || clampedH <= 0)
        {
            return false;
        }

        bool isFullWindow = pwCropX == 0 && pwCropY == 0 && clampedW == fullWinWidth && clampedH == fullWinHeight;
        var fullWindowBmp = new Bitmap(fullWinWidth, fullWinHeight, PixelFormat.Format32bppArgb);
        bool pwOk = false;
        try
        {
            using (var g = Graphics.FromImage(fullWindowBmp))
            {
                IntPtr hdc = g.GetHdc();
                try
                {
                    pwOk = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            if (!pwOk || !HasNonBlackContent(fullWindowBmp))
            {
                fullWindowBmp.Dispose();
                return false;
            }

            if (isFullWindow)
            {
                resultBitmap = fullWindowBmp;
                return true;
            }

            Bitmap cropped = fullWindowBmp.Clone(
                new Rectangle(pwCropX, pwCropY, clampedW, clampedH),
                PixelFormat.Format32bppArgb);
            fullWindowBmp.Dispose();
            resultBitmap = cropped;
            return true;
        }
        catch
        {
            fullWindowBmp.Dispose();
            return false;
        }
    }

    private static bool TryCaptureGdiRegion(int screenX, int screenY, int width, int height, out Bitmap? bitmap)
    {
        bitmap = null;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var gdiBmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(gdiBmp);
            g.CopyFromScreen(screenX, screenY, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
            bitmap = gdiBmp;
            return true;
        }
        catch
        {
            gdiBmp.Dispose();
            return false;
        }
    }

    private static Bitmap? CaptureWindowRawBitmapCore(
        Frame? bounds,
        IntPtr hwnd,
        double? regionX,
        double? regionY,
        double? regionWidth,
        double? regionHeight,
        bool clientOnly,
        int discardBelowPixelCount,
        bool fastNonBlocking,
        string? captureBackendOverride,
        out string resolvedBackend,
        out string? fallbackReason,
        out int originX,
        out int originY,
        out int postClampOffsetX,
        out int postClampOffsetY,
        out int baseContainerWidth,
        out int baseContainerHeight)
    {
        resolvedBackend = "gdi";
        fallbackReason = null;
        originX = 0;
        originY = 0;
        postClampOffsetX = 0;
        postClampOffsetY = 0;
        baseContainerWidth = 0;
        baseContainerHeight = 0;

        bool hasRegion = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight, "region_");
        string requestedBackend = ResolveRequestedCaptureBackend(captureBackendOverride);

        if (hwnd != IntPtr.Zero && !NativeMethods.IsWindow(hwnd))
        {
            if (requestedBackend != "auto")
            {
                throw new CoordinateTransformException(
                    ProblemDetails.UnsupportedCaptureBackend(
                        $"Target window handle is invalid for explicit capture_backend='{requestedBackend}'.",
                        allowed: GetAvailableWindowBackends(hwnd)));
            }
            return null;
        }

        if (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd))
        {
            if (requestedBackend != "auto")
            {
                throw new CoordinateTransformException(ProblemDetails.WindowMinimized());
            }
            return null;
        }

        int fullWinX;
        int fullWinY;
        int fullWinWidth;
        int fullWinHeight;
        int baseScreenX;
        int baseScreenY;
        int baseWidth;
        int baseHeight;
        int pwOffsetX = 0;
        int pwOffsetY = 0;

        if (clientOnly)
        {
            if (hwnd == IntPtr.Zero ||
                !NativeMethods.IsWindow(hwnd) ||
                !NativeMethods.IsWindowVisible(hwnd) ||
                !NativeMethods.TryGetWindowScreenRect(hwnd, out var fullWinRect))
            {
                if (requestedBackend != "auto")
                {
                    if (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd))
                    {
                        throw new CoordinateTransformException(ProblemDetails.WindowMinimized());
                    }
                    throw new CoordinateTransformException(
                        ProblemDetails.UnsupportedCaptureBackend(
                            $"Target window is not capturable for explicit capture_backend='{requestedBackend}'.",
                            allowed: GetAvailableWindowBackends(hwnd)));
                }
                return null;
            }

            var clientBounds = WindowManager.GetClientScreenBounds(hwnd);
            if (clientBounds == null || clientBounds.Width < 1 || clientBounds.Height < 1)
            {
                if (requestedBackend != "auto")
                {
                    if (NativeMethods.IsIconic(hwnd))
                    {
                        throw new CoordinateTransformException(ProblemDetails.WindowMinimized());
                    }
                    throw new CoordinateTransformException(
                        ProblemDetails.UnsupportedCaptureBackend(
                            $"Target window client bounds are unavailable for explicit capture_backend='{requestedBackend}'.",
                            allowed: GetAvailableWindowBackends(hwnd)));
                }
                return null;
            }

            fullWinX = fullWinRect.Left;
            fullWinY = fullWinRect.Top;
            fullWinWidth = fullWinRect.Right - fullWinRect.Left;
            fullWinHeight = fullWinRect.Bottom - fullWinRect.Top;

            baseScreenX = (int)Math.Round(clientBounds.X);
            baseScreenY = (int)Math.Round(clientBounds.Y);
            baseWidth = (int)Math.Round(clientBounds.Width);
            baseHeight = (int)Math.Round(clientBounds.Height);

            pwOffsetX = Math.Max(0, baseScreenX - fullWinX);
            pwOffsetY = Math.Max(0, baseScreenY - fullWinY);
        }
        else
        {
            if (bounds == null || bounds.Width <= 0 || bounds.Height <= 0)
            {
                if (requestedBackend != "auto")
                {
                    if (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd))
                    {
                        throw new CoordinateTransformException(ProblemDetails.WindowMinimized());
                    }
                    throw new CoordinateTransformException(
                        ProblemDetails.UnsupportedCaptureBackend(
                            $"Target window bounds are unavailable for explicit capture_backend='{requestedBackend}'.",
                            allowed: GetAvailableWindowBackends(hwnd)));
                }
                return null;
            }

            fullWinX = (int)Math.Round(bounds.X);
            fullWinY = (int)Math.Round(bounds.Y);
            fullWinWidth = (int)Math.Round(bounds.Width);
            fullWinHeight = (int)Math.Round(bounds.Height);

            baseScreenX = fullWinX;
            baseScreenY = fullWinY;
            baseWidth = fullWinWidth;
            baseHeight = fullWinHeight;
        }

        if (fullWinWidth <= 0 || fullWinHeight <= 0 || baseWidth <= 0 || baseHeight <= 0)
        {
            return null;
        }

        if (!hasRegion && discardBelowPixelCount > 0 && (fullWinWidth * fullWinHeight) < discardBelowPixelCount)
        {
            return null;
        }

        baseContainerWidth = baseWidth;
        baseContainerHeight = baseHeight;

        int relX = hasRegion ? (int)Math.Round(regionX!.Value) : 0;
        int relY = hasRegion ? (int)Math.Round(regionY!.Value) : 0;
        int roiW = hasRegion ? Math.Clamp((int)Math.Round(regionWidth!.Value), 1, 16384) : baseWidth;
        int roiH = hasRegion ? Math.Clamp((int)Math.Round(regionHeight!.Value), 1, 16384) : baseHeight;
        int roiScreenX = baseScreenX + relX;
        int roiScreenY = baseScreenY + relY;
        int pwCropX = pwOffsetX + relX;
        int pwCropY = pwOffsetY + relY;

        postClampOffsetX = relX;
        postClampOffsetY = relY;
        originX = roiScreenX;
        originY = roiScreenY;

        uint? dxgiTimeout = fastNonBlocking ? 0u : null;
        uint wgcTimeoutMs = fastNonBlocking ? 50u : 250u;

        if (requestedBackend == "wgc")
        {
            if (hwnd == IntPtr.Zero)
            {
                throw new CoordinateTransformException(
                    ProblemDetails.UnsupportedCaptureBackend(
                        "Explicit capture_backend='wgc' requires a target window handle.",
                        allowed: GetAvailableWindowBackends(hwnd)));
            }
            if (!WgcCapture.IsSupported)
            {
                throw new CoordinateTransformException(
                    ProblemDetails.UnsupportedCaptureBackend(
                        "Explicit capture_backend='wgc' is not supported or disabled in this environment.",
                        allowed: GetAvailableWindowBackends(hwnd)));
            }

            if (WgcCapture.TryCaptureWindowBitmap(hwnd, roiScreenX, roiScreenY, roiW, roiH, out Bitmap? wgcBmp, out WgcCaptureStatus wgcStatus, wgcTimeoutMs) &&
                wgcBmp != null)
            {
                resolvedBackend = "wgc";
                fallbackReason = null;
                return wgcBmp;
            }

            if (wgcStatus == WgcCaptureStatus.WindowMinimized || NativeMethods.IsIconic(hwnd))
            {
                throw new CoordinateTransformException(ProblemDetails.WindowMinimized());
            }

            throw new CoordinateTransformException(
                ProblemDetails.UnsupportedCaptureBackend(
                    $"Explicit capture_backend='wgc' failed with status '{wgcStatus}'.",
                    allowed: GetAvailableWindowBackends(hwnd)));
        }

        if (requestedBackend == "dxgi")
        {
            if (!DxgiCapture.IsSupported())
            {
                throw new CoordinateTransformException(
                    ProblemDetails.UnsupportedCaptureBackend(
                        "Explicit capture_backend='dxgi' is not supported or disabled in this environment.",
                        allowed: GetAvailableWindowBackends(hwnd)));
            }

            if (DxgiCapture.TryCaptureRegion(roiScreenX, roiScreenY, roiW, roiH, out Bitmap? dxgiBmp, dxgiTimeout) &&
                dxgiBmp != null)
            {
                resolvedBackend = "dxgi";
                fallbackReason = null;
                return dxgiBmp;
            }

            throw new CoordinateTransformException(
                ProblemDetails.UnsupportedCaptureBackend(
                    "Explicit capture_backend='dxgi' failed to capture the requested window region.",
                    allowed: GetAvailableWindowBackends(hwnd)));
        }

        if (requestedBackend == "print_window")
        {
            if (hwnd == IntPtr.Zero)
            {
                throw new CoordinateTransformException(
                    ProblemDetails.InvalidCaptureBackend(
                        "capture_backend='print_window' requires a target window handle.",
                        allowed: GetAvailableScreenBackends()));
            }

            if (TryCapturePrintWindowRegion(hwnd, fullWinWidth, fullWinHeight, pwCropX, pwCropY, roiW, roiH, out Bitmap? pwBmp) &&
                pwBmp != null)
            {
                resolvedBackend = "print_window";
                fallbackReason = null;
                return pwBmp;
            }

            throw new CoordinateTransformException(
                ProblemDetails.UnsupportedCaptureBackend(
                    "Explicit capture_backend='print_window' failed or produced a blank frame.",
                    allowed: GetAvailableWindowBackends(hwnd)));
        }

        // Auto routing:
        // Unoccluded & non-cloaked -> dxgi -> wgc -> print_window -> gdi
        // Occluded or cloaked      -> wgc -> print_window -> dxgi -> gdi
        var roiRect = new NativeMethods.RECT
        {
            Left = roiScreenX,
            Top = roiScreenY,
            Right = roiScreenX + roiW,
            Bottom = roiScreenY + roiH
        };
        bool isCloaked = hwnd != IntPtr.Zero && WindowManager.IsWindowCloaked(hwnd);
        bool isUnoccluded = WindowManager.IsRectUnoccludedInZOrder(hwnd, roiRect) && !isCloaked;

        if (isUnoccluded)
        {
            // 1. DXGI (primary for unoccluded)
            if (DxgiCapture.TryCaptureRegion(roiScreenX, roiScreenY, roiW, roiH, out Bitmap? dxgiBmp, dxgiTimeout) &&
                dxgiBmp != null)
            {
                resolvedBackend = "dxgi";
                fallbackReason = null;
                return dxgiBmp;
            }

            // 2. WGC
            if (hwnd != IntPtr.Zero && WgcCapture.IsSupported &&
                WgcCapture.TryCaptureWindowBitmap(hwnd, roiScreenX, roiScreenY, roiW, roiH, out Bitmap? wgcBmp, out _, wgcTimeoutMs) &&
                wgcBmp != null)
            {
                resolvedBackend = "wgc";
                fallbackReason = DxgiCapture.IsSupported() ? "dxgi_capture_failed" : "dxgi_unsupported";
                return wgcBmp;
            }

            // 3. PrintWindow
            if (hwnd != IntPtr.Zero &&
                TryCapturePrintWindowRegion(hwnd, fullWinWidth, fullWinHeight, pwCropX, pwCropY, roiW, roiH, out Bitmap? pwBmp) &&
                pwBmp != null)
            {
                resolvedBackend = "print_window";
                fallbackReason = "dxgi_and_wgc_failed";
                return pwBmp;
            }

            // 4. GDI fallback
            if (TryCaptureGdiRegion(roiScreenX, roiScreenY, roiW, roiH, out Bitmap? gdiBmp) && gdiBmp != null)
            {
                resolvedBackend = "gdi";
                fallbackReason = "dxgi_wgc_print_window_failed";
                return gdiBmp;
            }

            return null;
        }
        else
        {
            // 1. WGC (primary for occluded/cloaked windows)
            WgcCaptureStatus wgcStatus = WgcCaptureStatus.Unsupported;
            if (hwnd != IntPtr.Zero && WgcCapture.IsSupported &&
                WgcCapture.TryCaptureWindowBitmap(hwnd, roiScreenX, roiScreenY, roiW, roiH, out Bitmap? wgcBmp, out wgcStatus, wgcTimeoutMs) &&
                wgcBmp != null)
            {
                resolvedBackend = "wgc";
                fallbackReason = null;
                return wgcBmp;
            }

            string wgcMissReason = !WgcCapture.IsSupported
                ? "wgc_unsupported"
                : $"wgc_{wgcStatus.ToString().ToLowerInvariant()}";

            // 2. PrintWindow
            if (hwnd != IntPtr.Zero &&
                TryCapturePrintWindowRegion(hwnd, fullWinWidth, fullWinHeight, pwCropX, pwCropY, roiW, roiH, out Bitmap? pwBmp) &&
                pwBmp != null)
            {
                resolvedBackend = "print_window";
                fallbackReason = wgcMissReason;
                return pwBmp;
            }

            // 3. DXGI (only if not cloaked)
            if (!isCloaked &&
                DxgiCapture.TryCaptureRegion(roiScreenX, roiScreenY, roiW, roiH, out Bitmap? dxgiBmp, dxgiTimeout) &&
                dxgiBmp != null)
            {
                resolvedBackend = "dxgi";
                fallbackReason = $"{wgcMissReason}_and_print_window_failed";
                return dxgiBmp;
            }

            // 4. GDI fallback
            if (TryCaptureGdiRegion(roiScreenX, roiScreenY, roiW, roiH, out Bitmap? gdiBmp) && gdiBmp != null)
            {
                resolvedBackend = "gdi";
                fallbackReason = $"{wgcMissReason}_print_window_dxgi_failed";
                return gdiBmp;
            }

            return null;
        }
    }

    /// <summary>
    /// Captures full window, client-only canvas, or window/client-relative ROI directly into an unencoded Format32bppArgb Bitmap.
    /// </summary>
    public static Bitmap? CaptureWindowRawBitmap(
        Frame? bounds,
        IntPtr hwnd,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        bool clientOnly = false,
        int discardBelowPixelCount = 0,
        bool fastNonBlocking = false) =>
        CaptureWindowRawBitmap(
            bounds,
            hwnd,
            out _,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            clientOnly,
            discardBelowPixelCount,
            fastNonBlocking,
            captureBackend: null);

    public static Bitmap? CaptureWindowRawBitmap(
        Frame? bounds,
        IntPtr hwnd,
        out ScreenCaptureMetadata metadata,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        bool clientOnly = false,
        int discardBelowPixelCount = 0,
        bool fastNonBlocking = false,
        string? captureBackend = null)
    {
        metadata = default;
        Bitmap? bmp = CaptureWindowRawBitmapCore(
            bounds,
            hwnd,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            clientOnly,
            discardBelowPixelCount,
            fastNonBlocking,
            captureBackend,
            out string resolvedBackend,
            out string? fallbackReason,
            out int originX,
            out int originY,
            out int postClampOffsetX,
            out int postClampOffsetY,
            out _,
            out _);

        if (bmp == null)
        {
            return null;
        }

        metadata = new ScreenCaptureMetadata(
            CaptureWidth: bmp.Width,
            CaptureHeight: bmp.Height,
            ImageWidth: bmp.Width,
            ImageHeight: bmp.Height,
            ScaleX: 1.0,
            ScaleY: 1.0,
            CaptureBackend: resolvedBackend,
            CaptureBackendFallbackReason: fallbackReason,
            CursorDrawn: false,
            PostClampRegionOffsetX: postClampOffsetX,
            PostClampRegionOffsetY: postClampOffsetY,
            OriginX: originX,
            OriginY: originY);

        return bmp;
    }

    /// <summary>
    /// Captures full window, client-only canvas, or window/client-relative ROI directly into encoded PNG/JPEG bytes without Base64 roundtrip.
    /// </summary>
    public static byte[]? CaptureWindowImageBytes(
        Frame? bounds,
        IntPtr hwnd,
        out string mimeType,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool clientOnly = false) =>
        CaptureWindowImageBytes(
            bounds,
            hwnd,
            out mimeType,
            out _,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            formatOverride,
            maxDimensionOverride,
            clientOnly,
            captureBackend: null,
            drawCursor: null);

    public static byte[]? CaptureWindowImageBytes(
        Frame? bounds,
        IntPtr hwnd,
        out string mimeType,
        out ScreenCaptureMetadata metadata,
        double? regionX = null,
        double? regionY = null,
        double? regionWidth = null,
        double? regionHeight = null,
        string? formatOverride = null,
        int? maxDimensionOverride = null,
        bool clientOnly = false,
        string? captureBackend = null,
        bool? drawCursor = null)
    {
        mimeType = "image/png";
        metadata = default;
        _ = ValidateOptionalRegion(regionX, regionY, regionWidth, regionHeight, "region_");
        var cfg = ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), formatOverride, maxDimensionOverride, drawCursor);
        mimeType = cfg.MimeType;

        using Bitmap? rawBitmap = CaptureWindowRawBitmapCore(
            bounds,
            hwnd,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            clientOnly,
            cfg.DiscardBelowPixelCount,
            fastNonBlocking: false,
            captureBackendOverride: captureBackend,
            out string resolvedBackend,
            out string? fallbackReason,
            out int originX,
            out int originY,
            out int postClampOffsetX,
            out int postClampOffsetY,
            out int baseContainerWidth,
            out int baseContainerHeight);

        if (rawBitmap == null)
        {
            return null;
        }

        Bitmap encodeSource = rawBitmap;
        Bitmap? cursorOverlayBitmap = null;
        bool cursorDrawn = false;
        try
        {
            if (cfg.DrawCursor)
            {
                cursorOverlayBitmap = CursorService.CopyAndDrawCursorOverlay(
                    rawBitmap,
                    originX,
                    originY,
                    out cursorDrawn);
                encodeSource = cursorOverlayBitmap;
            }

            int capW = encodeSource.Width;
            int capH = encodeSource.Height;
            byte[] encoded = EncodeBitmapToBytes(encodeSource, cfg, out int finalWidth, out int finalHeight, out mimeType);
            var (scaleX, scaleY) = CoordinateTransform.ComputeScale(capW, capH, finalWidth, finalHeight);

            if (TryResolveWindowProcessIdentity(hwnd, out int resolvedPid, out long creationFileTime))
            {
                var basis = new CaptureCoordinateBasis(
                    BaseSpace: clientOnly ? "client" : "window",
                    RegionOffsetX: postClampOffsetX,
                    RegionOffsetY: postClampOffsetY,
                    CaptureWidth: capW,
                    CaptureHeight: capH,
                    ImageWidth: finalWidth,
                    ImageHeight: finalHeight,
                    BasisContainerWidth: baseContainerWidth > 0 ? baseContainerWidth : capW,
                    BasisContainerHeight: baseContainerHeight > 0 ? baseContainerHeight : capH);
                CoordinateTransform.RecordBasis(resolvedPid, hwnd, creationFileTime, basis);
            }

            metadata = new ScreenCaptureMetadata(
                CaptureWidth: capW,
                CaptureHeight: capH,
                ImageWidth: finalWidth,
                ImageHeight: finalHeight,
                ScaleX: scaleX,
                ScaleY: scaleY,
                CaptureBackend: resolvedBackend,
                CaptureBackendFallbackReason: fallbackReason,
                CursorDrawn: cursorDrawn,
                PostClampRegionOffsetX: postClampOffsetX,
                PostClampRegionOffsetY: postClampOffsetY,
                OriginX: originX,
                OriginY: originY);

            return encoded;
        }
        finally
        {
            cursorOverlayBitmap?.Dispose();
        }
    }

    /// <summary>
    /// Fast grid-sampling check (up to 32x32 points) verifying whether a bitmap contains at least one non-black pixel.
    /// </summary>
    public static unsafe bool HasNonBlackContent(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int cols = Math.Min(32, width);
            int rows = Math.Min(32, height);
            byte* scan0 = (byte*)data.Scan0;
            int stride = data.Stride;

            for (int ry = 0; ry < rows; ry++)
            {
                int py = rows == 1 ? 0 : (int)((long)ry * (height - 1) / (rows - 1));
                byte* rowPtr = scan0 + (long)py * stride;
                for (int rx = 0; rx < cols; rx++)
                {
                    int px = cols == 1 ? 0 : (int)((long)rx * (width - 1) / (cols - 1));
                    int off = px * 4;
                    if (rowPtr[off] != 0 || rowPtr[off + 1] != 0 || rowPtr[off + 2] != 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// Allocation-lean Option A byte-array encoder: applies MaxDimension scaling and encodes directly to PNG/JPEG byte[]
    /// without Base64 conversion.
    /// </summary>
    public static byte[] EncodeBitmapToBytes(
        Bitmap source,
        ImageCaptureConfig cfg,
        out int finalWidth,
        out int finalHeight,
        out string mimeType)
    {
        int width = source.Width;
        int height = source.Height;
        finalWidth = width;
        finalHeight = height;

        Bitmap outputBitmap = source;
        Bitmap? resizedBitmap = null;

        try
        {
            if (cfg.MaxDimension.HasValue && cfg.MaxDimension.Value >= ImageCaptureConfig.MinimumDimension)
            {
                int maxDim = cfg.MaxDimension.Value;
                int longEdge = Math.Max(width, height);
                if (longEdge > maxDim)
                {
                    double scale = (double)maxDim / longEdge;
                    int scaledW = Math.Max(1, (int)Math.Round(width * scale));
                    int scaledH = Math.Max(1, (int)Math.Round(height * scale));
                    resizedBitmap = new Bitmap(scaledW, scaledH, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(resizedBitmap))
                    {
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.DrawImage(source, 0, 0, scaledW, scaledH);
                    }
                    outputBitmap = resizedBitmap;
                    finalWidth = scaledW;
                    finalHeight = scaledH;
                }
            }

            using var memoryStream = new MemoryStream(Math.Max(4096, finalWidth * finalHeight / 2));
            if (string.Equals(cfg.Format, "jpg", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cfg.Format, "jpeg", StringComparison.OrdinalIgnoreCase))
            {
                mimeType = "image/jpeg";
                if (CachedJpegEncoder != null)
                {
                    using var encoderParams = new EncoderParameters(1);
                    long qualityPercent = Math.Clamp((long)Math.Round(cfg.JpegQuality * 100.0), 1L, 100L);
                    encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, qualityPercent);
                    outputBitmap.Save(memoryStream, CachedJpegEncoder, encoderParams);
                }
                else
                {
                    outputBitmap.Save(memoryStream, ImageFormat.Jpeg);
                }
            }
            else
            {
                mimeType = "image/png";
                outputBitmap.Save(memoryStream, ImageFormat.Png);
            }

            return memoryStream.ToArray();
        }
        finally
        {
            resizedBitmap?.Dispose();
        }
    }

    /// <summary>
    /// Shared Option A Base64 encoding pipeline built atop EncodeBitmapToBytes.
    /// </summary>
    public static string EncodeBitmapToBase64(
        Bitmap source,
        ImageCaptureConfig cfg,
        out int finalWidth,
        out int finalHeight,
        out string mimeType)
    {
        byte[] bytes = EncodeBitmapToBytes(source, cfg, out finalWidth, out finalHeight, out mimeType);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// Single-pass unsafe BGRA32 scanline copy and 64-bit FNV-1a hash calculation into a caller-supplied Span
    /// (used by both SharedFrameStreamService "TKSM" shared memory and WebSocketControlHub "TKRF" binary frames).
    /// </summary>
    public static unsafe (ulong Fnv1aHash, int ByteCount) CopyBitmapBgra32AndHash(
        Bitmap source,
        Span<byte> destination,
        out int width,
        out int height,
        out int packedStride)
    {
        width = source.Width;
        height = source.Height;
        packedStride = width * 4;
        long totalBytesLong = (long)packedStride * height;
        if (width <= 0 || height <= 0 || totalBytesLong > destination.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(destination),
                $"Destination buffer ({destination.Length} B) is smaller than frame byte count ({totalBytesLong} B).");
        }

        int totalBytes = (int)totalBytesLong;
        var rect = new Rectangle(0, 0, width, height);
        var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte* srcScan0 = (byte*)data.Scan0;
            int srcStride = data.Stride;
            ulong hash = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;

            fixed (byte* dstBase = destination)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* srcRow = srcScan0 + ((long)y * srcStride);
                    byte* dstRow = dstBase + ((long)y * packedStride);
                    Buffer.MemoryCopy(srcRow, dstRow, packedStride, packedStride);

                    // Sample every pixel's RGB channels for deterministic FNV-1a content change detection
                    for (int x = 0; x < packedStride; x += 4)
                    {
                        hash = (hash ^ srcRow[x + 2]) * prime; // R
                        hash = (hash ^ srcRow[x + 1]) * prime; // G
                        hash = (hash ^ srcRow[x]) * prime;     // B
                    }
                }
            }

            return (hash, totalBytes);
        }
        finally
        {
            source.UnlockBits(data);
        }
    }

    internal static unsafe ulong ComputeBitmapFnv1aHash(Bitmap source)
    {
        int width = source.Width;
        int height = source.Height;
        if (width <= 0 || height <= 0)
        {
            return 14695981039346656037UL;
        }

        var rect = new Rectangle(0, 0, width, height);
        var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return ScreenProbe.ComputeFnv1aHashBgra32Ptr(data.Scan0, width, height, data.Stride);
        }
        finally
        {
            source.UnlockBits(data);
        }
    }

    internal static unsafe void CopyPinnedBgra32(scoped in DxgiFrameLease lease, Span<byte> destination)
    {
        int width = lease.RoiWidth;
        int height = lease.RoiHeight;
        int packedStride = width * 4;
        long totalBytesLong = (long)packedStride * height;
        if (!lease.IsValid || width <= 0 || height <= 0 || totalBytesLong > destination.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(destination),
                $"Destination buffer ({destination.Length} B) is smaller than frame byte count ({totalBytesLong} B).");
        }

        byte* srcBase = (byte*)lease.RoiPtr;
        int srcStride = lease.Stride;

        fixed (byte* dstBase = destination)
        {
            if (srcStride == packedStride)
            {
                Buffer.MemoryCopy(srcBase, dstBase, destination.Length, totalBytesLong);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + ((long)y * srcStride),
                        dstBase + ((long)y * packedStride),
                        packedStride,
                        packedStride);
                }
            }
        }

        GC.KeepAlive(lease.Buffer);
    }

    internal static byte[] EncodePinnedBgraToBytes(
        scoped in DxgiFrameLease lease,
        ImageCaptureConfig cfg,
        out int finalWidth,
        out int finalHeight,
        out string mimeType)
    {
        if (!lease.IsValid || lease.RoiWidth <= 0 || lease.RoiHeight <= 0)
        {
            throw new ArgumentException("Invalid DXGI frame lease for encoding.", nameof(lease));
        }

        try
        {
            using var roiBmp = new Bitmap(
                lease.RoiWidth,
                lease.RoiHeight,
                lease.Stride,
                PixelFormat.Format32bppArgb,
                lease.RoiPtr);

            return EncodeBitmapToBytes(roiBmp, cfg, out finalWidth, out finalHeight, out mimeType);
        }
        finally
        {
            GC.KeepAlive(lease.Buffer);
        }
    }
}
