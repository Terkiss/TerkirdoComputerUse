using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Windows;

internal readonly record struct CursorIconMetadata(int HotspotX, int HotspotY, string Shape);

public static class CursorService
{
    public const int MaxCustomIconCacheEntries = 64;

    private const int SM_CXCURSOR = 13;
    private const int SM_CYCURSOR = 14;

    private static readonly (int ResourceId, string ShapeName)[] StandardSystemCursorSpecs =
    [
        (32512, "arrow"),
        (32513, "ibeam"),
        (32514, "wait"),
        (32515, "cross"),
        (32516, "uparrow"),
        (32642, "sizenwse"),
        (32643, "sizenesw"),
        (32644, "sizewe"),
        (32645, "sizens"),
        (32646, "sizeall"),
        (32648, "no"),
        (32649, "hand"),
        (32650, "appstarting"),
        (32651, "help"),
        (32671, "pin"),
        (32672, "person")
    ];

    private static readonly Dictionary<IntPtr, CursorIconMetadata> _systemCursorCache = BuildSystemCursorCache();

    internal static readonly object IconCacheLock = new();

    private static readonly Dictionary<IntPtr, LinkedListNode<(IntPtr Handle, CursorIconMetadata Meta)>> _customIconMap =
        new(MaxCustomIconCacheEntries);

    private static readonly LinkedList<(IntPtr Handle, CursorIconMetadata Meta)> _customIconLru = new();

    private static Dictionary<IntPtr, CursorIconMetadata> BuildSystemCursorCache()
    {
        var cache = new Dictionary<IntPtr, CursorIconMetadata>(StandardSystemCursorSpecs.Length);
        foreach (var (resourceId, shapeName) in StandardSystemCursorSpecs)
        {
            IntPtr hCursor = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(resourceId));
            if (hCursor == IntPtr.Zero)
            {
                continue;
            }

            if (cache.ContainsKey(hCursor))
            {
                continue;
            }

            TryExtractHotspot(hCursor, out int hotspotX, out int hotspotY);
            cache[hCursor] = new CursorIconMetadata(hotspotX, hotspotY, shapeName);
        }

