using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TerkirdoComputer.Core;
using TerkirdoComputer.Mcp;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest.Endpoints;

internal static class ActionEndpoints
{
    public static void Map(WebApplication app, ToolHandlers toolHandlers)
    {
        // --- Desktop & Game Actions (Protected by ActionLock) ---
        app.MapPost("/api/actions/click", async (ClickRequest req) =>
        {
            string? elementIndex = CoordinateTransform.ResolveStringAlias(req.ElementIndexSnake, req.ElementIndex, "element_index", "elementIndex", ignoreCase: false);
            string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
            int? clickCount = CoordinateTransform.ResolveAlias(req.ClickCountSnake, req.ClickCount, "click_count", "clickCount");
            string? mouseButton = CoordinateTransform.ResolveStringAlias(req.MouseButtonSnake, req.MouseButton, "mouse_button", "mouseButton");
            string? buttonState = CoordinateTransform.ResolveStringAlias(req.ButtonStateSnake, req.ButtonState, "button_state", "buttonState");
            int? holdMs = CoordinateTransform.ResolveAlias(req.HoldMsSnake, req.HoldMs, "hold_ms", "holdMs");
            string? clickMethod = CoordinateTransform.ResolveStringAlias(req.ClickMethodSnake, req.ClickMethod, "click_method", "clickMethod");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (!string.IsNullOrEmpty(elementIndex)) args["element_index"] = elementIndex;
                if (req.X.HasValue) args["x"] = req.X.Value;
                if (req.Y.HasValue) args["y"] = req.Y.Value;
                if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                if (clickCount.HasValue) args["click_count"] = clickCount.Value;
                if (!string.IsNullOrEmpty(mouseButton)) args["mouse_button"] = mouseButton;
                if (!string.IsNullOrEmpty(buttonState)) args["button_state"] = buttonState;
                if (holdMs.HasValue) args["hold_ms"] = holdMs.Value;
                if (!string.IsNullOrEmpty(clickMethod)) args["click_method"] = clickMethod;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("click", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/move-mouse", async (MoveMouseRequest req) =>
        {
            string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
            double? dx = CoordinateTransform.ResolveAlias(req.DeltaXSnake, req.DeltaX, "delta_x", "deltaX");
            double? dy = CoordinateTransform.ResolveAlias(req.DeltaYSnake, req.DeltaY, "delta_y", "deltaY");
            int? durationMs = CoordinateTransform.ResolveAlias(req.DurationMsSnake, req.DurationMs, "duration_ms", "durationMs");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (req.X.HasValue) args["x"] = req.X.Value;
                if (req.Y.HasValue) args["y"] = req.Y.Value;
                if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                if (dx.HasValue) args["delta_x"] = dx.Value;
                if (dy.HasValue) args["delta_y"] = dy.Value;
                if (req.Steps.HasValue) args["steps"] = req.Steps.Value;
                if (durationMs.HasValue) args["duration_ms"] = durationMs.Value;
                if (!string.IsNullOrEmpty(req.Method)) args["method"] = req.Method;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("move_mouse", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/trajectory", async (TrajectoryRequest req) =>
        {
            double? intervalMs = CoordinateTransform.ResolveAlias(req.IntervalMsSnake, req.IntervalMs, "interval_ms", "intervalMs");
            string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
            string? mouseButton = CoordinateTransform.ResolveStringAlias(req.MouseButtonSnake, req.MouseButton, "mouse_button", "mouseButton");
            bool? holdButton = CoordinateTransform.ResolveAlias(req.HoldButtonSnake, req.HoldButton, "hold_button", "holdButton");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (req.Waypoints.HasValue) args["waypoints"] = req.Waypoints.Value;
                if (intervalMs.HasValue) args["interval_ms"] = intervalMs.Value;
                if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                if (!string.IsNullOrEmpty(req.Method)) args["method"] = req.Method;
                if (!string.IsNullOrEmpty(mouseButton)) args["mouse_button"] = mouseButton;
                if (holdButton.HasValue) args["hold_button"] = holdButton.Value;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("follow_trajectory", args);
                if (result.IsError)
                {
                    return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
                }

                string? summaryJson = result.Content.FirstOrDefault()?.Text;
                if (!string.IsNullOrEmpty(summaryJson))
                {
                    var summary = JsonSerializer.Deserialize<TrajectoryExecutionResult>(summaryJson);
                    if (summary != null)
                    {
                        return Results.Ok(new
                        {
                            ok = summary.Ok,
                            waypointsExecuted = summary.WaypointsExecuted,
                            plannedDurationMs = summary.PlannedDurationMs,
                            actualDurationMs = summary.ActualDurationMs,
                            maxDriftMs = summary.MaxDriftMs,
                            coordinateSpace = summary.CoordinateSpace,
                            method = summary.Method,
                            buttonHeld = summary.ButtonHeld,
                            content = result.Content,
                            isError = false
                        });
                    }
                }

                return Results.Ok(result);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/timeslices", async (HttpContext httpContext, TimeslicesRequest req) =>
        {
            try
            {
                string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
                double? sliceMs = CoordinateTransform.ResolveAlias(req.SliceMsSnake, req.SliceMs, "slice_ms", "sliceMs");
                double? tapMs = CoordinateTransform.ResolveAlias(req.TapMsSnake, req.TapMs, "tap_ms", "tapMs");
                double? totalDx = CoordinateTransform.ResolveAlias(req.TotalDeltaXSnake, req.TotalDeltaX, "total_delta_x", "totalDeltaX");
                double? totalDy = CoordinateTransform.ResolveAlias(req.TotalDeltaYSnake, req.TotalDeltaY, "total_delta_y", "totalDeltaY");
                string? focusPolicy = CoordinateTransform.ResolveStringAlias(req.FocusPolicySnake, req.FocusPolicy, "focus_policy", "focusPolicy");
                int? focusTimeoutMs = CoordinateTransform.ResolveAlias(req.FocusTimeoutMsSnake, req.FocusTimeoutMs, "focus_timeout_ms", "focusTimeoutMs");
                bool? allowSamePid = CoordinateTransform.ResolveAlias(req.AllowSamePidSnake, req.AllowSamePid, "allow_same_pid", "allowSamePid");
                bool? ensureFresh = CoordinateTransform.ResolveAlias(req.EnsureFreshAfterFocusSnake, req.EnsureFreshAfterFocus, "ensure_fresh_after_focus", "ensureFreshAfterFocus");
                int? handoffGraceMs = CoordinateTransform.ResolveAlias(req.HandoffGraceMsSnake, req.HandoffGraceMs, "handoff_grace_ms", "handoffGraceMs");
                JsonElement? handoffRel = RestContractHelpers.ResolveJsonAlias(req.HandoffReleaseKeysSnake, req.HandoffReleaseKeys, "handoff_release_keys", "handoffReleaseKeys");
                bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
                int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
                int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

                return await ActionLock.ExecuteAsync(() =>
                {
                    var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                    if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                    if (!string.IsNullOrEmpty(req.Method)) args["method"] = req.Method;
                    if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                    if (sliceMs.HasValue) args["slice_ms"] = sliceMs.Value;
                    if (tapMs.HasValue) args["tap_ms"] = tapMs.Value;
                    if (totalDx.HasValue) args["total_delta_x"] = totalDx.Value;
                    if (totalDy.HasValue) args["total_delta_y"] = totalDy.Value;
                    if (!string.IsNullOrEmpty(focusPolicy)) args["focus_policy"] = focusPolicy;
                    if (focusTimeoutMs.HasValue) args["focus_timeout_ms"] = focusTimeoutMs.Value;
                    if (allowSamePid.HasValue) args["allow_same_pid"] = allowSamePid.Value;
                    if (ensureFresh.HasValue) args["ensure_fresh_after_focus"] = ensureFresh.Value;
                    if (handoffGraceMs.HasValue) args["handoff_grace_ms"] = handoffGraceMs.Value;
                    if (handoffRel.HasValue) args["handoff_release_keys"] = handoffRel.Value;
                    if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                    if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                    if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;

                    if (req.Slices.HasValue &&
                        req.Slices.Value.ValueKind != JsonValueKind.Null &&
                        req.Slices.Value.ValueKind != JsonValueKind.Undefined)
                    {
                        args["slices"] = req.Slices.Value;
                    }

                    RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                    var result = toolHandlers.ExecuteActionLocked("execute_timeslices", args, httpContext.RequestAborted);
                    if (result.Problem != null)
                    {
                        return RestContractHelpers.ProblemResult(result.Problem);
                    }

                    string errText = result.Content.FirstOrDefault()?.Text ?? "";
                    if (result.IsError && errText.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                    {
                        string target = !string.IsNullOrWhiteSpace(req.App) ? req.App! : (req.Pid.HasValue ? $"pid:{req.Pid.Value}" : "unknown");
                        return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, errText));
                    }

                    if (result.TimesliceResult != null)
                    {
                        if (!result.TimesliceResult.Ok)
                        {
                            if (result.TimesliceResult.Status == "cancelled" && httpContext.RequestAborted.IsCancellationRequested)
                            {
                                return Results.StatusCode(499);
                            }
                            return Results.Json(result.TimesliceResult, statusCode: StatusCodes.Status409Conflict);
                        }

                        return Results.Ok(result.TimesliceResult);
                    }

                    return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
                }, timeoutMs: RestEndpoints.DefaultActionLockTimeoutMsOverrideForTests ?? 35_000, cancellationToken: httpContext.RequestAborted);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (TimeoutException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.Timeout(ex.Message));
            }
            catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });

        app.MapPost("/api/actions/secondary", async (SecondaryRequest req) =>
        {
            string? elementIndex = CoordinateTransform.ResolveStringAlias(req.ElementIndexSnake, req.ElementIndex, "element_index", "elementIndex", ignoreCase: false);
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["element_index"] = elementIndex,
                    ["action"] = req.Action
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;

                var result = toolHandlers.ExecuteActionLocked("perform_secondary_action", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/scroll", async (ScrollRequest req) =>
        {
            string? elementIndex = CoordinateTransform.ResolveStringAlias(req.ElementIndexSnake, req.ElementIndex, "element_index", "elementIndex", ignoreCase: false);
            string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
            string? scrollMethod = CoordinateTransform.ResolveStringAlias(req.ScrollMethodSnake, req.ScrollMethod, "scroll_method", "scrollMethod");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["direction"] = req.Direction
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (!string.IsNullOrEmpty(elementIndex)) args["element_index"] = elementIndex;
                if (req.X.HasValue) args["x"] = req.X.Value;
                if (req.Y.HasValue) args["y"] = req.Y.Value;
                if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                if (req.Pages.HasValue) args["pages"] = req.Pages.Value;
                if (!string.IsNullOrEmpty(scrollMethod)) args["scroll_method"] = scrollMethod;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;

                var result = toolHandlers.ExecuteActionLocked("scroll", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/drag", async (DragRequest req) =>
        {
            double? fromX = CoordinateTransform.ResolveAlias(req.FromXSnake, req.FromX, "from_x", "fromX");
            double? fromY = CoordinateTransform.ResolveAlias(req.FromYSnake, req.FromY, "from_y", "fromY");
            double? toX = CoordinateTransform.ResolveAlias(req.ToXSnake, req.ToX, "to_x", "toX");
            double? toY = CoordinateTransform.ResolveAlias(req.ToYSnake, req.ToY, "to_y", "toY");
            string? coordSpace = CoordinateTransform.ResolveStringAlias(req.CoordinateSpaceSnake, req.CoordinateSpace, "coordinate_space", "coordinateSpace");
            int? durationMs = CoordinateTransform.ResolveAlias(req.DurationMsSnake, req.DurationMs, "duration_ms", "durationMs");
            string? dragMethod = CoordinateTransform.ResolveStringAlias(req.DragMethodSnake, req.DragMethod, "drag_method", "dragMethod");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");
            int? imageWidth = CoordinateTransform.ResolveAlias(req.ImageWidthSnake, req.ImageWidth, "image_width", "imageWidth");
            int? imageHeight = CoordinateTransform.ResolveAlias(req.ImageHeightSnake, req.ImageHeight, "image_height", "imageHeight");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["from_x"] = fromX,
                    ["from_y"] = fromY,
                    ["to_x"] = toX,
                    ["to_y"] = toY
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (!string.IsNullOrEmpty(coordSpace)) args["coordinate_space"] = coordSpace;
                if (durationMs.HasValue) args["duration_ms"] = durationMs.Value;
                if (!string.IsNullOrEmpty(dragMethod)) args["drag_method"] = dragMethod;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                if (imageWidth.HasValue) args["image_width"] = imageWidth.Value;
                if (imageHeight.HasValue) args["image_height"] = imageHeight.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("drag", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/type", async (TypeRequest req) =>
        {
            string? keyMethod = CoordinateTransform.ResolveStringAlias(req.KeyMethodSnake, req.KeyMethod, "key_method", "keyMethod");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["text"] = req.Text
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (!string.IsNullOrEmpty(keyMethod)) args["key_method"] = keyMethod;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("type_text", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/press-key", async (PressKeyRequest req) =>
        {
            string? keyMethod = CoordinateTransform.ResolveStringAlias(req.KeyMethodSnake, req.KeyMethod, "key_method", "keyMethod");
            string? keyState = CoordinateTransform.ResolveStringAlias(req.KeyStateSnake, req.KeyState, "key_state", "keyState") ?? req.Action;
            int? holdMs = CoordinateTransform.ResolveAlias(req.HoldMsSnake, req.HoldMs, "hold_ms", "holdMs");
            int? repeatIntervalMs = CoordinateTransform.ResolveAlias(req.RepeatIntervalMsSnake, req.RepeatIntervalMs, "repeat_interval_ms", "repeatIntervalMs");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["key"] = req.Key
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (!string.IsNullOrEmpty(keyMethod)) args["key_method"] = keyMethod;
                if (!string.IsNullOrEmpty(keyState)) args["key_state"] = keyState;
                if (holdMs.HasValue) args["hold_ms"] = holdMs.Value;
                if (req.Repeat.HasValue) args["repeat"] = req.Repeat.Value;
                if (repeatIntervalMs.HasValue) args["repeat_interval_ms"] = repeatIntervalMs.Value;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteActionLocked("press_key", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/batch", async (BatchActionsRequest req) =>
        {
            bool? stopOnError = CoordinateTransform.ResolveAlias(req.StopOnErrorSnake, req.StopOnError, "stop_on_error", "stopOnError");
            bool? releaseOnError = CoordinateTransform.ResolveAlias(req.ReleaseOnErrorSnake, req.ReleaseOnError, "release_on_error", "releaseOnError");
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (req.Steps.HasValue) args["steps"] = req.Steps.Value;
                if (stopOnError.HasValue) args["stop_on_error"] = stopOnError.Value;
                if (releaseOnError.HasValue) args["release_on_error"] = releaseOnError.Value;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;
                RestContractHelpers.ApplyOptionalHumanize(args, req.Humanize);

                var result = toolHandlers.ExecuteBatchLocked(args);
                if (result.HttpStatusCode == StatusCodes.Status409Conflict || result.Problem != null)
                {
                    return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
                }
                return result.IsError ? Results.BadRequest(result) : Results.Ok(result);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/release-inputs", () =>
        {
            var released = ActiveInputTracker.ReleaseAll();
            return Results.Ok(released);
        });

        app.MapPost("/api/actions/set-value", async (SetValueRequest req) =>
        {
            string? elementIndex = CoordinateTransform.ResolveStringAlias(req.ElementIndexSnake, req.ElementIndex, "element_index", "elementIndex", ignoreCase: false);
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["element_index"] = elementIndex,
                    ["value"] = req.Value
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;

                var result = toolHandlers.ExecuteActionLocked("set_value", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });

        app.MapPost("/api/actions/query", (QueryRequest req) =>
        {
            int? maxNodes = CoordinateTransform.ResolveAlias(req.MaxNodesSnake, req.MaxNodes, "max_nodes", "maxNodes");
            int? windowId = CoordinateTransform.ResolveAlias(req.WindowIdSnake, req.WindowId, "window_id", "windowId");

            var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
            if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
            if (!string.IsNullOrEmpty(req.Text)) args["text"] = req.Text;
            if (!string.IsNullOrEmpty(req.Role)) args["role"] = req.Role;
            if (req.Exact.HasValue) args["exact"] = req.Exact.Value;
            if (req.Limit.HasValue) args["limit"] = req.Limit.Value;
            if (maxNodes.HasValue) args["max_nodes"] = maxNodes.Value;
            if (windowId.HasValue) args["window_id"] = windowId.Value;

            var result = toolHandlers.CallTool("query", args);
            return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
        });

        app.MapPost("/api/actions/select-text", async (SelectTextRequest req) =>
        {
            string? elementIndex = CoordinateTransform.ResolveStringAlias(req.ElementIndexSnake, req.ElementIndex, "element_index", "elementIndex", ignoreCase: false);
            bool? skipSnapshot = CoordinateTransform.ResolveAlias(req.SkipSnapshotSnake, req.SkipSnapshot, "skip_snapshot", "skipSnapshot");

            return await ActionLock.ExecuteAsync(() =>
            {
                var args = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["element_index"] = elementIndex,
                    ["text"] = req.Text
                };
                if (!string.IsNullOrEmpty(req.App)) args["app"] = req.App;
                if (req.Pid.HasValue) args["pid"] = req.Pid.Value;
                if (req.Prefix != null) args["prefix"] = req.Prefix;
                if (req.Suffix != null) args["suffix"] = req.Suffix;
                if (!string.IsNullOrEmpty(req.Selection)) args["selection"] = req.Selection;
                if (skipSnapshot.HasValue) args["skip_snapshot"] = skipSnapshot.Value;

                var result = toolHandlers.ExecuteActionLocked("select_text", args);
                return RestContractHelpers.MapActionResult(result, req.App, req.Pid);
            }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
        });
    }
}
