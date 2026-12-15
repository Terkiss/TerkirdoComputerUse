using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TerkirdoComputer.Core;
using TerkirdoComputer.Rest;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Mcp;

public sealed partial class ToolHandlers
{
    private readonly AutomationService _automationService;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public ToolHandlers(AutomationService automationService)
    {
        _automationService = automationService;
    }

    public static List<ToolDefinition> GetToolDefinitions() =>
        UnifiedToolRegistry.GetToolDefinitions();

    public ToolCallResult CallTool(string name, JsonElement args)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (args.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in args.EnumerateObject())
            {
                dict[prop.Name] = JsonElementToObject(prop.Value);
            }
        }
        return CallTool(name, dict);
    }

    public ToolCallResult CallTool(string name, Dictionary<string, object?> args)
    {
        try
        {
            if (!UnifiedToolRegistry.TryGetDescriptor(name, out var descriptor) || descriptor == null)
            {
                return ToolCallResult.TextResult($"unsupportedTool(\"{name}\")", isError: true);
            }

            if (descriptor.ExecutionKind == ExecutionKind.ActionLocked)
            {
                if (string.Equals(descriptor.Name, "release_inputs", StringComparison.OrdinalIgnoreCase))
                {
                    return descriptor.Handler(this, args, CancellationToken.None);
                }

                if (string.Equals(descriptor.Name, "execute_timeslices", StringComparison.OrdinalIgnoreCase))
                {
                    return ActionLock.Execute(() => descriptor.Handler(this, args, CancellationToken.None), timeoutMs: 35_000);
                }

                return ActionLock.Execute(() => descriptor.Handler(this, args, CancellationToken.None));
            }

            return descriptor.Handler(this, args, CancellationToken.None);
        }
        catch (CoordinateTransformException ex)
        {
            return FromProblemDetails(ex.Problem);
        }
        catch (TimesliceValidationException ex)
        {
            return FromValidationException(ex);
        }
        catch (EmergencyStoppedException ex)
        {
            return FromEmergencyStoppedException(ex);
        }
        catch (Exception ex)
        {
            return ToolCallResult.TextResult(ex.Message, isError: true);
        }
    }

    /// <summary>
    /// Dispatches an action when the caller ALREADY holds ActionLock (used by ExecuteBatchLocked,
    /// VisionWaitService on_match reactions, and WebSocketControlHub InputWorkerTask so ActionLock is never re-entered).
    /// </summary>
    internal ToolCallResult ExecuteActionLocked(string name, Dictionary<string, object?> args) =>
        ExecuteActionLocked(name, args, CancellationToken.None);

    internal ToolCallResult ExecuteActionLocked(string name, Dictionary<string, object?> args, CancellationToken cancellationToken)
    {
        try
        {
            if (!UnifiedToolRegistry.TryGetDescriptor(name, out var descriptor) ||
                descriptor == null ||
                descriptor.ExecutionKind != ExecutionKind.ActionLocked)
            {
                return ToolCallResult.TextResult($"unsupportedLockedAction(\"{name}\")", isError: true);
            }

            return descriptor.Handler(this, args, cancellationToken);
        }
        catch (CoordinateTransformException ex)
        {
            return FromProblemDetails(ex.Problem);
        }
        catch (TimesliceValidationException ex)
        {
            return FromValidationException(ex);
        }
        catch (EmergencyStoppedException ex)
        {
            return FromEmergencyStoppedException(ex);
        }
        catch (Exception ex)
        {
            return ToolCallResult.TextResult(ex.Message, isError: true);
        }
    }

    internal static ToolCallResult FromProblemDetails(ProblemDetails problem) =>
        new()
        {
            Content = [new ContentItem { Type = "text", Text = problem.Detail ?? problem.Title }],
            IsError = true,
            Problem = problem,
            HttpStatusCode = problem.Status
        };

    private static ToolCallResult FromValidationException(TimesliceValidationException ex)
    {
        var problem = ex.ToProblemDetails();
        return new ToolCallResult
        {
            Content = [new ContentItem { Type = "text", Text = ex.Message }],
            IsError = true,
            Problem = problem,
            HttpStatusCode = problem.Status
        };
    }

    private static ToolCallResult FromEmergencyStoppedException(EmergencyStoppedException ex)
    {
        var payload = new TimesliceBatchResult
        {
            Ok = false,
            Status = "emergency_stopped",
            HandoffState = "released",
            RetainedInputs = [],
            Warnings = [],
            Error = ex.Message
        };
        return new ToolCallResult
        {
            Content = [new ContentItem { Type = "text", Text = JsonSerializer.Serialize(payload, JsonOptions) }],
            IsError = true,
            TimesliceResult = payload,
            HttpStatusCode = 409
        };
    }

    private static (int? Pid, string? Error) GetOptionalStrictPid(Dictionary<string, object?> args)
    {
        if (!args.TryGetValue("pid", out var val) || val == null)
        {
            return (null, null);
        }

        if (val is int i)
        {
            return i > 0 ? (i, null) : (null, "Invalid pid: must be a positive integer.");
        }
        if (val is long l)
        {
            return (l > 0 && l <= int.MaxValue) ? ((int)l, null) : (null, "Invalid pid: must be a positive integer.");
        }
        if (int.TryParse(val.ToString()?.Trim(), out int parsed) && parsed > 0)
        {
            return (parsed, null);
        }

        return (null, "Invalid pid: must be a positive integer.");
    }

    private static bool TryResolveAppOrPid(
        Dictionary<string, object?> args,
        out string? app,
        out int? pid,
        out string targetLabel,
        out string? error)
    {
        app = GetOptionalString(args, "app");
        (pid, error) = GetOptionalStrictPid(args);
        if (error != null)
        {
            targetLabel = "";
            return false;
        }

        if (string.IsNullOrWhiteSpace(app) && !pid.HasValue)
        {
            targetLabel = "";
            error = "Missing required argument: app";
            return false;
        }

        targetLabel = !string.IsNullOrWhiteSpace(app) ? app! : $"pid:{pid!.Value}";
        return true;
    }

    private static string? GetOptionalStringAlias(
        Dictionary<string, object?> args,
        string snakeKey,
        string camelKey,
        bool trim = true)
    {
        string? snakeVal = GetOptionalString(args, snakeKey, trim);
        string? camelVal = GetOptionalString(args, camelKey, trim);
        return CoordinateTransform.ResolveStringAlias(snakeVal, camelVal, snakeKey, camelKey);
    }

    private static bool? GetOptionalBoolAlias(
        Dictionary<string, object?> args,
        string snakeKey,
        string camelKey)
    {
        bool? snakeVal = ParseOptionalStrictBool(args, snakeKey);
        bool? camelVal = ParseOptionalStrictBool(args, camelKey);
        return CoordinateTransform.ResolveAlias(snakeVal, camelVal, snakeKey, camelKey);
    }

    private static bool? ParseOptionalStrictBool(Dictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null)
        {
            return null;
        }

        if (val is bool b)
        {
            return b;
        }

        if (bool.TryParse(val.ToString()?.Trim(), out bool parsed))
        {
            return parsed;
        }

        throw new CoordinateTransformException(
            ProblemDetails.InvalidArguments($"{key} must be a boolean."));
    }

    private static int? GetOptionalPositiveIntAlias(
        Dictionary<string, object?> args,
        string snakeKey,
        string camelKey)
    {
        int? snakeVal = ParseOptionalStrictPositiveInt(args, snakeKey);
        int? camelVal = ParseOptionalStrictPositiveInt(args, camelKey);
        return CoordinateTransform.ResolveAlias(snakeVal, camelVal, snakeKey, camelKey);
    }

    private static int? ParseOptionalStrictPositiveInt(Dictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null)
        {
            return null;
        }

        if (val is int i)
        {
            if (i > 0) return i;
        }
        else if (val is long l)
        {
            if (l > 0 && l <= int.MaxValue) return (int)l;
        }
        else if (val is double d)
        {
            if (double.IsFinite(d) && Math.Abs(d - Math.Round(d)) < 1e-9 && d >= 1 && d <= int.MaxValue)
            {
                return (int)Math.Round(d);
            }
        }
        else if (int.TryParse(val.ToString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
        {
            return parsed;
        }

        throw new CoordinateTransformException(
            ProblemDetails.CoordinateOutOfRange(
                $"{key} must be a positive integer.",
                hint: $"Provide a positive integer for '{key}'."));
    }

    private static string? GetOptionalCoordinateSpace(Dictionary<string, object?> args) =>
        GetOptionalStringAlias(args, "coordinate_space", "coordinateSpace");

    private static bool? GetOptionalIncludeCursor(Dictionary<string, object?> args) =>
        GetOptionalBoolAlias(args, "include_cursor", "includeCursor");

    private static bool? GetOptionalDrawCursor(Dictionary<string, object?> args) =>
        GetOptionalBoolAlias(args, "draw_cursor", "drawCursor");

    private static string? GetOptionalCaptureBackend(Dictionary<string, object?> args) =>
        GetOptionalStringAlias(args, "capture_backend", "captureBackend");

    private static (int? ImageWidth, int? ImageHeight) GetOptionalImageGeometry(Dictionary<string, object?> args)
    {
        int? imageWidth = GetOptionalPositiveIntAlias(args, "image_width", "imageWidth");
        int? imageHeight = GetOptionalPositiveIntAlias(args, "image_height", "imageHeight");
        return (imageWidth, imageHeight);
    }

    private static bool IsSkipSnapshot(Dictionary<string, object?> args, bool defaultValue = false) =>
        GetOptionalBool(args, "skip_snapshot") ?? GetOptionalBool(args, "skipSnapshot") ?? defaultValue;

    private ToolCallResult FinalizeAction(string? app, int? pid, string targetLabel, bool skipSnapshot, string actionName, bool preserveClientOnly = false)
    {
        if (skipSnapshot)
        {
            return ToolCallResult.TextResult(
                JsonSerializer.Serialize(new { ok = true, app = targetLabel, pid, action = actionName, snapshotSkipped = true }, JsonOptions),
                isError: false);
        }

        PrecisionTimer.WaitMs(12);
        var refreshed = _automationService.BuildSnapshot(app, clientOnly: preserveClientOnly, pid: pid);
        return refreshed.ToToolCallResult();
    }

    private static IntPtr GetProcessHwnd(Process process)
    {
        IntPtr target = WindowManager.GetTargetHwnd(process);
        return target != IntPtr.Zero ? target : process.MainWindowHandle;
    }

    private static bool TryNormalizeObjectList(
        object raw,
        string fieldName,
        out List<Dictionary<string, object?>> list,
        out string? error)
    {
        list = [];
        error = null;

        if (raw is string jsonStr)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonStr);
                raw = JsonElementToObject(doc.RootElement) ?? list;
            }
            catch (Exception ex)
            {
                error = $"Invalid JSON in {fieldName}: {ex.Message}";
                return false;
            }
        }
        else if (raw is JsonElement je)
        {
            raw = JsonElementToObject(je) ?? list;
        }

        if (raw is not IEnumerable<object?> enumerable)
        {
            error = $"{fieldName} must be an array of objects";
            return false;
        }

        foreach (var item in enumerable)
        {
            object? cur = item is JsonElement elem ? JsonElementToObject(elem) : item;
            if (cur is Dictionary<string, object?> dict)
            {
                list.Add(new Dictionary<string, object?>(dict, StringComparer.OrdinalIgnoreCase));
            }
            else
            {
                error = $"Each element in {fieldName} must be an object";
                return false;
            }
        }

        return true;
    }

    private static bool TryConvertToDouble(object? val, out double result)
    {
        result = 0;
        if (val == null) return false;
        if (val is double d) { result = d; return true; }
        if (val is float f) { result = f; return true; }
        if (val is int i) { result = i; return true; }
        if (val is long l) { result = l; return true; }
        return double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static string? GetRequiredString(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val) && val != null)
        {
            return val.ToString()?.Trim();
        }
        return null;
    }

    private static string? GetOptionalString(Dictionary<string, object?> args, string key, bool trim = true)
    {
        if (args.TryGetValue(key, out var val) && val != null)
        {
            string s = val is JsonElement je && je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : val.ToString() ?? "";
            return trim ? s.Trim() : s;
        }
        return null;
    }

    private static string? GetOptionalElementIndex(Dictionary<string, object?> args)
    {
        if (args.TryGetValue("element_index", out var val) && val != null)
        {
            return val.ToString()?.Trim();
        }
        if (args.TryGetValue("elementIndex", out var camelVal) && camelVal != null)
        {
            return camelVal.ToString()?.Trim();
        }
        return null;
    }

    private static double? GetOptionalDouble(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val) && val != null)
        {
            if (val is double d) return d;
            if (val is float f) return f;
            if (val is int i) return i;
            if (val is long l) return l;
            if (double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)) return parsed;
        }
        return null;
    }

    private static (int? Value, string? Error) GetOptionalPositiveInt(Dictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null)
        {
            return (null, null);
        }

        if (int.TryParse(val.ToString(), out int i) && i > 0)
        {
            return (i, null);
        }
        return (null, $"{key} must be a positive integer");
    }

    private static bool? GetOptionalBool(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val) && val != null)
        {
            if (val is bool b) return b;
            if (bool.TryParse(val.ToString(), out bool parsed)) return parsed;
        }
        return null;
    }

    private static int? GetOptionalInt(Dictionary<string, object?> args, string key)
    {
        if (args.TryGetValue(key, out var val) && val != null)
        {
            if (val is int i) return i;
            if (val is long l) return (int)l;
            if (val is double d) return (int)d;
            if (int.TryParse(val.ToString(), out int parsed)) return parsed;
        }
        return null;
    }

    private static (int? Value, string? Error) GetOptionalTextLimit(Dictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null)
        {
            return (null, null);
        }

        string str = val.ToString()?.Trim() ?? "";
        if (string.Equals(str, "max", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        if (int.TryParse(str, out int limit) && limit > 0)
        {
            return (limit, null);
        }

        return (null, $"{key} must be a positive integer or max");
    }

    internal static object? JsonElementToObject(JsonElement elem) =>
        elem.ValueKind switch
        {
            JsonValueKind.String => elem.GetString(),
            JsonValueKind.Number => elem.TryGetInt64(out long l) ? (object)l : elem.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => elem.EnumerateArray().Select(JsonElementToObject).ToList(),
            JsonValueKind.Object => elem.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToObject(p.Value), StringComparer.OrdinalIgnoreCase),
            _ => elem.ToString()
        };
}