        return cache;
    }

    private static bool TryExtractHotspot(IntPtr hCursor, out int hotspotX, out int hotspotY)
    {
        hotspotX = 0;
        hotspotY = 0;
        if (hCursor == IntPtr.Zero)
        {
            return false;
        }

        NativeMethods.ICONINFO iconInfo = default;
        try
        {
            if (!NativeMethods.GetIconInfo(hCursor, out iconInfo))
            {
                return false;
            }

            hotspotX = iconInfo.xHotspot;
            hotspotY = iconInfo.yHotspot;
            return true;
        }
        finally
        {
            if (iconInfo.hbmMask != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmMask);
            }

            if (iconInfo.hbmColor != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(iconInfo.hbmColor);
            }
        }
    }

    internal static int SystemCursorCacheCount => _systemCursorCache.Count;

    internal static int CustomIconCacheCount
    {
        get
        {
            lock (IconCacheLock)
            {
                return _customIconMap.Count;
            }
        }
    }

    internal static void ClearCustomIconCache()
    {
        lock (IconCacheLock)
        {
            _customIconMap.Clear();
            _customIconLru.Clear();
        }
    }

    internal static CursorIconMetadata ResolveIconMetadata(IntPtr hCursor)
    {
        if (hCursor == IntPtr.Zero)
        {
            return new CursorIconMetadata(0, 0, "unknown");
        }

        if (_systemCursorCache.TryGetValue(hCursor, out var systemMeta))
        {
            return systemMeta;
        }

        lock (IconCacheLock)
        {
            if (_customIconMap.TryGetValue(hCursor, out var existingNode))
            {
                _customIconLru.Remove(existingNode);
                _customIconLru.AddFirst(existingNode);
                return existingNode.Value.Meta;
            }
        }

        TryExtractHotspot(hCursor, out int hotspotX, out int hotspotY);
        var resolved = new CursorIconMetadata(hotspotX, hotspotY, "custom");

        lock (IconCacheLock)
        {
            if (_customIconMap.TryGetValue(hCursor, out var racedNode))
            {
                _customIconLru.Remove(racedNode);
                _customIconLru.AddFirst(racedNode);
                return racedNode.Value.Meta;
            }

            while (_customIconMap.Count >= MaxCustomIconCacheEntries && _customIconLru.Last is not null)
            {
                var tail = _customIconLru.Last;
                _customIconMap.Remove(tail.Value.Handle);
                _customIconLru.RemoveLast();
            }

            var newNode = new LinkedListNode<(IntPtr Handle, CursorIconMetadata Meta)>((hCursor, resolved));
            _customIconLru.AddFirst(newNode);
            _customIconMap[hCursor] = newNode;
        }

        return resolved;
    }

    internal static bool ComputeIsClipped(
        NativeMethods.RECT clipRect,
        int virtualX,
        int virtualY,
        int virtualWidth,
        int virtualHeight,
        Frame? targetClientBounds = null)
    {
        int clipW = clipRect.Right - clipRect.Left;
        int clipH = clipRect.Bottom - clipRect.Top;
        if (clipW <= 0 || clipH <= 0)
        {
            return false;
        }

        if (virtualWidth > 0 && virtualHeight > 0)
        {
            bool coversVirtualScreen =
                clipRect.Left <= virtualX + 1 &&
                clipRect.Top <= virtualY + 1 &&
                clipRect.Right >= virtualX + virtualWidth - 1 &&
                clipRect.Bottom >= virtualY + virtualHeight - 1;
            return !coversVirtualScreen;
        }

        if (targetClientBounds is not null &&
            targetClientBounds.Width > 0 &&
            targetClientBounds.Height > 0)
        {
            return clipW < targetClientBounds.Width - 1 || clipH < targetClientBounds.Height - 1;
        }

        return false;
    }

    internal static string ClassifyMode(bool visible, bool suppressed, bool isClipped)
    {
        if ((!visible || suppressed) && isClipped)
        {
            return "locked3d";
        }

        if (visible && !suppressed)
        {
            return "ui";
        }

        return "hidden";
    }

    public static CursorState GetCursorState(
        string? coordinateSpace = null,
        Frame? targetWindowBounds = null,
        Frame? targetClientBounds = null,
        CaptureCoordinateBasis? basis = null,
        bool drawn = false)
    {
        var cursorInfo = new NativeMethods.CURSORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>()
        };
        if (!NativeMethods.GetCursorInfo(ref cursorInfo) &&
            NativeMethods.GetCursorPos(out var pt))
        {
            cursorInfo.ptScreenPos = pt;
        }

        bool hasClipRect = NativeMethods.GetClipCursor(out var clipRect);

        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        if (vw <= 0 || vh <= 0)
        {
            vx = 0;
            vy = 0;
            vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            vh = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
        }

        return BuildCursorState(
            cursorInfo,
            hasClipRect,
            clipRect,
            vx,
            vy,
            vw,
            vh,
            coordinateSpace,
            targetWindowBounds,
            targetClientBounds,
            basis,
            drawn);
    }

    internal static CursorState BuildCursorState(
        NativeMethods.CURSORINFO cursorInfo,
        bool hasClipRect,
        NativeMethods.RECT clipRect,
        int virtualX,
        int virtualY,
        int virtualWidth,
        int virtualHeight,
        string? coordinateSpace = null,
        Frame? targetWindowBounds = null,
        Frame? targetClientBounds = null,
        CaptureCoordinateBasis? basis = null,
        bool drawn = false)
    {
        bool visible = (cursorInfo.flags & NativeMethods.CURSOR_SHOWING) != 0;
        bool suppressed = (cursorInfo.flags & NativeMethods.CURSOR_SUPPRESSED) != 0;
        int screenX = cursorInfo.ptScreenPos.X;
        int screenY = cursorInfo.ptScreenPos.Y;

        CursorIconMetadata meta = ResolveIconMetadata(cursorInfo.hCursor);
        bool isClipped = hasClipRect &&
                         ComputeIsClipped(clipRect, virtualX, virtualY, virtualWidth, virtualHeight, targetClientBounds);

        Frame? clipBounds = isClipped
            ? new Frame(
                clipRect.Left,
                clipRect.Top,
                Math.Max(0, clipRect.Right - clipRect.Left),
                Math.Max(0, clipRect.Bottom - clipRect.Top))
            : null;

        string mode = ClassifyMode(visible, suppressed, isClipped);

        Frame? insideRefBounds = targetClientBounds ?? targetWindowBounds;
        bool? insideTarget = null;
        if (insideRefBounds is not null && insideRefBounds.Width > 0 && insideRefBounds.Height > 0)
        {
            insideTarget =
                screenX >= insideRefBounds.X &&
                screenX < insideRefBounds.X + insideRefBounds.Width &&
                screenY >= insideRefBounds.Y &&
                screenY < insideRefBounds.Y + insideRefBounds.Height;
        }

        string effectiveSpace;
        if (CoordinateTransform.TryNormalizeCoordinateSpace(coordinateSpace, out var normalizedSpace))
        {
            effectiveSpace = normalizedSpace;
        }
        else if (targetClientBounds is not null)
        {
            effectiveSpace = "client";
        }
        else if (targetWindowBounds is not null)
        {
            effectiveSpace = "window";
        }
        else
        {
            effectiveSpace = "screen";
        }

        int originX;
        int originY;
        int containerW;
        int containerH;
        bool preferWindowForBasis =
            (effectiveSpace is "image" or "normalized" or "vlm1000") &&
            string.Equals(basis?.BaseSpace, "window", StringComparison.OrdinalIgnoreCase);

        if (effectiveSpace == "screen")
        {
            originX = virtualX;
            originY = virtualY;
            containerW = virtualWidth;
            containerH = virtualHeight;
        }
        else if ((effectiveSpace == "window" || preferWindowForBasis) && targetWindowBounds is not null)
        {
            originX = (int)Math.Round(targetWindowBounds.X, MidpointRounding.AwayFromZero);
            originY = (int)Math.Round(targetWindowBounds.Y, MidpointRounding.AwayFromZero);
            containerW = (int)Math.Round(targetWindowBounds.Width, MidpointRounding.AwayFromZero);
            containerH = (int)Math.Round(targetWindowBounds.Height, MidpointRounding.AwayFromZero);
        }
        else if (targetClientBounds is not null)
        {
            originX = (int)Math.Round(targetClientBounds.X, MidpointRounding.AwayFromZero);
            originY = (int)Math.Round(targetClientBounds.Y, MidpointRounding.AwayFromZero);
            containerW = (int)Math.Round(targetClientBounds.Width, MidpointRounding.AwayFromZero);
            containerH = (int)Math.Round(targetClientBounds.Height, MidpointRounding.AwayFromZero);
        }
        else if (targetWindowBounds is not null)
        {
            originX = (int)Math.Round(targetWindowBounds.X, MidpointRounding.AwayFromZero);
            originY = (int)Math.Round(targetWindowBounds.Y, MidpointRounding.AwayFromZero);
            containerW = (int)Math.Round(targetWindowBounds.Width, MidpointRounding.AwayFromZero);
            containerH = (int)Math.Round(targetWindowBounds.Height, MidpointRounding.AwayFromZero);
        }
        else
        {
            originX = virtualX;
            originY = virtualY;
            containerW = virtualWidth;
            containerH = virtualHeight;
        }

        (double projectedX, double projectedY) = CoordinateTransform.ProjectScreenToSpace(
            screenX,
            screenY,
            effectiveSpace,
            originX,
            originY,
            containerW,
            containerH,
            basis);

        return new CursorState
        {
            ScreenX = screenX,
            ScreenY = screenY,
            Visible = visible,
            Suppressed = suppressed,
            Shape = meta.Shape,
            HotspotX = meta.HotspotX,
            HotspotY = meta.HotspotY,
            IsClipped = isClipped,
            ClipBounds = clipBounds,
            InsideTarget = insideTarget,
            X = projectedX,
            Y = projectedY,
            CoordinateSpace = effectiveSpace,
            Mode = mode,
            Drawn = drawn
        };
    }

    public static Bitmap CopyAndDrawCursorOverlay(
        Bitmap sourceBitmap,
        int captureOriginX,
        int captureOriginY,
        out bool drawn,
        IntPtr? cursorHandleOverride = null,
        int? cursorScreenXOverride = null,
        int? cursorScreenYOverride = null,
        bool? cursorVisibleOverride = null)
    {
        ArgumentNullException.ThrowIfNull(sourceBitmap);

        var detached = new Bitmap(sourceBitmap.Width, sourceBitmap.Height, PixelFormat.Format32bppArgb);
        try
        {
            using (var g = Graphics.FromImage(detached))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(sourceBitmap, 0, 0);
            }

            drawn = DrawCursorOnDetachedBitmap(
                detached,
                captureOriginX,
                captureOriginY,
                cursorHandleOverride,
                cursorScreenXOverride,
                cursorScreenYOverride,
                cursorVisibleOverride);
            return detached;
        }
        catch
        {
            detached.Dispose();
            throw;
        }
    }

    internal static unsafe Bitmap CopyLeaseAndDrawCursorOverlay(
        in DxgiFrameLease lease,
        int captureOriginX,
        int captureOriginY,
        out bool drawn,
        IntPtr? cursorHandleOverride = null,
        int? cursorScreenXOverride = null,
        int? cursorScreenYOverride = null,
        bool? cursorVisibleOverride = null)
    {
        if (!lease.IsValid || lease.RoiPtr == 0 || lease.RoiWidth <= 0 || lease.RoiHeight <= 0)
        {
            throw new ArgumentException("DXGI frame lease is invalid or empty.", nameof(lease));
        }

        int width = lease.RoiWidth;
        int height = lease.RoiHeight;
        int srcStride = lease.Stride;
        int rowBytes = checked(width * 4);

        var detached = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            var rect = new Rectangle(0, 0, width, height);
            BitmapData bmpData = detached.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte* srcBase = (byte*)lease.RoiPtr;
                byte* dstBase = (byte*)bmpData.Scan0;
                int dstStride = bmpData.Stride;

                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + ((long)y * srcStride),
                        dstBase + ((long)y * dstStride),
                        rowBytes,
                        rowBytes);
                }
            }
            finally
            {
                detached.UnlockBits(bmpData);
            }

            drawn = DrawCursorOnDetachedBitmap(
                detached,
                captureOriginX,
                captureOriginY,
                cursorHandleOverride,
                cursorScreenXOverride,
                cursorScreenYOverride,
                cursorVisibleOverride);
            return detached;
        }
        catch
        {
            detached.Dispose();
            throw;
        }
    }

    public static bool DrawCursorOnDetachedBitmap(
        Bitmap detachedBitmap,
        int captureOriginX,
        int captureOriginY,
        IntPtr? cursorHandleOverride = null,
        int? cursorScreenXOverride = null,
        int? cursorScreenYOverride = null,
        bool? cursorVisibleOverride = null)
    {
        ArgumentNullException.ThrowIfNull(detachedBitmap);

        if (detachedBitmap.Width <= 0 || detachedBitmap.Height <= 0)
        {
            return false;
        }

        IntPtr hCursor;
        int screenX;
        int screenY;
        bool visible;

        if (cursorHandleOverride.HasValue &&
            cursorScreenXOverride.HasValue &&
            cursorScreenYOverride.HasValue &&
            cursorVisibleOverride.HasValue)
        {
            hCursor = cursorHandleOverride.Value;
            screenX = cursorScreenXOverride.Value;
            screenY = cursorScreenYOverride.Value;
            visible = cursorVisibleOverride.Value;
        }
        else
        {
            var cursorInfo = new NativeMethods.CURSORINFO
            {
                cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>()
            };
            bool ok = NativeMethods.GetCursorInfo(ref cursorInfo);

            hCursor = cursorHandleOverride ?? (ok ? cursorInfo.hCursor : IntPtr.Zero);
            screenX = cursorScreenXOverride ?? cursorInfo.ptScreenPos.X;
            screenY = cursorScreenYOverride ?? cursorInfo.ptScreenPos.Y;
            visible = cursorVisibleOverride ??
                      (ok &&
                       (cursorInfo.flags & NativeMethods.CURSOR_SHOWING) != 0 &&
                       (cursorInfo.flags & NativeMethods.CURSOR_SUPPRESSED) == 0);
        }

        if (!visible || hCursor == IntPtr.Zero)
        {
            return false;
        }

        CursorIconMetadata meta = ResolveIconMetadata(hCursor);
        int drawX = screenX - captureOriginX - meta.HotspotX;
        int drawY = screenY - captureOriginY - meta.HotspotY;

        int cursorW = Math.Clamp(NativeMethods.GetSystemMetrics(SM_CXCURSOR), 32, 256);
        int cursorH = Math.Clamp(NativeMethods.GetSystemMetrics(SM_CYCURSOR), 32, 256);

        if (drawX >= detachedBitmap.Width ||
            drawY >= detachedBitmap.Height ||
            drawX + cursorW <= 0 ||
            drawY + cursorH <= 0)
        {
            return false;
        }

        bool iconDrawn;
        using (var g = Graphics.FromImage(detachedBitmap))
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                iconDrawn = NativeMethods.DrawIconEx(
                    hdc,
                    drawX,
                    drawY,
                    hCursor,
                    0,
                    0,
                    0,
                    IntPtr.Zero,
                    NativeMethods.DI_NORMAL);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }

        if (!iconDrawn)
        {
            return false;
        }

        int normW = Math.Max(cursorW, 64);
        int normH = Math.Max(cursorH, 64);
        int x0 = Math.Clamp(drawX, 0, detachedBitmap.Width);
        int y0 = Math.Clamp(drawY, 0, detachedBitmap.Height);
        int x1 = Math.Clamp(drawX + normW, 0, detachedBitmap.Width);
        int y1 = Math.Clamp(drawY + normH, 0, detachedBitmap.Height);
        if (x1 > x0 && y1 > y0)
        {
            NormalizeAlphaRegion(detachedBitmap, x0, y0, x1 - x0, y1 - y0);
        }

        return true;
    }

    private static unsafe void NormalizeAlphaRegion(Bitmap bitmap, int x, int y, int width, int height)
    {
        var rect = new Rectangle(x, y, width, height);
        BitmapData bmpData = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            byte* basePtr = (byte*)bmpData.Scan0;
            int stride = bmpData.Stride;

            for (int row = 0; row < height; row++)
            {
                uint* pixelRow = (uint*)(basePtr + ((long)row * stride));
                for (int col = 0; col < width; col++)
                {
                    pixelRow[col] |= 0xFF000000u;
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }
    }
}
