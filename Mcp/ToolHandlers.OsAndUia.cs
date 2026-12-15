using System.Text.Json;
using TerkirdoComputer.Core;
using TerkirdoComputer.Rest;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Mcp;

public sealed partial class ToolHandlers
{
    internal ToolCallResult Query(Dictionary<string, object?> args)
    {
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out _, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? text = GetOptionalString(args, "text");
        string? role = GetOptionalString(args, "role");
        bool exact = GetOptionalBool(args, "exact") ?? false;

        var (limit, limitErr) = GetOptionalPositiveInt(args, "limit");
        if (limitErr != null) return ToolCallResult.TextResult(limitErr, isError: true);
        int effectiveLimit = limit ?? 20;
        if (effectiveLimit < 1 || effectiveLimit > 100)
        {
            return ToolCallResult.TextResult("limit must be between 1 and 100", isError: true);
        }

        var (maxNodes, mnErr) = GetOptionalPositiveInt(args, "max_nodes");
        if (mnErr != null) return ToolCallResult.TextResult(mnErr, isError: true);
        int effectiveMaxNodes = maxNodes ?? 500;
        if (effectiveMaxNodes < 1 || effectiveMaxNodes > 5000)
        {
            return ToolCallResult.TextResult("max_nodes must be between 1 and 5000", isError: true);
        }

        var (windowId, widErr) = GetOptionalPositiveInt(args, "window_id");
        if (widErr != null) return ToolCallResult.TextResult(widErr, isError: true);

        var result = _automationService.Query(
            app,
            text,
            role,
            exact,
            effectiveLimit,
            effectiveMaxNodes,
            windowId,
            pid);

        return result.ToToolCallResult();
    }

    internal ToolCallResult PerformSecondaryActionLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("perform_secondary_action");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? elementIndexStr = GetRequiredString(args, "element_index");
        if (string.IsNullOrEmpty(elementIndexStr)) return ToolCallResult.TextResult("Missing required argument: element_index", isError: true);

        string? action = GetRequiredString(args, "action");
        if (string.IsNullOrEmpty(action)) return ToolCallResult.TextResult("Missing required argument: action", isError: true);

