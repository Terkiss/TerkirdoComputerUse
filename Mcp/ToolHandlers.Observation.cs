using System.Text.Json;
using TerkirdoComputer.Core;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Mcp;

public sealed partial class ToolHandlers
{
    internal ToolCallResult ListApps()
    {
        string result = _automationService.ListApps();
        return ToolCallResult.TextResult(result, isError: false);
    }

    internal ToolCallResult GetAppState(Dictionary<string, object?> args)
    {
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out _, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        var (textLimit, tlErr) = GetOptionalTextLimit(args, "text_limit");
        if (tlErr != null) return ToolCallResult.TextResult(tlErr, isError: true);

        var (maxNodes, mnErr) = GetOptionalPositiveInt(args, "max_tree_nodes");
        if (mnErr != null) return ToolCallResult.TextResult(mnErr, isError: true);

        var (maxDepth, mdErr) = GetOptionalPositiveInt(args, "max_tree_depth");
        if (mdErr != null) return ToolCallResult.TextResult(mdErr, isError: true);

        bool includeAx = GetOptionalBool(args, "include_ax") ?? GetOptionalBool(args, "includeAx") ?? true;
        bool includeScreenshot = GetOptionalBool(args, "include_screenshot") ?? GetOptionalBool(args, "includeScreenshot") ?? true;
        bool clientOnly = GetOptionalBool(args, "client_only") ?? GetOptionalBool(args, "clientOnly") ?? false;
        bool ensureFreshAfterFocus = GetOptionalBool(args, "ensure_fresh_after_focus") ?? GetOptionalBool(args, "ensureFreshAfterFocus") ?? false;
        string? windowPlacement = GetOptionalString(args, "window_placement") ?? GetOptionalString(args, "windowPlacement");

        bool includeCursor = GetOptionalIncludeCursor(args) ?? true;
        bool? drawCursor = GetOptionalDrawCursor(args);
        string? captureBackend = GetOptionalCaptureBackend(args);
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        if (!string.IsNullOrWhiteSpace(coordinateSpace))
        {
            _ = CoordinateTransform.ParseCoordinateSpace(coordinateSpace, clientOnly ? "client" : "window");
        }

        double? regionX = GetOptionalDouble(args, "region_x") ?? GetOptionalDouble(args, "regionX");
        double? regionY = GetOptionalDouble(args, "region_y") ?? GetOptionalDouble(args, "regionY");
        double? regionWidth = GetOptionalDouble(args, "region_width") ?? GetOptionalDouble(args, "regionWidth");
        double? regionHeight = GetOptionalDouble(args, "region_height") ?? GetOptionalDouble(args, "regionHeight");

        if (!includeAx && !includeScreenshot)
        {
            return ToolCallResult.TextResult("At least one of include_ax or include_screenshot must be true", isError: true);
        }

        var snapshot = _automationService.BuildSnapshot(
            app,
            textLimit,
            maxNodes ?? 1200,
            maxDepth ?? 64,
            includeScreenshot,
            includeAx,
            windowPlacement,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            clientOnly,
            pid,
            includeCursor,
            drawCursor,
            captureBackend);

        if (ensureFreshAfterFocus)
        {
            IntPtr snapHwnd = snapshot.WindowHandle.HasValue ? new IntPtr(snapshot.WindowHandle.Value) : IntPtr.Zero;
            snapshot.FreshFrameAcquired = WindowManager.EnsureFreshFrameForObservation(snapHwnd, null);
            if (includeScreenshot && snapHwnd != IntPtr.Zero)
            {
                string? refreshedShot = ScreenCapture.CaptureWindowImageBase64(
                    snapshot.WindowBounds,
                    snapHwnd,
                    out string refreshedMime,
                    out ScreenCaptureMetadata refreshedMeta,
                    regionX,
                    regionY,
                    regionWidth,
                    regionHeight,
                    clientOnly: clientOnly,
                    captureBackend: captureBackend,
                    drawCursor: drawCursor);
                if (!string.IsNullOrEmpty(refreshedShot))
                {
                    snapshot.ScreenshotPngBase64 = refreshedShot;
                    snapshot.ScreenshotMimeType = refreshedMime;
                    snapshot.ScreenshotUnavailable = false;
                    snapshot.CaptureWidth = refreshedMeta.CaptureWidth;
                    snapshot.CaptureHeight = refreshedMeta.CaptureHeight;
                    snapshot.ImageWidth = refreshedMeta.ImageWidth;
                    snapshot.ImageHeight = refreshedMeta.ImageHeight;
                    snapshot.ScaleX = refreshedMeta.ScaleX;
                    snapshot.ScaleY = refreshedMeta.ScaleY;
                    snapshot.CaptureBackend = refreshedMeta.CaptureBackend;
                    snapshot.CaptureBackendFallbackReason = refreshedMeta.CaptureBackendFallbackReason;
                    snapshot.CursorDrawn = refreshedMeta.CursorDrawn;
                }
            }
        }

        return snapshot.ToToolCallResult();
    }

