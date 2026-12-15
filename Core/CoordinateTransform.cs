using System.Collections.Concurrent;
using System.Globalization;

namespace TerkirdoComputer.Core;

public sealed class CoordinateTransformException : Exception
{
    public ProblemDetails Problem { get; }

    public CoordinateTransformException(ProblemDetails problem)
        : base(problem?.Detail ?? problem?.Title ?? "Coordinate transform error")
    {
        Problem = problem ?? throw new ArgumentNullException(nameof(problem));
    }
}

public readonly record struct ResolvedScreenPoint(
    int ScreenX,
    int ScreenY,
    int LocalX,
    int LocalY,
    string CoordinateSpace);

public readonly record struct ResolvedScreenRect(
    int ScreenX,
    int ScreenY,
    int Width,
    int Height,
    int LocalX,
    int LocalY,
    string CoordinateSpace);

public static class CoordinateTransform
{
    public static readonly IReadOnlyList<string> ValidCoordinateSpaces =
        ["window", "client", "screen", "image", "normalized", "vlm1000"];

    public static readonly (int Pid, nint Hwnd, long CreationFileTime) ScreenBasisKey = (0, 0, 0);

    private static readonly ConcurrentDictionary<(int Pid, nint Hwnd, long CreationFileTime), CaptureCoordinateBasis> _basisCache = new();

