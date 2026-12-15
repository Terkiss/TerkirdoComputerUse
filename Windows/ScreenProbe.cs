using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.CompilerServices;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

internal readonly struct CompiledPointSpec
{
    public readonly string? Label;
    public readonly double RawX;
    public readonly double RawY;
    public readonly int RoundedX;
    public readonly int RoundedY;
    public readonly bool HasExpectedColor;
    public readonly byte ExpectedR;
    public readonly byte ExpectedG;
    public readonly byte ExpectedB;
    public readonly string? ExpectedHex;
    public readonly int Tolerance;
    public readonly bool Negate;

    public CompiledPointSpec(
        string? label,
        double rawX,
        double rawY,
        int roundedX,
        int roundedY,
        bool hasExpectedColor,
        byte expectedR,
        byte expectedG,
        byte expectedB,
        string? expectedHex,
        int tolerance,
        bool negate)
    {
        Label = label;
        RawX = rawX;
        RawY = rawY;
        RoundedX = roundedX;
        RoundedY = roundedY;
        HasExpectedColor = hasExpectedColor;
        ExpectedR = expectedR;
        ExpectedG = expectedG;
        ExpectedB = expectedB;
        ExpectedHex = expectedHex;
        Tolerance = tolerance;
        Negate = negate;
    }
}

internal readonly struct CompiledRegionSpec
{
    public readonly string? Label;
    public readonly double RawX;
    public readonly double RawY;
    public readonly int RoundedX;
    public readonly int RoundedY;
    public readonly int Width;
    public readonly int Height;
    public readonly bool HasTargetColor;
    public readonly byte TargetR;
    public readonly byte TargetG;
    public readonly byte TargetB;
    public readonly string? TargetHex;
    public readonly int Tolerance;
    public readonly int? MinMatchCount;
    public readonly double? MinMatchRatio;
    public readonly bool HasChangedFromHash;
    public readonly bool IsInitialHashBaseline;
    public readonly ulong ParsedChangedFromHash;
    public readonly bool NeedsHashOnWaitPoll;

    public CompiledRegionSpec(
        string? label,
        double rawX,
        double rawY,
        int roundedX,
        int roundedY,
        int width,
        int height,
        bool hasTargetColor,
        byte targetR,
        byte targetG,
        byte targetB,
        string? targetHex,
        int tolerance,
        int? minMatchCount,
        double? minMatchRatio,
        bool hasChangedFromHash,
        bool isInitialHashBaseline,
        ulong parsedChangedFromHash)
    {
        Label = label;
        RawX = rawX;
        RawY = rawY;
        RoundedX = roundedX;
        RoundedY = roundedY;
        Width = width;
        Height = height;
        HasTargetColor = hasTargetColor;
        TargetR = targetR;
        TargetG = targetG;
        TargetB = targetB;
        TargetHex = targetHex;
        Tolerance = tolerance;
        MinMatchCount = minMatchCount;
        MinMatchRatio = minMatchRatio;
        HasChangedFromHash = hasChangedFromHash;
        IsInitialHashBaseline = isInitialHashBaseline;
        ParsedChangedFromHash = parsedChangedFromHash;
        NeedsHashOnWaitPoll = hasChangedFromHash;
    }
}

internal sealed class CompiledProbePlan
{
    public required CompiledPointSpec[] Points { get; init; }
    public required CompiledRegionSpec[] Regions { get; init; }
    public required int BboxOriginX { get; init; }
    public required int BboxOriginY { get; init; }
    public required int BboxWidth { get; init; }
    public required int BboxHeight { get; init; }

    public CompiledProbePlan WithBoundingBoxOrigin(int bboxOriginX, int bboxOriginY) =>
        new()
        {
            Points = Points,
            Regions = Regions,
            BboxOriginX = bboxOriginX,
            BboxOriginY = bboxOriginY,
            BboxWidth = BboxWidth,
            BboxHeight = BboxHeight
        };
}

/// <summary>
/// Sub-millisecond UIA-less perception sensor for 3D/2D games (probe_screen / POST /api/vision/probe).
/// Uses zero-Bitmap <see cref="DxgiFrameLease"/> pointer scanning when target ROI is unoccluded on a single monitor,
/// 32-bit 4-pixel unrolled FNV-1a hashing, pre-compiled specs for zero-allocation <c>wait_for</c> ticks,
/// and seamless GDI/<c>PrintWindow</c> fallback when occluded or spanning multiple monitors.
/// </summary>
public static class ScreenProbe
{
    public const int MaxPoints = 256;
    public const int MaxRegions = 32;

    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static (byte R, byte G, byte B, string CanonicalHex) ParseHexColor(string rawHex, string paramName)
    {
        if (string.IsNullOrWhiteSpace(rawHex))
        {
            throw new ArgumentException($"{paramName} cannot be empty.");
        }

        string s = rawHex.Trim();
        if (s.StartsWith('#'))
        {
            s = s[1..];
        }

        if (s.Length != 6 ||
            !byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            throw new ArgumentException($"Invalid hex color '{rawHex}' for {paramName}. Expected '#RRGGBB' or 'RRGGBB'.");
        }

        return (r, g, b, $"#{r:X2}{g:X2}{b:X2}");
    }