    internal ToolCallResult CaptureScreen(Dictionary<string, object?> args)
    {
        string display = GetOptionalString(args, "display") ?? "all";
        double? regionX = GetOptionalDouble(args, "x");
        double? regionY = GetOptionalDouble(args, "y");
        double? regionWidth = GetOptionalDouble(args, "width");
        double? regionHeight = GetOptionalDouble(args, "height");
        string? format = GetOptionalString(args, "format");
        int? maxDimension = GetOptionalInt(args, "max_dimension") ?? GetOptionalInt(args, "maxDimension");
        bool ensureFreshAfterFocus = GetOptionalBool(args, "ensure_fresh_after_focus") ?? GetOptionalBool(args, "ensureFreshAfterFocus") ?? false;

        bool includeCursor = GetOptionalIncludeCursor(args) ?? true;
        bool? drawCursor = GetOptionalDrawCursor(args);
        string? captureBackend = GetOptionalCaptureBackend(args);
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        if (!string.IsNullOrWhiteSpace(coordinateSpace))
        {
            _ = CoordinateTransform.ParseCoordinateSpace(coordinateSpace, "screen");
        }

        var snapshot = ScreenCapture.CaptureScreen(
            display,
            regionX,
            regionY,
            regionWidth,
            regionHeight,
            format,
            maxDimension,
            ensureFreshAfterFocus: ensureFreshAfterFocus,
            captureBackend: captureBackend,
            drawCursor: drawCursor,
            includeCursor: includeCursor);

        string json = JsonSerializer.Serialize(snapshot, JsonOptions);

        var content = new List<ContentItem>
        {
            new() { Type = "text", Text = json }
        };

        if (!string.IsNullOrEmpty(snapshot.Frame?.Base64))
        {
            content.Add(new ContentItem
            {
                Type = "image",
                Data = snapshot.Frame.Base64,
                MimeType = string.IsNullOrWhiteSpace(snapshot.MimeType) ? "image/png" : snapshot.MimeType
            });
        }

        return new ToolCallResult
        {
            Content = content,
            IsError = false
        };
    }

    internal ToolCallResult ProbeScreen(Dictionary<string, object?> args)
    {
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        string? display = GetOptionalString(args, "display");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        bool includeCursor = GetOptionalIncludeCursor(args) ?? true;
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);
        bool ensureFreshAfterFocus = GetOptionalBool(args, "ensure_fresh_after_focus") ?? GetOptionalBool(args, "ensureFreshAfterFocus") ?? false;

        if (!TryExtractProbeSpecs(args, out var points, out var regions, out string? specErr))
        {
            return ToolCallResult.TextResult(specErr ?? "Invalid probe_screen points/regions", isError: true);
        }