    public static bool TryNormalizeCoordinateSpace(string? raw, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = string.Empty;
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "window":
                normalized = "window";
                return true;
            case "client":
                normalized = "client";
                return true;
            case "screen":
                normalized = "screen";
                return true;
            case "image":
                normalized = "image";
                return true;
            case "normalized":
                normalized = "normalized";
                return true;
            case "vlm1000":
                normalized = "vlm1000";
                return true;
            default:
                normalized = string.Empty;
                return false;
        }
    }

    public static string ParseCoordinateSpace(string? raw, string defaultSpace = "client")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (TryNormalizeCoordinateSpace(defaultSpace, out var normalizedDefault))
            {
                return normalizedDefault;
            }

            throw new CoordinateTransformException(
                ProblemDetails.CoordinateOutOfRange(
                    $"Invalid default coordinate_space '{defaultSpace}'.",
                    hint: "Use one of the allowed coordinate_space values.",
                    allowed: ValidCoordinateSpaces));
        }

        if (TryNormalizeCoordinateSpace(raw, out var normalized))
        {
            return normalized;
        }

        throw new CoordinateTransformException(
            ProblemDetails.CoordinateOutOfRange(
                $"Invalid coordinate_space '{raw}'.",
                hint: "Use one of the allowed coordinate_space values.",
                allowed: ValidCoordinateSpaces));
    }

    public static T? ResolveAlias<T>(T? snakeValue, T? camelValue, string snakeName, string camelName)
        where T : struct
    {
        if (snakeValue.HasValue && camelValue.HasValue)
        {
            if (!EqualityComparer<T>.Default.Equals(snakeValue.Value, camelValue.Value))
            {
                throw new CoordinateTransformException(
                    ProblemDetails.ConflictingArguments(
                        $"Conflicting argument aliases '{snakeName}' ({snakeValue.Value}) and '{camelName}' ({camelValue.Value}).",
                        hint: $"Provide only one of '{snakeName}' or '{camelName}', or ensure both carry the same value."));
            }

            return snakeValue.Value;
        }

        return snakeValue ?? camelValue;
    }

    public static string? ResolveStringAlias(
        string? snakeValue,
        string? camelValue,
        string snakeName,
        string camelName,
        bool ignoreCase = true)
    {
        if (snakeValue is not null && camelValue is not null)
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(snakeValue, camelValue, comparison))
            {
                throw new CoordinateTransformException(
                    ProblemDetails.ConflictingArguments(
                        $"Conflicting argument aliases '{snakeName}' ('{snakeValue}') and '{camelName}' ('{camelValue}').",
                        hint: $"Provide only one of '{snakeName}' or '{camelName}', or ensure both carry the same value."));
            }

            return snakeValue;
        }

        return snakeValue ?? camelValue;
    }

    public static void RecordBasis(int pid, nint hwnd, long creationFileTime, CaptureCoordinateBasis basis) =>
        _basisCache[(pid, hwnd, creationFileTime)] = basis;

    public static void RecordScreenBasis(CaptureCoordinateBasis basis) =>
        _basisCache[ScreenBasisKey] = basis;

    public static bool TryGetBasis(int pid, nint hwnd, long creationFileTime, out CaptureCoordinateBasis basis) =>
        _basisCache.TryGetValue((pid, hwnd, creationFileTime), out basis);

    public static bool TryGetScreenBasis(out CaptureCoordinateBasis basis) =>
        _basisCache.TryGetValue(ScreenBasisKey, out basis);

    public static bool ClearBasis(int pid, nint hwnd, long creationFileTime) =>
        _basisCache.TryRemove((pid, hwnd, creationFileTime), out _);

    public static void ClearAllBases() =>
        _basisCache.Clear();

    public static (double ScaleX, double ScaleY) ComputeScale(
        int captureWidth,
        int captureHeight,
        int imageWidth,
        int imageHeight)
    {
        if (captureWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(captureWidth), "Capture width must be > 0.");
        }

        if (captureHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(captureHeight), "Capture height must be > 0.");
        }

        if (imageWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(imageWidth), "Image width must be > 0.");
        }

        if (imageHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(imageHeight), "Image height must be > 0.");
        }

        return (imageWidth / (double)captureWidth, imageHeight / (double)captureHeight);
    }

    public static bool TryResolvePointToScreen(
        double x,
        double y,
        string coordinateSpace,
        int liveBaseOriginX,
        int liveBaseOriginY,
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        out ResolvedScreenPoint result,
        out ProblemDetails? error,
        int? explicitImageWidth = null,
        int? explicitImageHeight = null)
    {
        result = default;
        error = null;

        if (!TryNormalizeCoordinateSpace(coordinateSpace, out var normSpace))
        {
            error = ProblemDetails.CoordinateOutOfRange(
                $"Invalid coordinate_space '{coordinateSpace}'.",
                hint: "Use one of the allowed coordinate_space values.",
                allowed: ValidCoordinateSpaces);
            return false;
        }

        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            error = ProblemDetails.CoordinateOutOfRange(
                "Coordinates x and y must be finite numbers.",
                hint: "Provide finite numeric x and y coordinates.");
            return false;
        }

        switch (normSpace)
        {
            case "window":
            case "client":
            case "screen":
            {
                int localX = (int)Math.Round(x, MidpointRounding.AwayFromZero);
                int localY = (int)Math.Round(y, MidpointRounding.AwayFromZero);
                result = new ResolvedScreenPoint(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            case "image":
            {
                if (!TryResolveImageGeometry(
                        liveContainerWidth,
                        liveContainerHeight,
                        basis,
                        explicitImageWidth,
                        explicitImageHeight,
                        out int imageW,
                        out int imageH,
                        out int captureW,
                        out int captureH,
                        out int regionOffsetX,
                        out int regionOffsetY,
                        out error))
                {
                    return false;
                }

                if (x < 0.0 || x >= imageW || y < 0.0 || y >= imageH)
                {
                    error = ProblemDetails.CoordinateOutOfRange(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Image coordinate ({x}, {y}) is out of range for {imageW}x{imageH} (expected 0 <= x < {imageW}, 0 <= y < {imageH})."),
                        hint: "Send pixel coordinates within the captured image bounds.");
                    return false;
                }

                int roiLocalX = Math.Clamp((int)Math.Floor((x + 0.5) * captureW / (double)imageW), 0, captureW - 1);
                int roiLocalY = Math.Clamp((int)Math.Floor((y + 0.5) * captureH / (double)imageH), 0, captureH - 1);
                int localX = regionOffsetX + roiLocalX;
                int localY = regionOffsetY + roiLocalY;
                result = new ResolvedScreenPoint(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            case "normalized":
            case "vlm1000":
            {
                double maxBound = normSpace == "vlm1000" ? 1000.0 : 1.0;
                if (x < 0.0 || x > maxBound || y < 0.0 || y > maxBound)
                {
                    error = ProblemDetails.CoordinateOutOfRange(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Coordinate ({x}, {y}) is out of range for coordinate_space='{normSpace}' (expected [0, {maxBound}])."),
                        hint: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Provide x and y within [0, {maxBound}]."));
                    return false;
                }

                if (!TryResolveNormalizedGeometry(
                        liveContainerWidth,
                        liveContainerHeight,
                        basis,
                        out int refW,
                        out int refH,
                        out int regionOffsetX,
                        out int regionOffsetY,
                        out error))
                {
                    return false;
                }

                double nx = normSpace == "vlm1000" ? x / 1000.0 : x;
                double ny = normSpace == "vlm1000" ? y / 1000.0 : y;

                int roiLocalX = refW <= 1
                    ? 0
                    : Math.Clamp((int)Math.Round(nx * (refW - 1), MidpointRounding.AwayFromZero), 0, refW - 1);
                int roiLocalY = refH <= 1
                    ? 0
                    : Math.Clamp((int)Math.Round(ny * (refH - 1), MidpointRounding.AwayFromZero), 0, refH - 1);
                int localX = regionOffsetX + roiLocalX;
                int localY = regionOffsetY + roiLocalY;
                result = new ResolvedScreenPoint(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            default:
                error = ProblemDetails.CoordinateOutOfRange(
                    $"Invalid coordinate_space '{coordinateSpace}'.",
                    hint: "Use one of the allowed coordinate_space values.",
                    allowed: ValidCoordinateSpaces);
                return false;
        }
    }

    public static ResolvedScreenPoint ResolvePointToScreen(
        double x,
        double y,
        string coordinateSpace,
        int liveBaseOriginX,
        int liveBaseOriginY,
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        int? explicitImageWidth = null,
        int? explicitImageHeight = null)
    {
        if (TryResolvePointToScreen(
                x,
                y,
                coordinateSpace,
                liveBaseOriginX,
                liveBaseOriginY,
                liveContainerWidth,
                liveContainerHeight,
                basis,
                out var result,
                out var error,
                explicitImageWidth,
                explicitImageHeight))
        {
            return result;
        }

        throw new CoordinateTransformException(
            error ?? ProblemDetails.CoordinateOutOfRange("Failed to resolve screen point."));
    }

    public static bool TryResolveRectToScreen(
        double x,
        double y,
        double width,
        double height,
        string coordinateSpace,
        int liveBaseOriginX,
        int liveBaseOriginY,
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        out ResolvedScreenRect result,
        out ProblemDetails? error,
        int? explicitImageWidth = null,
        int? explicitImageHeight = null)
    {
        result = default;
        error = null;

        if (!TryNormalizeCoordinateSpace(coordinateSpace, out var normSpace))
        {
            error = ProblemDetails.CoordinateOutOfRange(
                $"Invalid coordinate_space '{coordinateSpace}'.",
                hint: "Use one of the allowed coordinate_space values.",
                allowed: ValidCoordinateSpaces);
            return false;
        }

        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height))
        {
            error = ProblemDetails.CoordinateOutOfRange(
                "Rectangle coordinates x, y, width, and height must be finite numbers.",
                hint: "Provide finite numeric rectangle bounds.");
            return false;
        }

        if (width <= 0.0 || height <= 0.0)
        {
            error = ProblemDetails.CoordinateOutOfRange(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Rectangle width ({width}) and height ({height}) must be > 0."),
                hint: "Provide positive width and height values.");
            return false;
        }

        switch (normSpace)
        {
            case "window":
            case "client":
            case "screen":
            {
                int localX = (int)Math.Round(x, MidpointRounding.AwayFromZero);
                int localY = (int)Math.Round(y, MidpointRounding.AwayFromZero);
                int w = Math.Max(1, (int)Math.Round(width, MidpointRounding.AwayFromZero));
                int h = Math.Max(1, (int)Math.Round(height, MidpointRounding.AwayFromZero));
                result = new ResolvedScreenRect(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    w,
                    h,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            case "image":
            {
                if (!TryResolveImageGeometry(
                        liveContainerWidth,
                        liveContainerHeight,
                        basis,
                        explicitImageWidth,
                        explicitImageHeight,
                        out int imageW,
                        out int imageH,
                        out int captureW,
                        out int captureH,
                        out int regionOffsetX,
                        out int regionOffsetY,
                        out error))
                {
                    return false;
                }

                if (x < 0.0 || x >= imageW || y < 0.0 || y >= imageH || width > imageW || height > imageH)
                {
                    error = ProblemDetails.CoordinateOutOfRange(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Image rect ({x}, {y}, {width}x{height}) is out of range for {imageW}x{imageH}."),
                        hint: "Send rectangle bounds within the captured image dimensions.");
                    return false;
                }

                int roiLocalX = Math.Clamp((int)Math.Floor((x + 0.5) * captureW / (double)imageW), 0, captureW - 1);
                int roiLocalY = Math.Clamp((int)Math.Floor((y + 0.5) * captureH / (double)imageH), 0, captureH - 1);
                int w = Math.Clamp(
                    (int)Math.Round(width * captureW / (double)imageW, MidpointRounding.AwayFromZero),
                    1,
                    Math.Max(1, captureW - roiLocalX));
                int h = Math.Clamp(
                    (int)Math.Round(height * captureH / (double)imageH, MidpointRounding.AwayFromZero),
                    1,
                    Math.Max(1, captureH - roiLocalY));
                int localX = regionOffsetX + roiLocalX;
                int localY = regionOffsetY + roiLocalY;
                result = new ResolvedScreenRect(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    w,
                    h,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            case "normalized":
            case "vlm1000":
            {
                double maxBound = normSpace == "vlm1000" ? 1000.0 : 1.0;
                if (x < 0.0 || x > maxBound || y < 0.0 || y > maxBound || width > maxBound || height > maxBound)
                {
                    error = ProblemDetails.CoordinateOutOfRange(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Rectangle ({x}, {y}, {width}x{height}) is out of range for coordinate_space='{normSpace}' (expected [0, {maxBound}])."),
                        hint: string.Create(
                            CultureInfo.InvariantCulture,
                            $"Provide origin and dimensions within [0, {maxBound}]."));
                    return false;
                }

                if (!TryResolveNormalizedGeometry(
                        liveContainerWidth,
                        liveContainerHeight,
                        basis,
                        out int refW,
                        out int refH,
                        out int regionOffsetX,
                        out int regionOffsetY,
                        out error))
                {
                    return false;
                }

                double nx = normSpace == "vlm1000" ? x / 1000.0 : x;
                double ny = normSpace == "vlm1000" ? y / 1000.0 : y;
                double nW = normSpace == "vlm1000" ? width / 1000.0 : width;
                double nH = normSpace == "vlm1000" ? height / 1000.0 : height;

                int roiLocalX = refW <= 1
                    ? 0
                    : Math.Clamp((int)Math.Round(nx * (refW - 1), MidpointRounding.AwayFromZero), 0, refW - 1);
                int roiLocalY = refH <= 1
                    ? 0
                    : Math.Clamp((int)Math.Round(ny * (refH - 1), MidpointRounding.AwayFromZero), 0, refH - 1);
                int w = Math.Clamp(
                    (int)Math.Round(nW * refW, MidpointRounding.AwayFromZero),
                    1,
                    Math.Max(1, refW - roiLocalX));
                int h = Math.Clamp(
                    (int)Math.Round(nH * refH, MidpointRounding.AwayFromZero),
                    1,
                    Math.Max(1, refH - roiLocalY));
                int localX = regionOffsetX + roiLocalX;
                int localY = regionOffsetY + roiLocalY;
                result = new ResolvedScreenRect(
                    liveBaseOriginX + localX,
                    liveBaseOriginY + localY,
                    w,
                    h,
                    localX,
                    localY,
                    normSpace);
                return true;
            }

            default:
                error = ProblemDetails.CoordinateOutOfRange(
                    $"Invalid coordinate_space '{coordinateSpace}'.",
                    hint: "Use one of the allowed coordinate_space values.",
                    allowed: ValidCoordinateSpaces);
                return false;
        }
    }

    public static ResolvedScreenRect ResolveRectToScreen(
        double x,
        double y,
        double width,
        double height,
        string coordinateSpace,
        int liveBaseOriginX,
        int liveBaseOriginY,
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        int? explicitImageWidth = null,
        int? explicitImageHeight = null)
    {
        if (TryResolveRectToScreen(
                x,
                y,
                width,
                height,
                coordinateSpace,
                liveBaseOriginX,
                liveBaseOriginY,
                liveContainerWidth,
                liveContainerHeight,
                basis,
                out var result,
                out var error,
                explicitImageWidth,
                explicitImageHeight))
        {
            return result;
        }

        throw new CoordinateTransformException(
            error ?? ProblemDetails.CoordinateOutOfRange("Failed to resolve screen rectangle."));
    }

    public static (double X, double Y) ProjectScreenToSpace(
        int screenX,
        int screenY,
        string coordinateSpace,
        int originX,
        int originY,
        int containerWidth,
        int containerHeight,
        CaptureCoordinateBasis? basis = null)
    {
        if (!TryNormalizeCoordinateSpace(coordinateSpace, out var normSpace))
        {
            normSpace = "screen";
        }

        switch (normSpace)
        {
            case "screen":
                return (screenX, screenY);

            case "window":
            case "client":
                return (screenX - originX, screenY - originY);

            case "image":
            {
                if (basis.HasValue &&
                    basis.Value.CaptureWidth > 0 &&
                    basis.Value.CaptureHeight > 0 &&
                    basis.Value.ImageWidth > 0 &&
                    basis.Value.ImageHeight > 0)
                {
                    double roiX = screenX - (originX + basis.Value.RegionOffsetX);
                    double roiY = screenY - (originY + basis.Value.RegionOffsetY);
                    return (
                        roiX * basis.Value.ImageWidth / (double)basis.Value.CaptureWidth,
                        roiY * basis.Value.ImageHeight / (double)basis.Value.CaptureHeight);
                }

                return (screenX - originX, screenY - originY);
            }

            case "normalized":
            case "vlm1000":
            {
                int refOriginX = basis.HasValue ? originX + basis.Value.RegionOffsetX : originX;
                int refOriginY = basis.HasValue ? originY + basis.Value.RegionOffsetY : originY;
                int refW = basis.HasValue && basis.Value.CaptureWidth > 0 ? basis.Value.CaptureWidth : containerWidth;
                int refH = basis.HasValue && basis.Value.CaptureHeight > 0 ? basis.Value.CaptureHeight : containerHeight;

                double nx = refW <= 1 ? 0.0 : (screenX - refOriginX) / (double)(refW - 1);
                double ny = refH <= 1 ? 0.0 : (screenY - refOriginY) / (double)(refH - 1);
                return normSpace == "vlm1000" ? (nx * 1000.0, ny * 1000.0) : (nx, ny);
            }

            default:
                return (screenX, screenY);
        }
    }

    private static bool IsStaleBasis(in CaptureCoordinateBasis basis, int liveContainerWidth, int liveContainerHeight) =>
        Math.Abs(liveContainerWidth - basis.BasisContainerWidth) > 1 ||
        Math.Abs(liveContainerHeight - basis.BasisContainerHeight) > 1;

    private static bool TryResolveImageGeometry(
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        int? explicitImageWidth,
        int? explicitImageHeight,
        out int imageW,
        out int imageH,
        out int captureW,
        out int captureH,
        out int regionOffsetX,
        out int regionOffsetY,
        out ProblemDetails? error)
    {
        imageW = 0;
        imageH = 0;
        captureW = 0;
        captureH = 0;
        regionOffsetX = 0;
        regionOffsetY = 0;
        error = null;

        if (explicitImageWidth.HasValue != explicitImageHeight.HasValue)
        {
            error = ProblemDetails.ImageGeometryMissing(
                "Both image_width and image_height must be provided when supplying explicit image geometry.",
                hint: "Provide both explicit image_width and image_height, or capture a screenshot first.");
            return false;
        }

        if (explicitImageWidth is int expW && explicitImageHeight is int expH)
        {
            if (expW <= 0 || expH <= 0)
            {
                error = ProblemDetails.CoordinateOutOfRange(
                    $"Explicit image dimensions ({expW}x{expH}) must be > 0.",
                    hint: "Provide positive integer image_width and image_height values.");
                return false;
            }

            if (basis.HasValue)
            {
                if (IsStaleBasis(basis.Value, liveContainerWidth, liveContainerHeight))
                {
                    error = ProblemDetails.StaleImageGeometry(
                        $"Cached image geometry ({basis.Value.BasisContainerWidth}x{basis.Value.BasisContainerHeight}) is stale relative to live container ({liveContainerWidth}x{liveContainerHeight}).",
                        hint: "Capture a fresh screenshot before sending image-space coordinates.");
                    return false;
                }

                captureW = basis.Value.CaptureWidth;
                captureH = basis.Value.CaptureHeight;
                regionOffsetX = basis.Value.RegionOffsetX;
                regionOffsetY = basis.Value.RegionOffsetY;
            }
            else
            {
                captureW = liveContainerWidth;
                captureH = liveContainerHeight;
                regionOffsetX = 0;
                regionOffsetY = 0;
            }

            imageW = expW;
            imageH = expH;
        }
        else
        {
            if (!basis.HasValue)
            {
                error = ProblemDetails.ImageGeometryMissing(
                    "Cannot resolve coordinate_space='image' because no cached capture geometry exists for this target.",
                    hint: "Take a screenshot (snapshot/capture_screen) first or pass explicit image_width and image_height.");
                return false;
            }

            if (IsStaleBasis(basis.Value, liveContainerWidth, liveContainerHeight))
            {
                error = ProblemDetails.StaleImageGeometry(
                    $"Cached image geometry ({basis.Value.BasisContainerWidth}x{basis.Value.BasisContainerHeight}) is stale relative to live container ({liveContainerWidth}x{liveContainerHeight}).",
                    hint: "Capture a fresh screenshot before sending image-space coordinates.");
                return false;
            }

            imageW = basis.Value.ImageWidth;
            imageH = basis.Value.ImageHeight;
            captureW = basis.Value.CaptureWidth;
            captureH = basis.Value.CaptureHeight;
            regionOffsetX = basis.Value.RegionOffsetX;
            regionOffsetY = basis.Value.RegionOffsetY;
        }

        if (imageW <= 0 || imageH <= 0 || captureW <= 0 || captureH <= 0)
        {
            error = ProblemDetails.ImageGeometryMissing(
                "Capture or image dimensions are non-positive and cannot be transformed.",
                hint: "Capture a visible non-empty window or display first.");
            return false;
        }

        return true;
    }

    private static bool TryResolveNormalizedGeometry(
        int liveContainerWidth,
        int liveContainerHeight,
        CaptureCoordinateBasis? basis,
        out int refW,
        out int refH,
        out int regionOffsetX,
        out int regionOffsetY,
        out ProblemDetails? error)
    {
        error = null;
        if (basis.HasValue)
        {
            if (IsStaleBasis(basis.Value, liveContainerWidth, liveContainerHeight))
            {
                refW = 0;
                refH = 0;
                regionOffsetX = 0;
                regionOffsetY = 0;
                error = ProblemDetails.StaleImageGeometry(
                    $"Cached capture geometry ({basis.Value.BasisContainerWidth}x{basis.Value.BasisContainerHeight}) is stale relative to live container ({liveContainerWidth}x{liveContainerHeight}).",
                    hint: "Capture a fresh screenshot before sending normalized/vlm1000 coordinates against an ROI basis.");
                return false;
            }

            refW = basis.Value.CaptureWidth;
            refH = basis.Value.CaptureHeight;
            regionOffsetX = basis.Value.RegionOffsetX;
            regionOffsetY = basis.Value.RegionOffsetY;
        }
        else
        {
            refW = liveContainerWidth;
            refH = liveContainerHeight;
            regionOffsetX = 0;
            regionOffsetY = 0;
        }

        if (refW <= 0 || refH <= 0)
        {
            error = ProblemDetails.ImageGeometryMissing(
                "Reference container dimensions are non-positive and cannot be transformed.",
                hint: "Ensure the target window or display has positive width and height.");
            return false;
        }

        return true;
    }
}