        _ = _automationService.ResolveApp(app, pid);

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);

        if (!int.TryParse(elementIndexStr, out int idx))
        {
            if (currentSnapshot == null)
            {
                return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
            }
            return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
        }

        var uiaElement = _automationService.GetElementFromSnapshot(app, idx, pid);
        if (uiaElement == null)
        {
            if (currentSnapshot == null)
            {
                return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
            }
            return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
        }

        _ = ActiveInputTracker.CancelAndDrainPendingHandoff();
        InputInjector.PerformSecondaryAction(uiaElement, action, idx);
        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "perform_secondary_action", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult SetValueLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("set_value");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? elementIndexStr = GetRequiredString(args, "element_index");
        if (string.IsNullOrEmpty(elementIndexStr)) return ToolCallResult.TextResult("Missing required argument: element_index", isError: true);

        string? value = GetOptionalString(args, "value", trim: false);
        if (value == null) return ToolCallResult.TextResult("Missing required argument: value", isError: true);

        _ = _automationService.ResolveApp(app, pid);

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);

        if (!int.TryParse(elementIndexStr, out int idx))
        {
            if (currentSnapshot == null)
            {
                return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
            }
            return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
        }

        var uiaElement = _automationService.GetElementFromSnapshot(app, idx, pid);
        if (uiaElement == null && currentSnapshot == null)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        _ = ActiveInputTracker.CancelAndDrainPendingHandoff();
        InputInjector.SetValue(uiaElement, value, idx);

        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "set_value", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult SelectTextLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("select_text");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? elementIndexStr = GetRequiredString(args, "element_index");
        if (string.IsNullOrEmpty(elementIndexStr)) return ToolCallResult.TextResult("Missing required argument: element_index", isError: true);

        string? text = GetOptionalString(args, "text", trim: false);
        if (string.IsNullOrEmpty(text)) return ToolCallResult.TextResult("select_text requires a non-empty text string", isError: true);

        string? prefix = GetOptionalString(args, "prefix", trim: false);
        string? suffix = GetOptionalString(args, "suffix", trim: false);
        string? selectionMode = GetOptionalString(args, "selection");

        var process = _automationService.ResolveApp(app, pid);

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);

        if (!int.TryParse(elementIndexStr, out int idx))
        {
            if (currentSnapshot == null)
            {
                return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
            }
            return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
        }

        var record = _automationService.GetElementRecordFromSnapshot(app, idx, pid);
        var uiaElement = _automationService.GetElementFromSnapshot(app, idx, pid);
        if (record == null && uiaElement == null)
        {
            if (currentSnapshot == null)
            {
                return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
            }
            return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
        }

        IntPtr hwnd = GetProcessHwnd(process);

        _ = ActiveInputTracker.CancelAndDrainPendingHandoff();
        InputInjector.SelectText(uiaElement, hwnd, record, text, prefix, suffix, selectionMode, idx);
        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "select_text", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult GetClipboard(Dictionary<string, object?> args)
    {
        string format = GetOptionalString(args, "format") ?? "text";
        var data = ClipboardService.GetClipboard(format);
        string json = JsonSerializer.Serialize(data, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal ToolCallResult SetClipboardLocked(Dictionary<string, object?> args)
    {
        string? text = GetOptionalString(args, "text", trim: false);
        string? imageBase64 = GetOptionalString(args, "image_base64") ?? GetOptionalString(args, "imageBase64");
        bool paste = GetOptionalBool(args, "paste") ?? false;
        if (paste)
        {
            PanicBrake.EnsureArmedOnActionEntry("set_clipboard");
            PanicBrake.EnsureNotReservedPanicChord([PanicBrake.VK_CONTROL, 0x56]);
            _ = ActiveInputTracker.CancelAndDrainPendingHandoff();
        }

        var result = ClipboardService.SetClipboard(text, imageBase64, paste);
        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal ToolCallResult ManageWindowLocked(Dictionary<string, object?> args)
    {
        string? app = GetOptionalString(args, "app");
        string? action = GetRequiredString(args, "action");
        if (string.IsNullOrEmpty(action))
        {
            return ToolCallResult.TextResult("Missing required argument: action", isError: true);
        }

        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        double? x = GetOptionalDouble(args, "x");
        double? y = GetOptionalDouble(args, "y");
        double? width = GetOptionalDouble(args, "width");
        double? height = GetOptionalDouble(args, "height");
        bool ensureFreshAfterFocus = GetOptionalBool(args, "ensure_fresh_after_focus") ?? GetOptionalBool(args, "ensureFreshAfterFocus") ?? false;

        var result = WindowManager.ManageWindow(app, pid, action, x, y, width, height, ensureFreshAfterFocus: ensureFreshAfterFocus);
        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal ToolCallResult LaunchApp(Dictionary<string, object?> args)
    {
        string? path = GetRequiredString(args, "path");
        if (string.IsNullOrEmpty(path))
        {
            return ToolCallResult.TextResult("Missing required argument: path", isError: true);
        }

        string? launchArgs = GetOptionalString(args, "args");
        string? workingDir = GetOptionalString(args, "working_dir") ?? GetOptionalString(args, "workingDir");

        var result = ProcessManager.LaunchApp(path, launchArgs, workingDir);
        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    internal ToolCallResult CloseApp(Dictionary<string, object?> args)
    {
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }
        bool force = GetOptionalBool(args, "force") ?? false;
        int timeoutMs = GetOptionalInt(args, "timeout_ms") ?? GetOptionalInt(args, "timeoutMs") ?? 3000;

        var result = ProcessManager.CloseApp(app, pid, force, timeoutMs);
        string json = JsonSerializer.Serialize(result, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }
}