    internal static CompiledProbePlan CompileSpecs(
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions)
    {
        int pCount = points?.Count ?? 0;
        int rCount = regions?.Count ?? 0;

        if (pCount + rCount < 1)
        {
            throw new ArgumentException("probe_screen requires at least one item in 'points' or 'regions'.");
        }

        if (pCount > MaxPoints)
        {
            throw new ArgumentException($"points count ({pCount}) exceeds maximum of {MaxPoints}.");
        }

        if (rCount > MaxRegions)
        {
            throw new ArgumentException($"regions count ({rCount}) exceeds maximum of {MaxRegions}.");
        }

        int left = int.MaxValue;
        int top = int.MaxValue;
        int right = int.MinValue;
        int bottom = int.MinValue;

        var compiledPoints = pCount > 0 ? new CompiledPointSpec[pCount] : [];
        for (int i = 0; i < pCount; i++)
        {
            var pt = points![i];
            if (!double.IsFinite(pt.X) || !double.IsFinite(pt.Y))
            {
                throw new ArgumentException($"Point[{i}] x and y must be finite numbers.");
            }
            if (pt.Tolerance < 0 || pt.Tolerance > 255)
            {
                throw new ArgumentException($"Point[{i}] tolerance must be between 0 and 255.");
            }

            bool hasColor = false;
            byte er = 0, eg = 0, eb = 0;
            string? eHex = null;
            if (!string.IsNullOrWhiteSpace(pt.ExpectedHex))
            {
                (er, eg, eb, eHex) = ParseHexColor(pt.ExpectedHex, $"points[{i}].expected_hex");
                hasColor = true;
            }

            int px = (int)Math.Round(pt.X);
            int py = (int)Math.Round(pt.Y);
            if (px < left) left = px;
            if (py < top) top = py;
            if (px + 1 > right) right = px + 1;
            if (py + 1 > bottom) bottom = py + 1;

            compiledPoints[i] = new CompiledPointSpec(
                string.IsNullOrWhiteSpace(pt.Label) ? null : pt.Label,
                pt.X,
                pt.Y,
                px,
                py,
                hasColor,
                er,
                eg,
                eb,
                eHex,
                pt.Tolerance,
                pt.Negate);
        }

        var compiledRegions = rCount > 0 ? new CompiledRegionSpec[rCount] : [];
        for (int i = 0; i < rCount; i++)
        {
            var reg = regions![i];
            if (!double.IsFinite(reg.X) || !double.IsFinite(reg.Y) ||
                !double.IsFinite(reg.Width) || !double.IsFinite(reg.Height))
            {
                throw new ArgumentException($"Region[{i}] x, y, width, and height must be finite numbers.");
            }
            if (reg.Width <= 0 || reg.Width > 16384 || reg.Height <= 0 || reg.Height > 16384)
            {
                throw new ArgumentException($"Region[{i}] width and height must be between 1 and 16384.");
            }
            if (reg.Tolerance < 0 || reg.Tolerance > 255)
            {
                throw new ArgumentException($"Region[{i}] tolerance must be between 0 and 255.");
            }

            bool hasTarget = false;
            byte tr = 0, tg = 0, tb = 0;
            string? tHex = null;
            if (!string.IsNullOrWhiteSpace(reg.TargetHex))
            {
                (tr, tg, tb, tHex) = ParseHexColor(reg.TargetHex, $"regions[{i}].target_hex");
                hasTarget = true;
            }

            bool hasChangedHash = false;
            bool isInitialHash = false;
            ulong parsedHash = 0UL;
            if (!string.IsNullOrWhiteSpace(reg.ChangedFromHash))
            {
                hasChangedHash = true;
                string rawHash = reg.ChangedFromHash!.Trim();
                if (string.Equals(rawHash, "initial", StringComparison.OrdinalIgnoreCase))
                {
                    isInitialHash = true;
                }
                else
                {
                    string hexPart = rawHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawHash[2..] : rawHash;
                    if (hexPart.Length is >= 1 and <= 16 &&
                        ulong.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hVal))
                    {
                        parsedHash = hVal;
                    }
                }
            }

            int rx = (int)Math.Round(reg.X);
            int ry = (int)Math.Round(reg.Y);
            int rw = Math.Max(1, (int)Math.Round(reg.Width));
            int rh = Math.Max(1, (int)Math.Round(reg.Height));
            if (rx < left) left = rx;
            if (ry < top) top = ry;
            if (rx + rw > right) right = rx + rw;
            if (ry + rh > bottom) bottom = ry + rh;

            compiledRegions[i] = new CompiledRegionSpec(
                string.IsNullOrWhiteSpace(reg.Label) ? null : reg.Label,
                reg.X,
                reg.Y,
                rx,
                ry,
                rw,
                rh,
                hasTarget,
                tr,
                tg,
                tb,
                tHex,
                reg.Tolerance,
                reg.MinMatchCount,
                reg.MinMatchRatio,
                hasChangedHash,
                isInitialHash,
                parsedHash);
        }

