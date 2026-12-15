using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TerkirdoComputer.Core;
using TerkirdoComputer.Mcp;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest.Endpoints;

internal static class AppAndCaptureEndpoints
{
    private static void AttachCaptureHeaders(
        HttpContext httpContext,
        ScreenCaptureMetadata metadata,
        string coordinateSpace,
        CursorState? cursorState)
    {
        httpContext.Response.Headers["X-Terkirdo-Image-Width"] = metadata.ImageWidth.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Image-Height"] = metadata.ImageHeight.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Scale-X"] = metadata.ScaleX.ToString("F6", CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Scale-Y"] = metadata.ScaleY.ToString("F6", CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Capture-Width"] = metadata.CaptureWidth.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Capture-Height"] = metadata.CaptureHeight.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Coordinate-Space"] = coordinateSpace;
        httpContext.Response.Headers["X-Terkirdo-Capture-Backend"] = metadata.CaptureBackend;
        httpContext.Response.Headers["X-Terkirdo-Origin-X"] = metadata.OriginX.ToString(CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Terkirdo-Origin-Y"] = metadata.OriginY.ToString(CultureInfo.InvariantCulture);

        if (cursorState != null)
        {
            httpContext.Response.Headers["X-Terkirdo-Cursor-X"] = cursorState.X.ToString("0.###", CultureInfo.InvariantCulture);
            httpContext.Response.Headers["X-Terkirdo-Cursor-Y"] = cursorState.Y.ToString("0.###", CultureInfo.InvariantCulture);
            httpContext.Response.Headers["X-Terkirdo-Cursor-Mode"] = cursorState.Mode;
        }
    }

    public static void Map(WebApplication app, AutomationService automationService, ToolHandlers toolHandlers)
    {
        // --- Application Exploration ---
        app.MapGet("/api/apps", () =>
        {
            var items = automationService.ListAppItems();
            string raw = AutomationService.FormatAppListText(items);
            var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return Results.Ok(new { apps = lines, items, raw });
        });

        IResult HandleGetAppState(
            string? appQuery,
            int? pid,
            string? text_limit,
            string? textLimit,
            int? max_tree_nodes,
            int? maxTreeNodes,
            int? max_tree_depth,
            int? maxTreeDepth,
            bool? include_ax,
            bool? includeAx,
            bool? include_screenshot,
            bool? includeScreenshot,
            bool? client_only,
            bool? clientOnly,
            string? window_placement,
            string? windowPlacement,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend,
            string? format,
            int? max_dimension,
            int? maxDimension)
        {
            if (string.IsNullOrWhiteSpace(appQuery) && !pid.HasValue)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments("Missing target application: specify '?pid=<positive-int>' (from GET /api/apps items[i].pid) or '?app=<name>'."));
            }

            if (pid.HasValue && pid.Value <= 0)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments($"Invalid pid '{pid.Value}': pid must be a positive integer. Tip: Query GET /api/apps and use items[i].pid with ?pid=<id>, and avoid PowerShell built-in $PID."));
            }

            string? tl = CoordinateTransform.ResolveStringAlias(text_limit, textLimit, "text_limit", "textLimit");
            int? mn = CoordinateTransform.ResolveAlias(max_tree_nodes, maxTreeNodes, "max_tree_nodes", "maxTreeNodes");
            int? md = CoordinateTransform.ResolveAlias(max_tree_depth, maxTreeDepth, "max_tree_depth", "maxTreeDepth");
            bool? incAx = CoordinateTransform.ResolveAlias(include_ax, includeAx, "include_ax", "includeAx");
            bool? incScreen = CoordinateTransform.ResolveAlias(include_screenshot, includeScreenshot, "include_screenshot", "includeScreenshot");
            bool? co = CoordinateTransform.ResolveAlias(client_only, clientOnly, "client_only", "clientOnly");
            string? winPlace = CoordinateTransform.ResolveStringAlias(window_placement, windowPlacement, "window_placement", "windowPlacement");
            double? rx = CoordinateTransform.ResolveAlias(region_x, regionX, "region_x", "regionX");
            double? ry = CoordinateTransform.ResolveAlias(region_y, regionY, "region_y", "regionY");
            double? rw = CoordinateTransform.ResolveAlias(region_width, regionWidth, "region_width", "regionWidth");
            double? rh = CoordinateTransform.ResolveAlias(region_height, regionHeight, "region_height", "regionHeight");
            bool? ef = CoordinateTransform.ResolveAlias(ensure_fresh_after_focus, ensureFreshAfterFocus, "ensure_fresh_after_focus", "ensureFreshAfterFocus");
            bool? incCursor = CoordinateTransform.ResolveAlias(include_cursor, includeCursor, "include_cursor", "includeCursor");
            bool? drawCur = CoordinateTransform.ResolveAlias(draw_cursor, drawCursor, "draw_cursor", "drawCursor");
            string? backend = CoordinateTransform.ResolveStringAlias(capture_backend, captureBackend, "capture_backend", "captureBackend");
            int? maxDim = CoordinateTransform.ResolveAlias(max_dimension, maxDimension, "max_dimension", "maxDimension");

            var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(appQuery)) args["app"] = appQuery;
            if (pid.HasValue) args["pid"] = pid.Value;
            if (!string.IsNullOrEmpty(tl)) args["text_limit"] = tl;
            if (mn.HasValue) args["max_tree_nodes"] = mn.Value;
            if (md.HasValue) args["max_tree_depth"] = md.Value;
            if (incAx.HasValue) args["include_ax"] = incAx.Value;
            if (incScreen.HasValue) args["include_screenshot"] = incScreen.Value;
            if (co.HasValue) args["client_only"] = co.Value;
            if (!string.IsNullOrEmpty(winPlace)) args["window_placement"] = winPlace;
            if (rx.HasValue) args["region_x"] = rx.Value;
            if (ry.HasValue) args["region_y"] = ry.Value;
            if (rw.HasValue) args["region_width"] = rw.Value;
            if (rh.HasValue) args["region_height"] = rh.Value;
            if (ef.HasValue) args["ensure_fresh_after_focus"] = ef.Value;
            if (incCursor.HasValue) args["include_cursor"] = incCursor.Value;
            if (drawCur.HasValue) args["draw_cursor"] = drawCur.Value;
            if (!string.IsNullOrEmpty(backend)) args["capture_backend"] = backend;
            if (!string.IsNullOrEmpty(format)) args["format"] = format;
            if (maxDim.HasValue) args["max_dimension"] = maxDim.Value;

            var result = toolHandlers.CallTool("get_app_state", args);
            if (result.IsError)
            {
                if (result.Problem != null)
                {
                    return RestContractHelpers.ProblemResult(result.Problem);
                }

                string? errText = result.Content.Count > 0 ? result.Content[0].Text : null;
                if (errText != null && (errText.Contains("include_ax") ||
                                        errText.Contains("window_placement") ||
                                        errText.Contains("Region ") ||
                                        errText.Contains("Missing required argument", StringComparison.OrdinalIgnoreCase) ||
                                        errText.Contains("Invalid pid", StringComparison.OrdinalIgnoreCase) ||
                                        errText.Contains("must be a positive integer")))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(errText));
                }

                string targetLabel = pid.HasValue ? $"pid:{pid.Value}" : (appQuery ?? "unknown");
                return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(targetLabel, errText));
            }

            var snapshot = automationService.GetCurrentSnapshot(appQuery, pid);
            return Results.Ok(new { result, snapshot });
        }

        app.MapGet("/api/apps/state", (
            string? app,
            int? pid,
            string? text_limit,
            string? textLimit,
            int? max_tree_nodes,
            int? maxTreeNodes,
            int? max_tree_depth,
            int? maxTreeDepth,
            bool? include_ax,
            bool? includeAx,
            bool? include_screenshot,
            bool? includeScreenshot,
            bool? client_only,
            bool? clientOnly,
            string? window_placement,
            string? windowPlacement,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend,
            string? format,
            int? max_dimension,
            int? maxDimension) =>
            HandleGetAppState(
                app, pid, text_limit, textLimit, max_tree_nodes, maxTreeNodes, max_tree_depth, maxTreeDepth,
                include_ax, includeAx, include_screenshot, includeScreenshot, client_only, clientOnly,
                window_placement, windowPlacement, region_x, regionX, region_y, regionY, region_width, regionWidth,
                region_height, regionHeight, ensure_fresh_after_focus, ensureFreshAfterFocus,
                include_cursor, includeCursor, draw_cursor, drawCursor, capture_backend, captureBackend,
                format, max_dimension, maxDimension));

        app.MapGet("/api/apps/{query}/state", (
            string query,
            int? pid,
            string? text_limit,
            string? textLimit,
            int? max_tree_nodes,
            int? maxTreeNodes,
            int? max_tree_depth,
            int? maxTreeDepth,
            bool? include_ax,
            bool? includeAx,
            bool? include_screenshot,
            bool? includeScreenshot,
            bool? client_only,
            bool? clientOnly,
            string? window_placement,
            string? windowPlacement,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend,
            string? format,
            int? max_dimension,
            int? maxDimension) =>
            HandleGetAppState(
                query, pid, text_limit, textLimit, max_tree_nodes, maxTreeNodes, max_tree_depth, maxTreeDepth,
                include_ax, includeAx, include_screenshot, includeScreenshot, client_only, clientOnly,
                window_placement, windowPlacement, region_x, regionX, region_y, regionY, region_width, regionWidth,
                region_height, regionHeight, ensure_fresh_after_focus, ensureFreshAfterFocus,
                include_cursor, includeCursor, draw_cursor, drawCursor, capture_backend, captureBackend,
                format, max_dimension, maxDimension));

        IResult HandleGetAppScreenshot(
            HttpContext httpContext,
            string? appQuery,
            int? pid,
            bool? client_only,
            bool? clientOnly,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            string? format,
            int? max_dimension,
            int? maxDimension,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend)
        {
            if (string.IsNullOrWhiteSpace(appQuery) && !pid.HasValue)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments("Missing target application: specify '?pid=<positive-int>' (from GET /api/apps items[i].pid) or '?app=<name>'."));
            }

            if (pid.HasValue && pid.Value <= 0)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments($"Invalid pid '{pid.Value}': pid must be a positive integer. Tip: Query GET /api/apps and use items[i].pid with ?pid=<id>, and avoid PowerShell built-in $PID."));
            }

            string targetLabel = pid.HasValue ? $"pid:{pid.Value}" : (appQuery ?? "unknown");

            try
            {
                bool co = CoordinateTransform.ResolveAlias(client_only, clientOnly, "client_only", "clientOnly") ?? false;
                double? rx = CoordinateTransform.ResolveAlias(region_x, regionX, "region_x", "regionX");
                double? ry = CoordinateTransform.ResolveAlias(region_y, regionY, "region_y", "regionY");
                double? rw = CoordinateTransform.ResolveAlias(region_width, regionWidth, "region_width", "regionWidth");
                double? rh = CoordinateTransform.ResolveAlias(region_height, regionHeight, "region_height", "regionHeight");
                int? maxDim = CoordinateTransform.ResolveAlias(max_dimension, maxDimension, "max_dimension", "maxDimension");
                bool ensureFresh = CoordinateTransform.ResolveAlias(ensure_fresh_after_focus, ensureFreshAfterFocus, "ensure_fresh_after_focus", "ensureFreshAfterFocus") ?? false;
                bool incCursor = CoordinateTransform.ResolveAlias(include_cursor, includeCursor, "include_cursor", "includeCursor") ?? true;
                bool? drawCur = CoordinateTransform.ResolveAlias(draw_cursor, drawCursor, "draw_cursor", "drawCursor");
                string? backend = CoordinateTransform.ResolveStringAlias(capture_backend, captureBackend, "capture_backend", "captureBackend");

                _ = ScreenCapture.ValidateOptionalRegion(rx, ry, rw, rh, "region_");
                _ = ScreenCapture.ApplyOverrides(OcuConfig.LoadImageCaptureConfig(), format, maxDim, drawCur);

                if (ensureFresh)
                {
                    var proc = automationService.ResolveApp(appQuery, pid);
                    IntPtr hwnd = WindowManager.GetTargetHwnd(proc);
                    if (hwnd == IntPtr.Zero) hwnd = proc.MainWindowHandle;
                    bool freshAcquired = WindowManager.EnsureFreshFrameForObservation(hwnd, null);
                    httpContext.Response.Headers["X-Terkirdo-Fresh-Frame-Acquired"] = freshAcquired ? "true" : "false";
                }

                byte[]? directBytes = automationService.CaptureWindowScreenshotBytes(
                    appQuery,
                    pid,
                    out string directMime,
                    out ScreenCaptureMetadata metadata,
                    rx,
                    ry,
                    rw,
                    rh,
                    format,
                    maxDim,
                    clientOnly: co,
                    captureBackend: backend,
                    drawCursor: drawCur,
                    ensureFreshAfterFocus: false);

                if (directBytes == null || directBytes.Length == 0)
                {
                    return Results.NotFound(new { error = "Screenshot not available for this application." });
                }

                string coordSpace = co ? "client" : "window";
                CursorState? cursorState = null;
                if (incCursor)
                {
                    try
                    {
                        cursorState = automationService.GetCursorState(appQuery, pid, display: null, coordinateSpace: coordSpace);
                    }
                    catch
                    {
                        cursorState = null;
                    }
                }

                AttachCaptureHeaders(httpContext, metadata, coordSpace, cursorState);
                return Results.File(directBytes, string.IsNullOrWhiteSpace(directMime) ? "image/png" : directMime);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(targetLabel, ex.Message));
                }

                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(targetLabel, ex.Message));
            }
        }

        // Direct Browser / High-FPS Vision Binary Window Screenshot Endpoints (query-PID alias + legacy path parameter)
        app.MapGet("/api/apps/screenshot", (
            HttpContext httpContext,
            string? app,
            int? pid,
            bool? client_only,
            bool? clientOnly,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            string? format,
            int? max_dimension,
            int? maxDimension,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend) =>
            HandleGetAppScreenshot(
                httpContext, app, pid, client_only, clientOnly, region_x, regionX, region_y, regionY,
                region_width, regionWidth, region_height, regionHeight, format, max_dimension, maxDimension,
                ensure_fresh_after_focus, ensureFreshAfterFocus, include_cursor, includeCursor,
                draw_cursor, drawCursor, capture_backend, captureBackend));

        app.MapGet("/api/apps/{query}/screenshot", (
            HttpContext httpContext,
            string query,
            int? pid,
            bool? client_only,
            bool? clientOnly,
            double? region_x,
            double? regionX,
            double? region_y,
            double? regionY,
            double? region_width,
            double? regionWidth,
            double? region_height,
            double? regionHeight,
            string? format,
            int? max_dimension,
            int? maxDimension,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend) =>
            HandleGetAppScreenshot(
                httpContext, query, pid, client_only, clientOnly, region_x, regionX, region_y, regionY,
                region_width, regionWidth, region_height, regionHeight, format, max_dimension, maxDimension,
                ensure_fresh_after_focus, ensureFreshAfterFocus, include_cursor, includeCursor,
                draw_cursor, drawCursor, capture_backend, captureBackend));

        // --- OS Extensions: Multi-Monitor Displays & ROI Screenshots ---
        app.MapGet("/api/screens", () =>
        {
            try
            {
                var displays = ScreenCapture.GetDisplays();
                return Results.Ok(new { displays });
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });

        app.MapGet("/api/screens/screenshot", (
            HttpContext httpContext,
            string? display,
            bool? raw,
            double? x,
            double? y,
            double? width,
            double? height,
            string? format,
            int? max_dimension,
            int? maxDimension,
            bool? ensure_fresh_after_focus,
            bool? ensureFreshAfterFocus,
            bool? include_cursor,
            bool? includeCursor,
            bool? draw_cursor,
            bool? drawCursor,
            string? capture_backend,
            string? captureBackend) =>
        {
            try
            {
                int? maxDim = CoordinateTransform.ResolveAlias(max_dimension, maxDimension, "max_dimension", "maxDimension");
                bool ensureFresh = CoordinateTransform.ResolveAlias(ensure_fresh_after_focus, ensureFreshAfterFocus, "ensure_fresh_after_focus", "ensureFreshAfterFocus") ?? false;
                bool incCursor = CoordinateTransform.ResolveAlias(include_cursor, includeCursor, "include_cursor", "includeCursor") ?? true;
                bool? drawCur = CoordinateTransform.ResolveAlias(draw_cursor, drawCursor, "draw_cursor", "drawCursor");
                string? backend = CoordinateTransform.ResolveStringAlias(capture_backend, captureBackend, "capture_backend", "captureBackend");

                if (raw == true)
                {
                    // Zero-Base64 direct byte[] path for 30-60 FPS Python (OpenCV/numpy) & C# HttpClient loops
                    byte[] rawBytes = ScreenCapture.CaptureScreenRawBytes(
                        display ?? "all",
                        out _,
                        out _,
                        out string mimeType,
                        out ScreenCaptureMetadata metadata,
                        x,
                        y,
                        width,
                        height,
                        format,
                        maxDim,
                        ensureFresh,
                        captureBackend: backend,
                        drawCursor: drawCur);

                    CursorState? cursorState = null;
                    if (incCursor)
                    {
                        try
                        {
                            cursorState = automationService.GetCursorState(app: null, pid: null, display: display, coordinateSpace: "screen");
                        }
                        catch
                        {
                            cursorState = null;
                        }
                    }

                    AttachCaptureHeaders(httpContext, metadata, "screen", cursorState);
                    return Results.File(rawBytes, string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType);
                }

                var snapshot = ScreenCapture.CaptureScreen(
                    display ?? "all",
                    x,
                    y,
                    width,
                    height,
                    format,
                    maxDim,
                    ensureFresh,
                    captureBackend: backend,
                    drawCursor: drawCur,
                    includeCursor: incCursor);

                return Results.Ok(snapshot);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.DisplayNotFound(display ?? "unknown", ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });

        // --- Vision Tool #26: Cursor State Sensor ---
        app.MapGet("/api/vision/cursor", (
            string? app,
            int? pid,
            string? display,
            string? coordinate_space,
            string? coordinateSpace) =>
        {
            if (pid.HasValue && pid.Value <= 0)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments($"Invalid pid '{pid.Value}': pid must be a positive integer."));
            }

            try
            {
                string? coordSpace = CoordinateTransform.ResolveStringAlias(
                    coordinate_space,
                    coordinateSpace,
                    "coordinate_space",
                    "coordinateSpace");

                var cursor = automationService.GetCursorState(app, pid, display, coordSpace);
                return Results.Ok(cursor);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = pid.HasValue ? $"pid:{pid.Value}" : (app ?? "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                if (ex.Message.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.DisplayNotFound(display ?? "1", ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
            {
                string target = pid.HasValue ? $"pid:{pid.Value}" : (app ?? "unknown");
                return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
            }
        });

        // --- Vision Probe ---
        app.MapPost("/api/vision/probe", (VisionProbeRequest req) =>
        {
            string? coordSpace = CoordinateTransform.ResolveStringAlias(
                req.CoordinateSpaceSnake,
                req.CoordinateSpace,
                "coordinate_space",
                "coordinateSpace");
            bool? ensureFresh = CoordinateTransform.ResolveAlias(
                req.EnsureFreshAfterFocusSnake,
                req.EnsureFreshAfterFocus,
                "ensure_fresh_after_focus",
                "ensureFreshAfterFocus");
            bool? includeCursor = CoordinateTransform.ResolveAlias(
                req.IncludeCursorSnake,
                req.IncludeCursor,
                "include_cursor",
                "includeCursor");
            int? imageWidth = CoordinateTransform.ResolveAlias(
                req.ImageWidthSnake,
                req.ImageWidth,
                "image_width",
                "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(
                req.ImageHeightSnake,
                req.ImageHeight,
                "image_height",
                "imageHeight");

            var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
            if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
            if (!string.IsNullOrEmpty(req.Display)) args["display"] = req.Display;
            if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
            if (req.Points.HasValue) args["points"] = req.Points.Value;
            if (req.Regions.HasValue) args["regions"] = req.Regions.Value;
            if (ensureFresh.HasValue) args["ensure_fresh_after_focus"] = ensureFresh.Value;
            if (includeCursor.HasValue) args["include_cursor"] = includeCursor.Value;
            if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
            if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;

            var result = toolHandlers.CallTool("probe_screen", args);
            if (result.IsError)
            {
                if (result.Problem != null)
                {
                    return RestContractHelpers.ProblemResult(result.Problem);
                }

                string errText = result.Content.FirstOrDefault()?.Text ?? "Invalid probe request";
                if (errText.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, errText));
                }
                if (errText.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.DisplayNotFound(req.Display ?? "1", errText));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(errText));
            }

            string? probeJson = result.Content.FirstOrDefault()?.Text;
            if (!string.IsNullOrEmpty(probeJson))
            {
                var parsed = JsonSerializer.Deserialize<VisionProbeResult>(probeJson);
                if (parsed != null)
                {
                    return Results.Ok(parsed);
                }
            }

            return Results.Ok(result);
        });

        // --- Pillar 1: 120Hz Low-Level Signal Reflex & In-Process <2ms Reaction (ActionLock-Free Polling) ---
        app.MapPost("/api/vision/wait", async (HttpContext httpContext, VisionWaitRequest req) =>
        {
            string? coordSpace = CoordinateTransform.ResolveStringAlias(
                req.CoordinateSpaceSnake,
                req.CoordinateSpace,
                "coordinate_space",
                "coordinateSpace");
            int? pollHz = CoordinateTransform.ResolveAlias(req.PollHzSnake, req.PollHz, "poll_hz", "pollHz");
            int? timeoutMs = CoordinateTransform.ResolveAlias(req.TimeoutMsSnake, req.TimeoutMs, "timeout_ms", "timeoutMs");
            string? matchMode = CoordinateTransform.ResolveStringAlias(req.MatchModeSnake, req.MatchMode, "match_mode", "matchMode");
            int? consecutiveHits = CoordinateTransform.ResolveAlias(req.ConsecutiveHitsSnake, req.ConsecutiveHits, "consecutive_hits", "consecutiveHits");
            JsonElement? onMatch = RestContractHelpers.ResolveJsonAlias(req.OnMatchSnake, req.OnMatch, "on_match", "onMatch");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
            if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
            if (!string.IsNullOrEmpty(req.Display)) args["display"] = req.Display;
            if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
            if (req.Points.HasValue) args["points"] = req.Points.Value;
            if (req.Regions.HasValue) args["regions"] = req.Regions.Value;
            if (pollHz.HasValue) args["poll_hz"] = pollHz.Value;
            if (timeoutMs.HasValue) args["timeout_ms"] = timeoutMs.Value;
            if (!string.IsNullOrEmpty(matchMode)) args["match_mode"] = matchMode;
            if (consecutiveHits.HasValue) args["consecutive_hits"] = consecutiveHits.Value;
            if (onMatch.HasValue) args["on_match"] = onMatch.Value;
            if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
            if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;

            try
            {
                var waitResult = await toolHandlers.WaitForAsync(args, httpContext.RequestAborted);
                return Results.Ok(waitResult);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (TooManyWaitersException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.TooManyWaiters(ex.Message));
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
            {
                string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                if (ex.Message.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.DisplayNotFound(req.Display ?? "1", ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
        });

        // --- Pillar 3: Zero-Copy Shared Memory Frame Ring ("TKSM" Seqlock + Double-Buffer, Loopback Only) ---
        SharedFrameStreamService.EnsureWarm();
        app.MapGet("/api/vision/shared-frame", (HttpContext httpContext) =>
        {
            if (!RestContractHelpers.IsLoopbackCaller(httpContext))
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.ShmLocalOnly());
            }

            return Results.Ok(SharedFrameStreamService.GetStatus());
        });

        app.MapPost("/api/vision/shared-frame/start", async (HttpContext httpContext) =>
        {
            if (!RestContractHelpers.IsLoopbackCaller(httpContext))
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.ShmLocalOnly());
            }

            SharedFrameStartRequest req;
            try
            {
                if (httpContext.Request.ContentLength is > 0 || httpContext.Request.HasJsonContentType())
                {
                    req = await httpContext.Request.ReadFromJsonAsync<SharedFrameStartRequest>(cancellationToken: httpContext.RequestAborted)
                          ?? new SharedFrameStartRequest();
                }
                else
                {
                    req = new SharedFrameStartRequest();
                }
            }
            catch (JsonException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments($"Invalid JSON payload: {ex.Message}"));
            }

            try
            {
                bool clientOnly = CoordinateTransform.ResolveAlias(req.ClientOnlySnake, req.ClientOnly, "client_only", "clientOnly") ?? true;
                double? regionX = CoordinateTransform.ResolveAlias(req.RegionXSnake, req.RegionX, "region_x", "regionX");
                double? regionY = CoordinateTransform.ResolveAlias(req.RegionYSnake, req.RegionY, "region_y", "regionY");
                double? regionW = CoordinateTransform.ResolveAlias(req.RegionWidthSnake, req.RegionWidth, "region_width", "regionWidth");
                double? regionH = CoordinateTransform.ResolveAlias(req.RegionHeightSnake, req.RegionHeight, "region_height", "regionHeight");
                int maxFps = CoordinateTransform.ResolveAlias(req.MaxFpsSnake, req.MaxFps, "max_fps", "maxFps") ?? 60;
                bool onlyOnChange = CoordinateTransform.ResolveAlias(req.OnlyOnChangeSnake, req.OnlyOnChange, "only_on_change", "onlyOnChange") ?? true;
                int? ownerPid = CoordinateTransform.ResolveAlias(req.OwnerPidSnake, req.OwnerPid, "owner_pid", "ownerPid");

                var status = await SharedFrameStreamService.StartAsync(
                    automationService,
                    req.App,
                    req.Pid,
                    req.Display,
                    clientOnly,
                    regionX,
                    regionY,
                    regionW,
                    regionH,
                    maxFps,
                    onlyOnChange,
                    ownerPid,
                    cancellationToken: httpContext.RequestAborted);

                return Results.Ok(status);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
            {
                string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                if (ex.Message.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.DisplayNotFound(req.Display ?? "1", ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
        });

        app.MapPost("/api/vision/shared-frame/stop", async (HttpContext httpContext) =>
        {
            if (!RestContractHelpers.IsLoopbackCaller(httpContext))
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.ShmLocalOnly());
            }

            var stopped = await SharedFrameStreamService.StopAsync(httpContext.RequestAborted);
            return Results.Ok(stopped);
        });
    }
}
