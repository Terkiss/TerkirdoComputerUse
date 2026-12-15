using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Rest;

internal static class RestContractHelpers
{
    public const string ProblemJsonContentType = "application/problem+json";

    public static async Task WriteProblemDetailsAsync(HttpContext context, ProblemDetails problem)
    {
        context.Response.StatusCode = problem.Status;
        await context.Response.WriteAsJsonAsync(
            problem,
            options: null,
            contentType: ProblemJsonContentType,
            cancellationToken: CancellationToken.None);
    }

    public static IResult ProblemResult(ProblemDetails problem) =>
        Results.Json(problem, statusCode: problem.Status, contentType: ProblemJsonContentType);

    public static bool IsLoopbackCaller(HttpContext context) =>
        context.Connection.RemoteIpAddress == null || IPAddress.IsLoopback(context.Connection.RemoteIpAddress);

    public static bool IsLoopbackOrigin(string rawOrigin)
    {
        if (string.IsNullOrWhiteSpace(rawOrigin) ||
            string.Equals(rawOrigin, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public static JsonElement? ResolveJsonAlias(
        JsonElement? snakeValue,
        JsonElement? camelValue,
        string snakeName,
        string camelName)
    {
        bool hasSnake = snakeValue.HasValue &&
                        snakeValue.Value.ValueKind != JsonValueKind.Null &&
                        snakeValue.Value.ValueKind != JsonValueKind.Undefined;
        bool hasCamel = camelValue.HasValue &&
                        camelValue.Value.ValueKind != JsonValueKind.Null &&
                        camelValue.Value.ValueKind != JsonValueKind.Undefined;

        if (hasSnake && hasCamel)
        {
            if (!string.Equals(snakeValue!.Value.GetRawText(), camelValue!.Value.GetRawText(), StringComparison.Ordinal))
            {
                throw new CoordinateTransformException(
                    ProblemDetails.ConflictingArguments(
                        $"Conflicting argument aliases '{snakeName}' and '{camelName}'.",
                        hint: $"Provide only one of '{snakeName}' or '{camelName}', or ensure both carry the same value."));
            }

            return snakeValue.Value;
        }

        return hasSnake ? snakeValue : (hasCamel ? camelValue : null);
    }

    public static void ApplyOptionalHumanize(Dictionary<string, object?> args, JsonElement? humanize)
    {
        if (humanize.HasValue &&
            humanize.Value.ValueKind != JsonValueKind.Null &&
            humanize.Value.ValueKind != JsonValueKind.Undefined)
        {
            args["humanize"] = humanize.Value;
        }
    }

    public static IResult MapActionResult(ToolCallResult result, string? app, int? pid = null)
    {
        if (!result.IsError)
        {
            return Results.Ok(result);
        }

        if (result.HttpStatusCode == StatusCodes.Status409Conflict)
        {
            if (result.TimesliceResult != null)
            {
                return Results.Json(result.TimesliceResult, statusCode: StatusCodes.Status409Conflict);
            }
            if (result.Problem != null)
            {
                return ProblemResult(result.Problem);
            }
            return Results.Conflict(result);
        }

        if (result.Problem != null)
        {
            return ProblemResult(result.Problem);
        }

        string errText = result.Content.FirstOrDefault()?.Text ?? "";
        if (errText.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
        {
            string target = !string.IsNullOrWhiteSpace(app) ? app! : (pid.HasValue ? $"pid:{pid.Value}" : "unknown");
            return ProblemResult(ProblemDetails.AppNotFound(target, errText));
        }
        if (errText.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase))
        {
            return ProblemResult(ProblemDetails.DisplayNotFound("unknown", errText));
        }

        return Results.BadRequest(result);
    }
}

/// <summary>
/// Request payload for /api/actions/click.
/// ClickMethod options: "auto" (default), "accessibility", "app_post", "stealth", "global", "hardware".
/// </summary>
public sealed record ClickRequest(
    string? App = null,
    int? Pid = null,
    string? ElementIndex = null,
    double? X = null,
    double? Y = null,
    string? CoordinateSpace = null,
    int? ClickCount = null,
    string? MouseButton = null,
    string? ClickMethod = null,
    bool? SkipSnapshot = null,
    string? ButtonState = null,
    int? HoldMs = null,
    JsonElement? Humanize = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("element_index")] public string? ElementIndexSnake { get; init; }
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("click_count")] public int? ClickCountSnake { get; init; }
    [JsonPropertyName("mouse_button")] public string? MouseButtonSnake { get; init; }
    [JsonPropertyName("button_state")] public string? ButtonStateSnake { get; init; }
    [JsonPropertyName("hold_ms")] public int? HoldMsSnake { get; init; }
    [JsonPropertyName("click_method")] public string? ClickMethodSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record MoveMouseRequest(
    string? App = null,
    int? Pid = null,
    double? X = null,
    double? Y = null,
    string? CoordinateSpace = null,
    double? DeltaX = null,
    double? DeltaY = null,
    int? Steps = null,
    int? DurationMs = null,
    string? Method = null,
    bool? SkipSnapshot = null,
    JsonElement? Humanize = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("delta_x")] public double? DeltaXSnake { get; init; }
    [JsonPropertyName("delta_y")] public double? DeltaYSnake { get; init; }
    [JsonPropertyName("duration_ms")] public int? DurationMsSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record TrajectoryRequest(
    string? App = null,
    int? Pid = null,
    JsonElement? Waypoints = null,
    double? IntervalMs = null,
    string? CoordinateSpace = null,
    string? Method = null,
    string? MouseButton = null,
    bool? HoldButton = null,
    bool? SkipSnapshot = null,
    JsonElement? Humanize = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("interval_ms")] public double? IntervalMsSnake { get; init; }
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("mouse_button")] public string? MouseButtonSnake { get; init; }
    [JsonPropertyName("hold_button")] public bool? HoldButtonSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record VisionProbeRequest(
    string? App = null,
    int? Pid = null,
    string? Display = null,
    string? CoordinateSpace = null,
    JsonElement? Points = null,
    JsonElement? Regions = null,
    bool? EnsureFreshAfterFocus = null,
    bool? IncludeCursor = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("ensure_fresh_after_focus")] public bool? EnsureFreshAfterFocusSnake { get; init; }
    [JsonPropertyName("include_cursor")] public bool? IncludeCursorSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record TimeslicesRequest(
    string? App = null,
    int? Pid = null,
    string? Method = null,
    string? CoordinateSpace = null,
    double? SliceMs = null,
    double? TapMs = null,
    double? TotalDeltaX = null,
    double? TotalDeltaY = null,
    string? FocusPolicy = null,
    int? FocusTimeoutMs = null,
    bool? AllowSamePid = null,
    bool? EnsureFreshAfterFocus = null,
    int? HandoffGraceMs = null,
    JsonElement? HandoffReleaseKeys = null,
    bool? SkipSnapshot = null,
    JsonElement? Slices = null,
    JsonElement? Humanize = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("slice_ms")] public double? SliceMsSnake { get; init; }
    [JsonPropertyName("tap_ms")] public double? TapMsSnake { get; init; }
    [JsonPropertyName("total_delta_x")] public double? TotalDeltaXSnake { get; init; }
    [JsonPropertyName("total_delta_y")] public double? TotalDeltaYSnake { get; init; }
    [JsonPropertyName("focus_policy")] public string? FocusPolicySnake { get; init; }
    [JsonPropertyName("focus_timeout_ms")] public int? FocusTimeoutMsSnake { get; init; }
    [JsonPropertyName("allow_same_pid")] public bool? AllowSamePidSnake { get; init; }
    [JsonPropertyName("ensure_fresh_after_focus")] public bool? EnsureFreshAfterFocusSnake { get; init; }
    [JsonPropertyName("handoff_grace_ms")] public int? HandoffGraceMsSnake { get; init; }
    [JsonPropertyName("handoff_release_keys")] public JsonElement? HandoffReleaseKeysSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record VisionWaitRequest(
    string? App = null,
    int? Pid = null,
    string? Display = null,
    string? CoordinateSpace = null,
    JsonElement? Points = null,
    JsonElement? Regions = null,
    int? PollHz = null,
    int? TimeoutMs = null,
    string? MatchMode = null,
    int? ConsecutiveHits = null,
    JsonElement? OnMatch = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("poll_hz")] public int? PollHzSnake { get; init; }
    [JsonPropertyName("timeout_ms")] public int? TimeoutMsSnake { get; init; }
    [JsonPropertyName("match_mode")] public string? MatchModeSnake { get; init; }
    [JsonPropertyName("consecutive_hits")] public int? ConsecutiveHitsSnake { get; init; }
    [JsonPropertyName("on_match")] public JsonElement? OnMatchSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record SharedFrameStartRequest(
    string? App = null,
    int? Pid = null,
    string? Display = null,
    bool? ClientOnly = null,
    double? RegionX = null,
    double? RegionY = null,
    double? RegionWidth = null,
    double? RegionHeight = null,
    int? MaxFps = null,
    bool? OnlyOnChange = null,
    int? OwnerPid = null)
{
    [JsonPropertyName("client_only")] public bool? ClientOnlySnake { get; init; }
    [JsonPropertyName("region_x")] public double? RegionXSnake { get; init; }
    [JsonPropertyName("region_y")] public double? RegionYSnake { get; init; }
    [JsonPropertyName("region_width")] public double? RegionWidthSnake { get; init; }
    [JsonPropertyName("region_height")] public double? RegionHeightSnake { get; init; }
    [JsonPropertyName("max_fps")] public int? MaxFpsSnake { get; init; }
    [JsonPropertyName("only_on_change")] public bool? OnlyOnChangeSnake { get; init; }
    [JsonPropertyName("owner_pid")] public int? OwnerPidSnake { get; init; }
}

public sealed record SecondaryRequest(
    string? App = null,
    int? Pid = null,
    string? ElementIndex = null,
    string Action = "",
    bool? SkipSnapshot = null)
{
    [JsonPropertyName("element_index")] public string? ElementIndexSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record ScrollRequest(
    string? App = null,
    int? Pid = null,
    string Direction = "",
    string? ElementIndex = null,
    double? Pages = null,
    bool? SkipSnapshot = null,
    double? X = null,
    double? Y = null,
    string? CoordinateSpace = null,
    string? ScrollMethod = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("element_index")] public string? ElementIndexSnake { get; init; }
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("scroll_method")] public string? ScrollMethodSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record DragRequest(
    string? App = null,
    int? Pid = null,
    double? FromX = null,
    double? FromY = null,
    double? ToX = null,
    double? ToY = null,
    string? CoordinateSpace = null,
    bool? SkipSnapshot = null,
    int? DurationMs = null,
    string? DragMethod = null,
    JsonElement? Humanize = null,
    int? ImageWidth = null,
    int? ImageHeight = null)
{
    [JsonPropertyName("from_x")] public double? FromXSnake { get; init; }
    [JsonPropertyName("from_y")] public double? FromYSnake { get; init; }
    [JsonPropertyName("to_x")] public double? ToXSnake { get; init; }
    [JsonPropertyName("to_y")] public double? ToYSnake { get; init; }
    [JsonPropertyName("coordinate_space")] public string? CoordinateSpaceSnake { get; init; }
    [JsonPropertyName("duration_ms")] public int? DurationMsSnake { get; init; }
    [JsonPropertyName("drag_method")] public string? DragMethodSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
    [JsonPropertyName("image_width")] public int? ImageWidthSnake { get; init; }
    [JsonPropertyName("image_height")] public int? ImageHeightSnake { get; init; }
}

public sealed record TypeRequest(
    string? App = null,
    int? Pid = null,
    string Text = "",
    string? KeyMethod = null,
    bool? SkipSnapshot = null,
    JsonElement? Humanize = null)
{
    [JsonPropertyName("key_method")] public string? KeyMethodSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record PressKeyRequest(
    string? App = null,
    int? Pid = null,
    string Key = "",
    string? KeyMethod = null,
    bool? SkipSnapshot = null,
    string? KeyState = null,
    string? Action = null,
    int? HoldMs = null,
    int? Repeat = null,
    int? RepeatIntervalMs = null,
    JsonElement? Humanize = null)
{
    [JsonPropertyName("key_method")] public string? KeyMethodSnake { get; init; }
    [JsonPropertyName("key_state")] public string? KeyStateSnake { get; init; }
    [JsonPropertyName("hold_ms")] public int? HoldMsSnake { get; init; }
    [JsonPropertyName("repeat_interval_ms")] public int? RepeatIntervalMsSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record BatchActionsRequest(
    string? App = null,
    int? Pid = null,
    JsonElement? Steps = null,
    bool? StopOnError = null,
    bool? ReleaseOnError = null,
    bool? SkipSnapshot = null,
    JsonElement? Humanize = null)
{
    [JsonPropertyName("stop_on_error")] public bool? StopOnErrorSnake { get; init; }
    [JsonPropertyName("release_on_error")] public bool? ReleaseOnErrorSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record SetValueRequest(
    string? App = null,
    int? Pid = null,
    string? ElementIndex = null,
    string Value = "",
    bool? SkipSnapshot = null)
{
    [JsonPropertyName("element_index")] public string? ElementIndexSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record QueryRequest(
    string? App = null,
    int? Pid = null,
    string? Text = null,
    string? Role = null,
    bool? Exact = null,
    int? Limit = null,
    int? MaxNodes = null,
    int? WindowId = null)
{
    [JsonPropertyName("max_nodes")] public int? MaxNodesSnake { get; init; }
    [JsonPropertyName("window_id")] public int? WindowIdSnake { get; init; }
}

public sealed record SelectTextRequest(
    string? App = null,
    int? Pid = null,
    string? ElementIndex = null,
    string Text = "",
    string? Prefix = null,
    string? Suffix = null,
    string? Selection = null,
    bool? SkipSnapshot = null)
{
    [JsonPropertyName("element_index")] public string? ElementIndexSnake { get; init; }
    [JsonPropertyName("skip_snapshot")] public bool? SkipSnapshotSnake { get; init; }
}

public sealed record ClipboardSetRequest(string? Text = null, string? ImageBase64 = null, bool? Paste = null)
{
    [JsonPropertyName("image_base64")] public string? ImageBase64Snake { get; init; }
}

public sealed record ManageWindowRequest(
    int? Pid = null,
    string Action = "",
    double? X = null,
    double? Y = null,
    double? Width = null,
    double? Height = null,
    bool? EnsureFreshAfterFocus = null,
    string? App = null)
{
    [JsonPropertyName("ensure_fresh_after_focus")] public bool? EnsureFreshAfterFocusSnake { get; init; }
}

public sealed record ProcessLaunchRequest(string Path, string? Args = null, string? WorkingDir = null)
{
    [JsonPropertyName("working_dir")] public string? WorkingDirSnake { get; init; }
}

public sealed record ProcessCloseRequest(string? App = null, int? Pid = null, bool? Force = null, int? TimeoutMs = null)
{
    [JsonPropertyName("timeout_ms")] public int? TimeoutMsSnake { get; init; }
}

public sealed record DaemonStopRequest(string? InstanceId = null)
{
    [JsonPropertyName("instance_id")] public string? InstanceIdSnake { get; init; }
}