        var result = ScreenProbe.Probe(
            _automationService,
            app,
            pid,
            display,
            coordinateSpace,
            points,
            regions,
            fastNonBlocking: false,
            ensureFreshAfterFocus: ensureFreshAfterFocus,
            includeCursor: includeCursor,
            imageWidth: explicitImageWidth,
            imageHeight: explicitImageHeight);

        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal ToolCallResult WaitFor(Dictionary<string, object?> args, CancellationToken cancellationToken = default)
    {
        var result = WaitForAsync(args, cancellationToken).GetAwaiter().GetResult();
        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: !result.Ok);
    }

    internal async Task<VisionWaitResult> WaitForAsync(Dictionary<string, object?> args, CancellationToken cancellationToken = default)
    {
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            throw new ArgumentException(pidErr);
        }

        string? display = GetOptionalString(args, "display");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);

        if (!TryExtractProbeSpecs(args, out var points, out var regions, out string? specErr, toolNameForError: "wait_for"))
        {
            throw new ArgumentException(specErr ?? "Invalid wait_for points/regions");
        }

        int? pollHz = GetOptionalInt(args, "poll_hz") ?? GetOptionalInt(args, "pollHz");
        int? timeoutMs = GetOptionalInt(args, "timeout_ms") ?? GetOptionalInt(args, "timeoutMs");
        string? matchMode = GetOptionalString(args, "match_mode") ?? GetOptionalString(args, "matchMode");
        int? consecutiveHits = GetOptionalInt(args, "consecutive_hits") ?? GetOptionalInt(args, "consecutiveHits");

        if (!TryExtractWaitReactionSpec(args, out var onMatch, out string? reactErr))
        {
            throw new ArgumentException(reactErr ?? "Invalid on_match reaction specification");
        }

        return await VisionWaitService.WaitAsync(
            _automationService,
            app,
            pid,
            display,
            coordinateSpace,
            points,
            regions,
            pollHz,
            timeoutMs,
            matchMode,
            consecutiveHits,
            onMatch,
            ExecuteActionLocked,
            cancellationToken,
            imageWidth: explicitImageWidth,
            imageHeight: explicitImageHeight).ConfigureAwait(false);
    }

    internal ToolCallResult ManageSharedFrame(Dictionary<string, object?> args)
    {
        string? action = GetRequiredString(args, "action");
        if (string.IsNullOrEmpty(action))
        {
            return ToolCallResult.TextResult("Missing required argument: action (expected 'start', 'stop', or 'status')", isError: true);
        }

        string normAction = action.Trim().ToLowerInvariant();
        if (normAction == "status")
        {
            var status = SharedFrameStreamService.GetStatus();
            return ToolCallResult.TextResult(JsonSerializer.Serialize(status, JsonOptions), isError: false);
        }

        if (normAction == "stop")
        {
            var stopped = SharedFrameStreamService.StopSync();
            return ToolCallResult.TextResult(JsonSerializer.Serialize(stopped, JsonOptions), isError: false);
        }

        if (normAction != "start")
        {
            return ToolCallResult.TextResult($"Unsupported manage_shared_frame action '{action}'. Valid options: start, stop, status.", isError: true);
        }

        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        string? display = GetOptionalString(args, "display");
        bool clientOnly = GetOptionalBool(args, "client_only") ?? GetOptionalBool(args, "clientOnly") ?? true;
        double? regionX = GetOptionalDouble(args, "region_x") ?? GetOptionalDouble(args, "regionX");
        double? regionY = GetOptionalDouble(args, "region_y") ?? GetOptionalDouble(args, "regionY");
        double? regionW = GetOptionalDouble(args, "region_width") ?? GetOptionalDouble(args, "regionWidth");
        double? regionH = GetOptionalDouble(args, "region_height") ?? GetOptionalDouble(args, "regionHeight");
        int maxFps = GetOptionalInt(args, "max_fps") ?? GetOptionalInt(args, "maxFps") ?? 60;
        bool onlyOnChange = GetOptionalBool(args, "only_on_change") ?? GetOptionalBool(args, "onlyOnChange") ?? true;

        int? ownerPid = null;
        if (args.TryGetValue("owner_pid", out var rawOwner) && rawOwner != null)
        {
            if (!int.TryParse(rawOwner.ToString(), out int op) || op <= 0)
            {
                return ToolCallResult.TextResult("owner_pid must be a positive integer.", isError: true);
            }
            ownerPid = op;
        }
        else if (args.TryGetValue("ownerPid", out var rawOwnerCamel) && rawOwnerCamel != null)
        {
            if (!int.TryParse(rawOwnerCamel.ToString(), out int op) || op <= 0)
            {
                return ToolCallResult.TextResult("owner_pid must be a positive integer.", isError: true);
            }
            ownerPid = op;
        }

        var started = SharedFrameStreamService.StartSync(
            _automationService,
            app,
            pid,
            display,
            clientOnly,
            regionX,
            regionY,
            regionW,
            regionH,
            maxFps,
            onlyOnChange,
            ownerPid);

        return ToolCallResult.TextResult(JsonSerializer.Serialize(started, JsonOptions), isError: false);
    }

    internal ToolCallResult GetCursorState(Dictionary<string, object?> args)
    {
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        string? display = GetOptionalString(args, "display");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);

        var state = _automationService.GetCursorState(app, pid, display, coordinateSpace);
        string json = JsonSerializer.Serialize(state, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal static bool TryExtractProbeSpecs(
        Dictionary<string, object?> args,
        out List<PointProbeSpec> points,
        out List<RegionProbeSpec> regions,
        out string? error,
        string toolNameForError = "probe_screen")
    {
        points = [];
        regions = [];
        error = null;

        if (args.TryGetValue("points", out var rawPoints) && rawPoints != null)
        {
            if (!TryNormalizeObjectList(rawPoints, "points", out var pointDicts, out error))
            {
                return false;
            }

            for (int i = 0; i < pointDicts.Count; i++)
            {
                var d = pointDicts[i];
                double? x = GetOptionalDouble(d, "x");
                double? y = GetOptionalDouble(d, "y");
                if (!x.HasValue || !y.HasValue)
                {
                    error = $"points[{i}] requires numeric 'x' and 'y'.";
                    return false;
                }

                int tolerance = GetOptionalInt(d, "tolerance") ?? 16;
                string? expectedHex = GetOptionalString(d, "expected_hex") ?? GetOptionalString(d, "expectedHex");
                string? label = GetOptionalString(d, "label");
                bool negate = GetOptionalBool(d, "negate") ?? false;

                points.Add(new PointProbeSpec
                {
                    Label = label,
                    X = x.Value,
                    Y = y.Value,
                    ExpectedHex = expectedHex,
                    Tolerance = tolerance,
                    Negate = negate
                });
            }
        }

        if (args.TryGetValue("regions", out var rawRegions) && rawRegions != null)
        {
            if (!TryNormalizeObjectList(rawRegions, "regions", out var regDicts, out error))
            {
                return false;
            }

            for (int i = 0; i < regDicts.Count; i++)
            {
                var d = regDicts[i];
                double? x = GetOptionalDouble(d, "x");
                double? y = GetOptionalDouble(d, "y");
                double? w = GetOptionalDouble(d, "width");
                double? h = GetOptionalDouble(d, "height");
                if (!x.HasValue || !y.HasValue || !w.HasValue || !h.HasValue)
                {
                    error = $"regions[{i}] requires numeric 'x', 'y', 'width', and 'height'.";
                    return false;
                }

                int tolerance = GetOptionalInt(d, "tolerance") ?? 24;
                string? targetHex = GetOptionalString(d, "target_hex") ?? GetOptionalString(d, "targetHex");
                string? label = GetOptionalString(d, "label");
                int? minMatchCount = GetOptionalInt(d, "min_match_count") ?? GetOptionalInt(d, "minMatchCount");
                double? minMatchRatio = GetOptionalDouble(d, "min_match_ratio") ?? GetOptionalDouble(d, "minMatchRatio");
                string? changedFromHash = GetOptionalString(d, "changed_from_hash") ?? GetOptionalString(d, "changedFromHash");

                regions.Add(new RegionProbeSpec
                {
                    Label = label,
                    X = x.Value,
                    Y = y.Value,
                    Width = w.Value,
                    Height = h.Value,
                    TargetHex = targetHex,
                    Tolerance = tolerance,
                    MinMatchCount = minMatchCount,
                    MinMatchRatio = minMatchRatio,
                    ChangedFromHash = changedFromHash
                });
            }
        }

        if (points.Count + regions.Count < 1)
        {
            error = $"{toolNameForError} requires at least one item in 'points' or 'regions'.";
            return false;
        }

        return true;
    }

    internal static bool TryExtractWaitReactionSpec(
        Dictionary<string, object?> args,
        out VisionWaitReactionSpec? spec,
        out string? error)
    {
        spec = null;
        error = null;

        object? raw = null;
        if (!args.TryGetValue("on_match", out raw) || raw == null)
        {
            args.TryGetValue("onMatch", out raw);
        }

        if (raw == null)
        {
            return true;
        }

        if (raw is string jsonStr)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonStr);
                raw = JsonElementToObject(doc.RootElement);
            }
            catch (Exception ex)
            {
                error = $"Invalid JSON in on_match: {ex.Message}";
                return false;
            }
        }
        else if (raw is JsonElement je)
        {
            raw = JsonElementToObject(je);
        }

        if (raw is not Dictionary<string, object?> rawDict)
        {
            error = "on_match must be an object.";
            return false;
        }

        var d = new Dictionary<string, object?>(rawDict, StringComparer.OrdinalIgnoreCase);
        string? rawType = GetOptionalString(d, "type") ?? GetOptionalString(d, "action");
        if (string.IsNullOrWhiteSpace(rawType) && d.ContainsKey("steps"))
        {
            rawType = "batch_actions";
        }

        if (string.IsNullOrWhiteSpace(rawType))
        {
            error = "on_match requires 'type' (or 'action', e.g. 'click', 'press_key', 'move_mouse', 'batch_actions').";
            return false;
        }

        string normType = rawType.Trim().ToLowerInvariant() switch
        {
            "move-mouse" => "move_mouse",
            "press-key" => "press_key",
            "batch" or "batch-actions" => "batch_actions",
            "timeslices" or "execute-timeslices" => "execute_timeslices",
            "release-inputs" => "release_inputs",
            var t => t
        };

        bool useCentroid = GetOptionalBool(d, "use_matched_centroid") ?? GetOptionalBool(d, "useMatchedCentroid") ?? false;
        string? centroidLabel = null;
        string? target = GetOptionalString(d, "target");
        if (!string.IsNullOrWhiteSpace(target))
        {
            string t = target.Trim();
            if (string.Equals(t, "@centroid", StringComparison.OrdinalIgnoreCase))
            {
                useCentroid = true;
            }
            else if (t.StartsWith("@centroid:", StringComparison.OrdinalIgnoreCase))
            {
                string labelPart = t["@centroid:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(labelPart))
                {
                    error = "on_match target '@centroid:<label>' requires a non-empty region label.";
                    return false;
                }
                useCentroid = true;
                centroidLabel = labelPart;
            }
            else
            {
                error = $"Invalid on_match target '{target}'. Expected '@centroid' or '@centroid:<label>'.";
                return false;
            }
        }

        double offsetX = GetOptionalDouble(d, "offset_x") ?? GetOptionalDouble(d, "offsetX") ?? 0.0;
        double offsetY = GetOptionalDouble(d, "offset_y") ?? GetOptionalDouble(d, "offsetY") ?? 0.0;

        spec = new VisionWaitReactionSpec
        {
            ActionType = normType,
            Args = d,
            UseMatchedCentroid = useCentroid,
            CentroidLabel = centroidLabel,
            OffsetX = offsetX,
            OffsetY = offsetY
        };
        return true;
    }
}