        return new CompiledProbePlan
        {
            Points = compiledPoints,
            Regions = compiledRegions,
            BboxOriginX = left,
            BboxOriginY = top,
            BboxWidth = Math.Clamp(right - left, 1, 16384),
            BboxHeight = Math.Clamp(bottom - top, 1, 16384)
        };
    }

    public static VisionProbeResult Probe(
        AutomationService automationService,
        string? app,
        int? pid,
        string? display,
        string? coordinateSpace,
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions,
        bool fastNonBlocking = false,
        bool ensureFreshAfterFocus = false)
    {
        CompiledProbePlan plan = CompileSpecs(points, regions);

        var sw = Stopwatch.StartNew();
        NativeMethods.EnsurePerMonitorDpiAwareness();

        bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
        string normSpace;
        int minX = plan.BboxOriginX;
        int minY = plan.BboxOriginY;
        int bboxW = plan.BboxWidth;
        int bboxH = plan.BboxHeight;
        bool? freshFrameAcquired = null;

        Bitmap? capturedBitmap = null;
        if (hasTargetApp)
        {
            var process = automationService.ResolveApp(app, pid);
            IntPtr hwnd = WindowManager.GetTargetHwnd(process);
            if (hwnd == IntPtr.Zero)
            {
                hwnd = process.MainWindowHandle;
            }

            if (ensureFreshAfterFocus)
            {
                freshFrameAcquired = WindowManager.EnsureFreshFrameForObservation(hwnd, null);
            }

            var currentSnapshot = automationService.GetCurrentSnapshot(app, pid);
            normSpace = WindowManager.NormalizeCoordinateSpace(
                coordinateSpace,
                hasTargetApp: true,
                snapshotClientOnly: currentSnapshot?.ClientOnly == true);

            if (normSpace == "client")
            {
                if (!NativeMethods.TryGetClientScreenRect(hwnd, out var clientRect))
                {
                    throw new InvalidOperationException("Target window client area is unavailable (window may be minimized or closed).");
                }

                if (ScreenCapture.TryAcquireWindowRegionLease(
                        hwnd,
                        clientOnly: true,
                        minX,
                        minY,
                        bboxW,
                        bboxH,
                        fastNonBlocking,
                        out var clientLease,
                        out _,
                        out _))
                {
                    using (clientLease)
                    {
                        sw.Stop();
                        var res = MaterializeProbeResultFromPointer(
                            clientLease.RoiPtr,
                            clientLease.RoiWidth,
                            clientLease.RoiHeight,
                            clientLease.Stride,
                            plan,
                            normSpace,
                            sw.Elapsed.TotalMilliseconds);
                        res.FreshFrameAcquired = freshFrameAcquired;
                        GC.KeepAlive(clientLease.Buffer);
                        return res;
                    }
                }

                var windowBounds = automationService.GetWindowBounds(process, null, hwnd);
                capturedBitmap = ScreenCapture.CaptureWindowRawBitmap(
                    windowBounds,
                    hwnd,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    clientOnly: true,
                    fastNonBlocking: fastNonBlocking);

                capturedBitmap ??= ScreenCapture.CaptureAbsoluteScreenRectBitmap(
                    clientRect.Left + minX,
                    clientRect.Top + minY,
                    bboxW,
                    bboxH,
                    fastNonBlocking);
            }
            else if (normSpace == "window")
            {
                if (ScreenCapture.TryAcquireWindowRegionLease(
                        hwnd,
                        clientOnly: false,
                        minX,
                        minY,
                        bboxW,
                        bboxH,
                        fastNonBlocking,
                        out var windowLease,
                        out _,
                        out _))
                {
                    using (windowLease)
                    {
                        sw.Stop();
                        var res = MaterializeProbeResultFromPointer(
                            windowLease.RoiPtr,
                            windowLease.RoiWidth,
                            windowLease.RoiHeight,
                            windowLease.Stride,
                            plan,
                            normSpace,
                            sw.Elapsed.TotalMilliseconds);
                        res.FreshFrameAcquired = freshFrameAcquired;
                        GC.KeepAlive(windowLease.Buffer);
                        return res;
                    }
                }

                var windowBounds = automationService.GetWindowBounds(process, null, hwnd);
                capturedBitmap = ScreenCapture.CaptureWindowRawBitmap(
                    windowBounds,
                    hwnd,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    clientOnly: false,
                    fastNonBlocking: fastNonBlocking);

                if (capturedBitmap == null && windowBounds != null)
                {
                    capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(
                        (int)Math.Round(windowBounds.X) + minX,
                        (int)Math.Round(windowBounds.Y) + minY,
                        bboxW,
                        bboxH,
                        fastNonBlocking);
                }
            }
            else
            {
                uint? dxgiTimeout = fastNonBlocking ? 0u : null;
                if (DxgiCapture.TryAcquireRegionLease(minX, minY, bboxW, bboxH, IntPtr.Zero, dxgiTimeout, out var absLease))
                {
                    using (absLease)
                    {
                        sw.Stop();
                        var res = MaterializeProbeResultFromPointer(
                            absLease.RoiPtr,
                            absLease.RoiWidth,
                            absLease.RoiHeight,
                            absLease.Stride,
                            plan,
                            normSpace,
                            sw.Elapsed.TotalMilliseconds);
                        res.FreshFrameAcquired = freshFrameAcquired;
                        GC.KeepAlive(absLease.Buffer);
                        return res;
                    }
                }

                capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(minX, minY, bboxW, bboxH, fastNonBlocking);
            }
        }
        else
        {
            normSpace = WindowManager.NormalizeCoordinateSpace(coordinateSpace, hasTargetApp: false);
            if (normSpace != "screen")
            {
                throw new ArgumentException($"coordinate_space '{normSpace}' requires a target application ('app' or 'pid').");
            }

            string targetDisplay = string.IsNullOrWhiteSpace(display) ? "1" : display.Trim();
            if (ensureFreshAfterFocus)
            {
                freshFrameAcquired = WindowManager.EnsureFreshFrameForObservation(IntPtr.Zero, targetDisplay);
            }
            if (string.Equals(targetDisplay, "all", StringComparison.OrdinalIgnoreCase))
            {
                uint? dxgiTimeout = fastNonBlocking ? 0u : null;
                if (DxgiCapture.TryAcquireRegionLease(minX, minY, bboxW, bboxH, IntPtr.Zero, dxgiTimeout, out var allLease))
                {
                    using (allLease)
                    {
                        sw.Stop();
                        var res = MaterializeProbeResultFromPointer(
                            allLease.RoiPtr,
                            allLease.RoiWidth,
                            allLease.RoiHeight,
                            allLease.Stride,
                            plan,
                            normSpace,
                            sw.Elapsed.TotalMilliseconds);
                        res.FreshFrameAcquired = freshFrameAcquired;
                        GC.KeepAlive(allLease.Buffer);
                        return res;
                    }
                }

                capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(minX, minY, bboxW, bboxH, fastNonBlocking);
            }
            else
            {
                if (ScreenCapture.TryAcquireScreenRegionLease(
                        targetDisplay,
                        minX,
                        minY,
                        bboxW,
                        bboxH,
                        fastNonBlocking,
                        out var dispLease,
                        out _,
                        out _))
                {
                    using (dispLease)
                    {
                        sw.Stop();
                        var res = MaterializeProbeResultFromPointer(
                            dispLease.RoiPtr,
                            dispLease.RoiWidth,
                            dispLease.RoiHeight,
                            dispLease.Stride,
                            plan,
                            normSpace,
                            sw.Elapsed.TotalMilliseconds);
                        res.FreshFrameAcquired = freshFrameAcquired;
                        GC.KeepAlive(dispLease.Buffer);
                        return res;
                    }
                }

                capturedBitmap = ScreenCapture.CaptureScreenRegionBitmap(targetDisplay, minX, minY, bboxW, bboxH, fastNonBlocking);
            }
        }

        if (capturedBitmap == null)
        {
            throw new InvalidOperationException("Unable to capture target surface for probe_screen (window may be minimized or unavailable).");
        }

        using (capturedBitmap)
        {
            var finalRes = EvaluateLockedBitmapWithPlan(capturedBitmap, plan, normSpace, sw);
            finalRes.FreshFrameAcquired = freshFrameAcquired;
            return finalRes;
        }
    }

    public static VisionProbeResult ProbeBitmap(
        Bitmap bitmap,
        int bboxOriginX,
        int bboxOriginY,
        string coordinateSpace,
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions)
    {
        CompiledProbePlan plan = CompileSpecs(points, regions).WithBoundingBoxOrigin(bboxOriginX, bboxOriginY);
        var sw = Stopwatch.StartNew();
        return EvaluateLockedBitmapWithPlan(bitmap, plan, coordinateSpace, sw);
    }

    internal static unsafe VisionProbeResult EvaluateLockedBitmapWithPlan(
        Bitmap bitmap,
        CompiledProbePlan plan,
        string normSpace,
        Stopwatch sw)
    {
        int bmpW = bitmap.Width;
        int bmpH = bitmap.Height;
        if (bmpW <= 0 || bmpH <= 0)
        {
            throw new InvalidOperationException("Captured probe bitmap has invalid dimensions.");
        }

        var lockRect = new Rectangle(0, 0, bmpW, bmpH);
        var data = bitmap.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            sw.Stop();
            return MaterializeProbeResultFromPointer(
                data.Scan0,
                bmpW,
                bmpH,
                data.Stride,
                plan,
                normSpace,
                sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>
    /// Zero-allocation intermediate <c>wait_for</c> poll evaluator over an unmanaged/POH BGRA32 surface pointer.
    /// Computes 64-bit FNV-1a ONLY on regions where <c>changed_from_hash</c> is specified (<c>NeedsHashOnWaitPoll</c>).
    /// </summary>
    internal static unsafe bool EvaluateWaitPollPointer(
        nint scan0Ptr,
        int surfaceWidth,
        int surfaceHeight,
        int stride,
        CompiledProbePlan plan,
        bool isFirstPoll,
        bool matchAny,
        ulong[] baselineHashes,
        bool[] regionMatchedFlags)
    {
        if (surfaceWidth <= 0 || surfaceHeight <= 0 || scan0Ptr == 0)
        {
            return false;
        }

        byte* scan0 = (byte*)scan0Ptr;
        int bboxOriginX = plan.BboxOriginX;
        int bboxOriginY = plan.BboxOriginY;

        bool anyTrue = false;
        bool allTrue = true;

        var points = plan.Points;
        for (int i = 0; i < points.Length; i++)
        {
            ref readonly var pt = ref points[i];
            int px = Math.Clamp(pt.RoundedX - bboxOriginX, 0, surfaceWidth - 1);
            int py = Math.Clamp(pt.RoundedY - bboxOriginY, 0, surfaceHeight - 1);
            byte* row = scan0 + ((long)py * stride);
            int off = px * 4;
            int b = row[off];
            int g = row[off + 1];
            int r = row[off + 2];

            bool ptMatch = false;
            if (pt.HasExpectedColor)
            {
                int dr = r >= pt.ExpectedR ? r - pt.ExpectedR : pt.ExpectedR - r;
                int dg = g >= pt.ExpectedG ? g - pt.ExpectedG : pt.ExpectedG - g;
                int db = b >= pt.ExpectedB ? b - pt.ExpectedB : pt.ExpectedB - b;
                int maxDiff = dr > dg ? (dr > db ? dr : db) : (dg > db ? dg : db);
                bool withinTol = maxDiff <= pt.Tolerance;
                ptMatch = pt.Negate ? !withinTol : withinTol;
            }

            if (ptMatch) anyTrue = true;
            else allTrue = false;
        }

        var regions = plan.Regions;
        for (int i = 0; i < regions.Length; i++)
        {
            ref readonly var reg = ref regions[i];
            int rx0 = Math.Clamp(reg.RoundedX - bboxOriginX, 0, surfaceWidth - 1);
            int ry0 = Math.Clamp(reg.RoundedY - bboxOriginY, 0, surfaceHeight - 1);
            int rw = Math.Clamp(reg.Width, 1, surfaceWidth - rx0);
            int rh = Math.Clamp(reg.Height, 1, surfaceHeight - ry0);

            bool needsHash = reg.NeedsHashOnWaitPoll;
            bool hasTarget = reg.HasTargetColor;
            ulong hash = FnvOffsetBasis;
            int matchCount = 0;

            if (needsHash && !hasTarget)
            {
                nint subPtr = (nint)(scan0 + ((long)ry0 * stride) + ((long)rx0 * 4L));
                hash = ComputeFnv1aHashBgra32Ptr(subPtr, rw, rh, stride);
            }
            else if (hasTarget)
            {
                int tr = reg.TargetR;
                int tg = reg.TargetG;
                int tb = reg.TargetB;
                int tol = reg.Tolerance;

                for (int y = 0; y < rh; y++)
                {
                    byte* row = scan0 + ((long)(ry0 + y) * stride) + ((long)rx0 * 4L);
                    for (int x = 0; x < rw; x++)
                    {
                        int off = x * 4;
                        byte b = row[off];
                        byte g = row[off + 1];
                        byte r = row[off + 2];

                        if (needsHash)
                        {
                            hash = (hash ^ r) * FnvPrime;
                            hash = (hash ^ g) * FnvPrime;
                            hash = (hash ^ b) * FnvPrime;
                        }

                        int dr = r >= tr ? r - tr : tr - r;
                        int dg = g >= tg ? g - tg : tg - g;
                        int db = b >= tb ? b - tb : tb - b;
                        int maxDiff = dr > dg ? (dr > db ? dr : db) : (dg > db ? dg : db);
                        if (maxDiff <= tol)
                        {
                            matchCount++;
                        }
                    }
                }
            }

            bool regMatch = true;
            if (reg.IsInitialHashBaseline)
            {
                if (isFirstPoll)
                {
                    baselineHashes[i] = hash;
                    regMatch = false;
                }
                else
                {
                    regMatch &= hash != baselineHashes[i];
                }
            }
            else if (reg.HasChangedFromHash)
            {
                regMatch &= hash != baselineHashes[i];
            }

            if (hasTarget)
            {
                int totalPixels = Math.Max(1, rw * rh);
                double ratio = Math.Round((double)matchCount / totalPixels, 4);
                if (reg.MinMatchCount.HasValue)
                {
                    regMatch &= matchCount >= reg.MinMatchCount.Value;
                }
                if (reg.MinMatchRatio.HasValue)
                {
                    regMatch &= ratio >= reg.MinMatchRatio.Value;
                }
                if (!reg.MinMatchCount.HasValue && !reg.MinMatchRatio.HasValue)
                {
                    regMatch &= matchCount >= 1;
                }
            }

            regionMatchedFlags[i] = regMatch;
            if (regMatch) anyTrue = true;
            else allTrue = false;
        }

        return matchAny ? anyTrue : allTrue;
    }

    /// <summary>
    /// 1-shot full <see cref="VisionProbeResult"/> materializer executed on single-shot <see cref="Probe"/>
    /// and on the terminal <c>wait_for</c> tick inside <c>using (lease)</c> (eliminating post-loop re-capture TOCTOU drift).
    /// </summary>
    internal static unsafe VisionProbeResult MaterializeProbeResultFromPointer(
        nint scan0Ptr,
        int surfaceWidth,
        int surfaceHeight,
        int stride,
        CompiledProbePlan plan,
        string normSpace,
        double elapsedMs)
    {
        if (surfaceWidth <= 0 || surfaceHeight <= 0 || scan0Ptr == 0)
        {
            throw new InvalidOperationException("Captured probe surface has invalid dimensions.");
        }

        byte* scan0 = (byte*)scan0Ptr;
        int bboxOriginX = plan.BboxOriginX;
        int bboxOriginY = plan.BboxOriginY;

        var points = plan.Points;
        var regions = plan.Regions;
        var pointResults = new List<PointProbeResult>(points.Length);
        var regionResults = new List<RegionProbeResult>(regions.Length);

        for (int i = 0; i < points.Length; i++)
        {
            ref readonly var pt = ref points[i];
            int px = Math.Clamp(pt.RoundedX - bboxOriginX, 0, surfaceWidth - 1);
            int py = Math.Clamp(pt.RoundedY - bboxOriginY, 0, surfaceHeight - 1);
            byte* row = scan0 + ((long)py * stride);
            int off = px * 4;
            int b = row[off];
            int g = row[off + 1];
            int r = row[off + 2];

            var pr = new PointProbeResult
            {
                Label = pt.Label,
                X = pt.RawX,
                Y = pt.RawY,
                R = r,
                G = g,
                B = b,
                Hex = $"#{r:X2}{g:X2}{b:X2}"
            };

            if (pt.HasExpectedColor)
            {
                int dr = Math.Abs(r - pt.ExpectedR);
                int dg = Math.Abs(g - pt.ExpectedG);
                int db = Math.Abs(b - pt.ExpectedB);
                int maxDiff = Math.Max(dr, Math.Max(dg, db));
                double euclid = Math.Round(Math.Sqrt((dr * dr) + (dg * dg) + (db * db)), 2);

                pr.ExpectedHex = pt.ExpectedHex;
                pr.MaxChannelDiff = maxDiff;
                pr.Distance = euclid;
                bool withinTol = maxDiff <= pt.Tolerance;
                pr.Matched = pt.Negate ? !withinTol : withinTol;
            }

            pointResults.Add(pr);
        }

        for (int i = 0; i < regions.Length; i++)
        {
            ref readonly var reg = ref regions[i];
            int rx0 = Math.Clamp(reg.RoundedX - bboxOriginX, 0, surfaceWidth - 1);
            int ry0 = Math.Clamp(reg.RoundedY - bboxOriginY, 0, surfaceHeight - 1);
            int rw = Math.Clamp(reg.Width, 1, surfaceWidth - rx0);
            int rh = Math.Clamp(reg.Height, 1, surfaceHeight - ry0);

            ulong hash = FnvOffsetBasis;
            long sumR = 0;
            long sumG = 0;
            long sumB = 0;
            int nonBlack = 0;

            bool hasTarget = reg.HasTargetColor;
            int tr = reg.TargetR;
            int tg = reg.TargetG;
            int tb = reg.TargetB;
            int tol = reg.Tolerance;

            int matchCount = 0;
            double matchSumX = 0.0;
            double matchSumY = 0.0;
            int coordStartX = bboxOriginX + rx0;
            int coordStartY = bboxOriginY + ry0;

            if (!hasTarget && BitConverter.IsLittleEndian)
            {
                for (int y = 0; y < rh; y++)
                {
                    byte* row = scan0 + ((long)(ry0 + y) * stride) + ((long)rx0 * 4L);
                    int x = 0;
                    int limit4 = rw - 3;
                    for (; x < limit4; x += 4)
                    {
                        byte* p = row + (x * 4);
                        uint px0 = Unsafe.ReadUnaligned<uint>(p);
                        uint px1 = Unsafe.ReadUnaligned<uint>(p + 4);
                        uint px2 = Unsafe.ReadUnaligned<uint>(p + 8);
                        uint px3 = Unsafe.ReadUnaligned<uint>(p + 12);

                        byte r0 = (byte)(px0 >> 16), g0 = (byte)(px0 >> 8), b0 = (byte)px0;
                        hash = (hash ^ r0) * FnvPrime;
                        hash = (hash ^ g0) * FnvPrime;
                        hash = (hash ^ b0) * FnvPrime;
                        sumR += r0; sumG += g0; sumB += b0;
                        if ((px0 & 0x00FFFFFFu) != 0) nonBlack++;

                        byte r1 = (byte)(px1 >> 16), g1 = (byte)(px1 >> 8), b1 = (byte)px1;
                        hash = (hash ^ r1) * FnvPrime;
                        hash = (hash ^ g1) * FnvPrime;
                        hash = (hash ^ b1) * FnvPrime;
                        sumR += r1; sumG += g1; sumB += b1;
                        if ((px1 & 0x00FFFFFFu) != 0) nonBlack++;

                        byte r2 = (byte)(px2 >> 16), g2 = (byte)(px2 >> 8), b2 = (byte)px2;
                        hash = (hash ^ r2) * FnvPrime;
                        hash = (hash ^ g2) * FnvPrime;
                        hash = (hash ^ b2) * FnvPrime;
                        sumR += r2; sumG += g2; sumB += b2;
                        if ((px2 & 0x00FFFFFFu) != 0) nonBlack++;

                        byte r3 = (byte)(px3 >> 16), g3 = (byte)(px3 >> 8), b3 = (byte)px3;
                        hash = (hash ^ r3) * FnvPrime;
                        hash = (hash ^ g3) * FnvPrime;
                        hash = (hash ^ b3) * FnvPrime;
                        sumR += r3; sumG += g3; sumB += b3;
                        if ((px3 & 0x00FFFFFFu) != 0) nonBlack++;
                    }

                    for (; x < rw; x++)
                    {
                        uint px = Unsafe.ReadUnaligned<uint>(row + (x * 4));
                        byte r = (byte)(px >> 16), g = (byte)(px >> 8), b = (byte)px;
                        hash = (hash ^ r) * FnvPrime;
                        hash = (hash ^ g) * FnvPrime;
                        hash = (hash ^ b) * FnvPrime;
                        sumR += r; sumG += g; sumB += b;
                        if ((px & 0x00FFFFFFu) != 0) nonBlack++;
                    }
                }
            }
            else
            {
                for (int y = 0; y < rh; y++)
                {
                    byte* row = scan0 + ((long)(ry0 + y) * stride) + ((long)rx0 * 4L);
                    int pyCoord = coordStartY + y;

                    for (int x = 0; x < rw; x++)
                    {
                        int off = x * 4;
                        byte b = row[off];
                        byte g = row[off + 1];
                        byte r = row[off + 2];

                        hash = (hash ^ r) * FnvPrime;
                        hash = (hash ^ g) * FnvPrime;
                        hash = (hash ^ b) * FnvPrime;

                        sumR += r;
                        sumG += g;
                        sumB += b;

                        if (r != 0 || g != 0 || b != 0)
                        {
                            nonBlack++;
                        }

                        if (hasTarget)
                        {
                            int dr = r >= tr ? r - tr : tr - r;
                            int dg = g >= tg ? g - tg : tg - g;
                            int db = b >= tb ? b - tb : tb - b;
                            int maxDiff = dr > dg ? (dr > db ? dr : db) : (dg > db ? dg : db);
                            if (maxDiff <= tol)
                            {
                                matchCount++;
                                matchSumX += coordStartX + x;
                                matchSumY += pyCoord;
                            }
                        }
                    }
                }
            }

            int totalPixels = Math.Max(1, rw * rh);
            int avgR = (int)Math.Round((double)sumR / totalPixels);
            int avgG = (int)Math.Round((double)sumG / totalPixels);
            int avgB = (int)Math.Round((double)sumB / totalPixels);

            var rr = new RegionProbeResult
            {
                Label = reg.Label,
                X = reg.RawX,
                Y = reg.RawY,
                Width = rw,
                Height = rh,
                Fnv1aHash = $"0x{hash:x16}",
                AvgHex = $"#{avgR:X2}{avgG:X2}{avgB:X2}",
                AvgR = avgR,
                AvgG = avgG,
                AvgB = avgB,
                NonBlackRatio = Math.Round((double)nonBlack / totalPixels, 4)
            };

            if (hasTarget)
            {
                rr.TargetHex = reg.TargetHex;
                rr.MatchCount = matchCount;
                rr.MatchRatio = Math.Round((double)matchCount / totalPixels, 4);
                if (matchCount > 0)
                {
                    rr.CentroidX = Math.Round(matchSumX / matchCount, 2);
                    rr.CentroidY = Math.Round(matchSumY / matchCount, 2);
                }
            }

            regionResults.Add(rr);
        }

        return new VisionProbeResult
        {
            Ok = true,
            CoordinateSpace = normSpace,
            ElapsedMs = Math.Round(elapsedMs, 3),
            Points = pointResults,
            Regions = regionResults
        };
    }

    public static unsafe ulong ComputeFnv1aHashBgra32(ReadOnlySpan<byte> bgraBuffer, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
        {
            return FnvOffsetBasis;
        }

        if (stride < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), "Stride must be >= 0.");
        }

        long minRequired = ((long)(height - 1) * stride) + ((long)width * 4L);
        if (bgraBuffer.Length < minRequired)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bgraBuffer),
                $"Buffer length ({bgraBuffer.Length}) is smaller than required ({minRequired}).");
        }

        fixed (byte* ptr = bgraBuffer)
        {
            return ComputeFnv1aHashBgra32Ptr((nint)ptr, width, height, stride);
        }
    }

    /// <summary>
    /// 4-pixel unrolled 32-bit word load BGRA32 -> sequential R, G, B 64-bit FNV-1a hash (100% bit-exact parity, ignores alpha).
    /// </summary>
    internal static unsafe ulong ComputeFnv1aHashBgra32Ptr(nint basePtr, int width, int height, int stride)
    {
        ulong hash = FnvOffsetBasis;
        if (width <= 0 || height <= 0 || basePtr == 0)
        {
            return hash;
        }

        byte* pBase = (byte*)basePtr;
        if (BitConverter.IsLittleEndian)
        {
            for (int y = 0; y < height; y++)
            {
                byte* row = pBase + ((long)y * stride);
                int x = 0;
                int limit4 = width - 3;
                for (; x < limit4; x += 4)
                {
                    byte* p = row + (x * 4);
                    uint px0 = Unsafe.ReadUnaligned<uint>(p);
                    uint px1 = Unsafe.ReadUnaligned<uint>(p + 4);
                    uint px2 = Unsafe.ReadUnaligned<uint>(p + 8);
                    uint px3 = Unsafe.ReadUnaligned<uint>(p + 12);

                    hash = (hash ^ (byte)(px0 >> 16)) * FnvPrime;
                    hash = (hash ^ (byte)(px0 >> 8)) * FnvPrime;
                    hash = (hash ^ (byte)px0) * FnvPrime;

                    hash = (hash ^ (byte)(px1 >> 16)) * FnvPrime;
                    hash = (hash ^ (byte)(px1 >> 8)) * FnvPrime;
                    hash = (hash ^ (byte)px1) * FnvPrime;

                    hash = (hash ^ (byte)(px2 >> 16)) * FnvPrime;
                    hash = (hash ^ (byte)(px2 >> 8)) * FnvPrime;
                    hash = (hash ^ (byte)px2) * FnvPrime;

                    hash = (hash ^ (byte)(px3 >> 16)) * FnvPrime;
                    hash = (hash ^ (byte)(px3 >> 8)) * FnvPrime;
                    hash = (hash ^ (byte)px3) * FnvPrime;
                }

                for (; x < width; x++)
                {
                    uint px = Unsafe.ReadUnaligned<uint>(row + (x * 4));
                    hash = (hash ^ (byte)(px >> 16)) * FnvPrime;
                    hash = (hash ^ (byte)(px >> 8)) * FnvPrime;
                    hash = (hash ^ (byte)px) * FnvPrime;
                }
            }
        }
        else
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                byte* row = pBase + ((long)y * stride);
                for (int off = 0; off < rowBytes; off += 4)
                {
                    hash = (hash ^ row[off + 2]) * FnvPrime;
                    hash = (hash ^ row[off + 1]) * FnvPrime;
                    hash = (hash ^ row[off]) * FnvPrime;
                }
            }
        }

        return hash;
    }
}
