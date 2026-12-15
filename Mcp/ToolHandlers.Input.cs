using System.Diagnostics;
using System.Text.Json;
using TerkirdoComputer.Core;
using TerkirdoComputer.Rest;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Mcp;

public sealed partial class ToolHandlers
{
    internal ToolCallResult ClickLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("click");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(args.TryGetValue("humanize", out var rawHum) ? rawHum : null);

        string? elementIndexStr = GetOptionalElementIndex(args);
        double? x = GetOptionalDouble(args, "x");
        double? y = GetOptionalDouble(args, "y");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);
        string buttonState = GetOptionalString(args, "button_state") ?? GetOptionalString(args, "buttonState") ?? "click";
        string normButtonState = InputInjector.NormalizeButtonState(buttonState);
        int? holdMs = GetOptionalInt(args, "hold_ms") ?? GetOptionalInt(args, "holdMs");

        if (normButtonState != "up" && string.IsNullOrEmpty(elementIndexStr) && (!x.HasValue || !y.HasValue))
        {
            return ToolCallResult.TextResult("click requires either element_index or x/y", isError: true);
        }

        string clickMethod = GetOptionalString(args, "click_method") ?? GetOptionalString(args, "clickMethod") ?? "auto";
        clickMethod = clickMethod.Trim().ToLowerInvariant();

        if (clickMethod == "accessibility" && string.IsNullOrEmpty(elementIndexStr))
        {
            return ToolCallResult.TextResult("click_method 'accessibility' requires element_index", isError: true);
        }

        if (clickMethod == "sky_click")
        {
            return ToolCallResult.TextResult("click_method 'sky_click' is not supported on Windows", isError: true);
        }

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
        string normSpace = CoordinateTransform.ParseCoordinateSpace(
            coordinateSpace,
            defaultSpace: currentSnapshot?.ClientOnly == true ? "client" : "window");

        Process? resolvedStrictProcess = null;
        if (pid.HasValue || WindowManager.TryParseStrictPidPrefix(app, out _))
        {
            resolvedStrictProcess = _automationService.ResolveApp(app, pid);
        }

        ElementRecord? elementRecord = null;
        FlaUI.Core.AutomationElements.AutomationElement? uiaElement = null;

        if (!string.IsNullOrEmpty(elementIndexStr))
        {
            if (!int.TryParse(elementIndexStr, out int idx))
            {
                return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
            }
            elementRecord = _automationService.GetElementRecordFromSnapshot(app, idx, pid);
            if (elementRecord == null)
            {
                if (currentSnapshot == null)
                {
                    return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
                }
                return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
            }
            uiaElement = _automationService.GetElementFromSnapshot(app, idx, pid);
        }
        else if (currentSnapshot == null && !skipSnapshot)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        int clickCount = (int)(GetOptionalDouble(args, "click_count") ?? GetOptionalDouble(args, "clickCount") ?? 1.0);
        string mouseButton = GetOptionalString(args, "mouse_button") ?? GetOptionalString(args, "mouseButton") ?? "left";

        var process = resolvedStrictProcess ?? _automationService.ResolveApp(app, pid);
        IntPtr hwnd = GetProcessHwnd(process);

        Frame? windowBounds = currentSnapshot?.WindowBounds;
        if (windowBounds == null && NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            windowBounds = new Frame
            {
                X = rect.Left,
                Y = rect.Top,
                Width = Math.Max(0, rect.Right - rect.Left),
                Height = Math.Max(0, rect.Bottom - rect.Top)
            };
        }

        InputInjector.Click(
            hwnd,
            windowBounds,
            elementRecord,
            x,
            y,
            clickCount,
            mouseButton,
            clickMethod,
            uiaElement,
            normButtonState,
            holdMs,
            coordOriginX: null,
            coordOriginY: null,
            humanize: humanize,
            coordinateSpace: normSpace,
            snapshotClientOnly: currentSnapshot?.ClientOnly == true,
            explicitImageWidth: explicitImageWidth,
            explicitImageHeight: explicitImageHeight,
            targetPid: process.Id);

        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "click", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult MoveMouseLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("move_mouse");
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(args.TryGetValue("humanize", out var rawHum) ? rawHum : null);

        double? x = GetOptionalDouble(args, "x");
        double? y = GetOptionalDouble(args, "y");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);
        double? deltaX = GetOptionalDouble(args, "delta_x") ?? GetOptionalDouble(args, "deltaX");
        double? deltaY = GetOptionalDouble(args, "delta_y") ?? GetOptionalDouble(args, "deltaY");
        int steps = GetOptionalInt(args, "steps") ?? 1;
        int durationMs = GetOptionalInt(args, "duration_ms") ?? GetOptionalInt(args, "durationMs") ?? 0;
        string? method = GetOptionalString(args, "method");
        bool skipSnapshot = IsSkipSnapshot(args, defaultValue: true);

        // Validate parameters before ResolveApp so invalid arguments always fail with 400 Bad Request
        if (steps < 1 || steps > 240)
        {
            return ToolCallResult.TextResult("steps must be between 1 and 240.", isError: true);
        }
        if (durationMs < 0 || durationMs > 5000)
        {
            return ToolCallResult.TextResult("duration_ms must be between 0 and 5000.", isError: true);
        }
        bool hasRelative = deltaX.HasValue || deltaY.HasValue;
        bool hasAbsolute = x.HasValue || y.HasValue;
        if (!hasRelative && !hasAbsolute)
        {
            return ToolCallResult.TextResult("move_mouse requires either (x and y) coordinates or (delta_x / delta_y) relative motion.", isError: true);
        }
        if (hasAbsolute && (!x.HasValue || !y.HasValue))
        {
            return ToolCallResult.TextResult("move_mouse absolute movement requires both x and y coordinates.", isError: true);
        }
        if (!string.IsNullOrWhiteSpace(method))
        {
            string m = method.Trim().ToLowerInvariant();
            if (m is not ("hardware" or "global" or "auto" or "stealth" or "app_post"))
            {
                return ToolCallResult.TextResult($"Invalid move_mouse method '{method}'. Valid options are: hardware, global, auto, stealth, app_post.", isError: true);
            }
            if (hasRelative && m == "app_post")
            {
                return ToolCallResult.TextResult("Relative delta_x/delta_y 3D camera movement requires hardware, global, auto, or stealth method (not app_post).", isError: true);
            }
        }
        if (!string.IsNullOrWhiteSpace(coordinateSpace))
        {
            _ = CoordinateTransform.ParseCoordinateSpace(coordinateSpace, "window");
        }

        bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
        IntPtr hwnd = IntPtr.Zero;
        int resolvedPid = pid ?? 0;
        Frame? windowBounds = null;
        AppSnapshot? currentSnapshot = null;

        if (hasTargetApp)
        {
            var process = _automationService.ResolveApp(app, pid);
            hwnd = GetProcessHwnd(process);
            resolvedPid = process.Id;
            currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
            windowBounds = currentSnapshot?.WindowBounds;
            if (windowBounds == null && NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                windowBounds = new Frame(
                    rect.Left,
                    rect.Top,
                    Math.Max(0, rect.Right - rect.Left),
                    Math.Max(0, rect.Bottom - rect.Top));
            }
        }
        else if (string.Equals(method?.Trim(), "app_post", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCallResult.TextResult("move_mouse with method 'app_post' requires 'app' or 'pid'", isError: true);
        }

        string normSpace = CoordinateTransform.ParseCoordinateSpace(
            coordinateSpace,
            defaultSpace: hasTargetApp
                ? (currentSnapshot?.ClientOnly == true ? "client" : "window")
                : "screen");

        if (!hasTargetApp && normSpace is "window" or "client")
        {
            return ToolCallResult.TextResult($"coordinate_space '{normSpace}' requires a target application ('app' or 'pid').", isError: true);
        }

        InputInjector.MoveMouse(
            hwnd,
            windowBounds,
            x,
            y,
            deltaX,
            deltaY,
            steps,
            durationMs,
            method,
            coordOriginX: null,
            coordOriginY: null,
            humanize: humanize,
            coordinateSpace: normSpace,
            snapshotClientOnly: currentSnapshot?.ClientOnly == true,
            explicitImageWidth: explicitImageWidth,
            explicitImageHeight: explicitImageHeight,
            targetPid: resolvedPid);

        string? targetLabel = !string.IsNullOrWhiteSpace(app) ? app : (pid.HasValue ? $"pid:{pid.Value}" : null);
        if (!skipSnapshot && hasTargetApp)
        {
            return FinalizeAction(app, pid, targetLabel!, false, "move_mouse", currentSnapshot?.ClientOnly == true);
        }

        return ToolCallResult.TextResult(
            JsonSerializer.Serialize(new
            {
                ok = true,
                app = targetLabel,
                pid,
                action = "move_mouse",
                coordinateSpace = normSpace,
                steps,
                humanize = HumanizedPhysics.ToCanonicalName(humanize),
                snapshotSkipped = true
            }, JsonOptions),
            isError: false);
    }

    internal ToolCallResult ScrollLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("scroll");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? direction = GetRequiredString(args, "direction");
        if (string.IsNullOrEmpty(direction)) return ToolCallResult.TextResult("Missing required argument: direction", isError: true);

        string normDir = direction.Trim().ToLowerInvariant();
        if (normDir is not ("up" or "down" or "left" or "right"))
        {
            return ToolCallResult.TextResult($"Invalid scroll direction: {direction}", isError: true);
        }

        double pages = GetOptionalDouble(args, "pages") ?? 1.0;
        if (pages <= 0 || !double.IsFinite(pages))
        {
            return ToolCallResult.TextResult("pages must be > 0", isError: true);
        }

        string scrollMethod = GetOptionalString(args, "scroll_method") ?? GetOptionalString(args, "scrollMethod") ?? "auto";
        scrollMethod = scrollMethod.Trim().ToLowerInvariant();
        if (scrollMethod is not ("auto" or "app_post" or "stealth" or "global" or "hardware"))
        {
            return ToolCallResult.TextResult($"Invalid scroll_method '{scrollMethod}'. Valid options are: auto, app_post, stealth, global, hardware.", isError: true);
        }

        string? elementIndexStr = GetOptionalElementIndex(args);
        double? x = GetOptionalDouble(args, "x");
        double? y = GetOptionalDouble(args, "y");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);

        if (string.IsNullOrEmpty(elementIndexStr) && (!x.HasValue || !y.HasValue))
        {
            return ToolCallResult.TextResult("scroll requires either element_index or x/y coordinates", isError: true);
        }

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
        string normSpace = CoordinateTransform.ParseCoordinateSpace(
            coordinateSpace,
            defaultSpace: currentSnapshot?.ClientOnly == true ? "client" : "window");

        var process = _automationService.ResolveApp(app, pid);

        ElementRecord? record = null;
        FlaUI.Core.AutomationElements.AutomationElement? uiaElement = null;

        if (!string.IsNullOrEmpty(elementIndexStr))
        {
            if (!int.TryParse(elementIndexStr, out int idx))
            {
                if (currentSnapshot == null)
                {
                    return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
                }
                return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
            }

            record = _automationService.GetElementRecordFromSnapshot(app, idx, pid);
            if (record == null)
            {
                if (currentSnapshot == null)
                {
                    return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
                }
                return ToolCallResult.TextResult($"unknown element_index \"{elementIndexStr}\"", isError: true);
            }

            uiaElement = _automationService.GetElementFromSnapshot(app, idx, pid);
        }
        else if (currentSnapshot == null && !skipSnapshot)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        bool handled = false;
        if (scrollMethod == "auto" && uiaElement != null)
        {
            handled = InputInjector.InvokeScroll(uiaElement, normDir, pages);
        }

        if (!handled)
        {
            IntPtr hwnd = GetProcessHwnd(process);
            Frame? windowBounds = currentSnapshot?.WindowBounds;
            if (windowBounds == null && NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                windowBounds = new Frame(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
            }

            NativeMethods.POINT? screenPoint = null;
            if (record?.Frame != null && windowBounds != null)
            {
                screenPoint = InputInjector.GetScreenPoint(record.Frame, windowBounds);
            }
            else if (x.HasValue && y.HasValue)
            {
                var resolved = InputInjector.ResolvePointToScreen(
                    x.Value,
                    y.Value,
                    normSpace,
                    hwnd,
                    process.Id,
                    windowBounds,
                    currentSnapshot?.ClientOnly == true,
                    explicitImageWidth,
                    explicitImageHeight);
                screenPoint = new NativeMethods.POINT
                {
                    X = resolved.ScreenX,
                    Y = resolved.ScreenY
                };
            }

            if (screenPoint != null)
            {
                if (scrollMethod is "hardware" or "global")
                {
                    InputInjector.SendHardwareScroll(hwnd, screenPoint.Value.X, screenPoint.Value.Y, normDir, pages, stealth: false);
                }
                else if (scrollMethod == "stealth")
                {
                    InputInjector.SendHardwareScroll(hwnd, screenPoint.Value.X, screenPoint.Value.Y, normDir, pages, stealth: true);
                }
                else
                {
                    InputInjector.SendScroll(hwnd, screenPoint.Value.X, screenPoint.Value.Y, normDir, pages);
                }
            }
        }

        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "scroll", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult DragLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("drag");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(args.TryGetValue("humanize", out var rawHum) ? rawHum : null);

        double? fromX = GetOptionalDouble(args, "from_x") ?? GetOptionalDouble(args, "fromX");
        double? fromY = GetOptionalDouble(args, "from_y") ?? GetOptionalDouble(args, "fromY");
        double? toX = GetOptionalDouble(args, "to_x") ?? GetOptionalDouble(args, "toX");
        double? toY = GetOptionalDouble(args, "to_y") ?? GetOptionalDouble(args, "toY");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);

        if (!fromX.HasValue) return ToolCallResult.TextResult("Missing required argument: from_x", isError: true);
        if (!fromY.HasValue) return ToolCallResult.TextResult("Missing required argument: from_y", isError: true);
        if (!toX.HasValue) return ToolCallResult.TextResult("Missing required argument: to_x", isError: true);
        if (!toY.HasValue) return ToolCallResult.TextResult("Missing required argument: to_y", isError: true);

        int durationMs = GetOptionalInt(args, "duration_ms") ?? GetOptionalInt(args, "durationMs") ?? 80;
        if (durationMs < 0 || durationMs > 10_000)
        {
            return ToolCallResult.TextResult("duration_ms must be between 0 and 10000", isError: true);
        }

        string dragMethod = GetOptionalString(args, "drag_method") ?? GetOptionalString(args, "dragMethod") ?? "auto";
        dragMethod = dragMethod.Trim().ToLowerInvariant();
        if (dragMethod is not ("auto" or "app_post" or "stealth" or "global" or "hardware"))
        {
            return ToolCallResult.TextResult($"Invalid drag_method '{dragMethod}'. Valid options are: auto, app_post, stealth, global, hardware.", isError: true);
        }

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
        string normSpace = CoordinateTransform.ParseCoordinateSpace(
            coordinateSpace,
            defaultSpace: currentSnapshot?.ClientOnly == true ? "client" : "window");

        if (currentSnapshot == null && !skipSnapshot)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        var process = _automationService.ResolveApp(app, pid);
        IntPtr hwnd = GetProcessHwnd(process);
        Frame? windowBounds = currentSnapshot?.WindowBounds;
        if (windowBounds == null && NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            windowBounds = new Frame(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top));
        }

        var resolvedFrom = InputInjector.ResolvePointToScreen(
            fromX.Value,
            fromY.Value,
            normSpace,
            hwnd,
            process.Id,
            windowBounds,
            currentSnapshot?.ClientOnly == true,
            explicitImageWidth,
            explicitImageHeight);
        var resolvedTo = InputInjector.ResolvePointToScreen(
            toX.Value,
            toY.Value,
            normSpace,
            hwnd,
            process.Id,
            windowBounds,
            currentSnapshot?.ClientOnly == true,
            explicitImageWidth,
            explicitImageHeight);

        if (dragMethod is "hardware" or "global")
        {
            InputInjector.SendHardwareDrag(hwnd, resolvedFrom.ScreenX, resolvedFrom.ScreenY, resolvedTo.ScreenX, resolvedTo.ScreenY, durationMs, stealth: false, humanize: humanize);
        }
        else if (dragMethod == "stealth")
        {
            InputInjector.SendHardwareDrag(hwnd, resolvedFrom.ScreenX, resolvedFrom.ScreenY, resolvedTo.ScreenX, resolvedTo.ScreenY, durationMs, stealth: true, humanize: humanize);
        }
        else
        {
            InputInjector.SendDrag(hwnd, resolvedFrom.ScreenX, resolvedFrom.ScreenY, resolvedTo.ScreenX, resolvedTo.ScreenY, durationMs, humanize: humanize);
        }

        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "drag", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult TypeTextLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("type_text");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? text = GetOptionalString(args, "text", trim: false);
        if (string.IsNullOrEmpty(text)) return ToolCallResult.TextResult("Missing required argument: text", isError: true);

        string? keyMethod = GetOptionalString(args, "key_method") ?? GetOptionalString(args, "keyMethod");
        InputInjector.ValidateKeyMethod(keyMethod);
        string normMethod = string.IsNullOrWhiteSpace(keyMethod) ? "auto" : keyMethod.Trim().ToLowerInvariant();
        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(args.TryGetValue("humanize", out var rawHum) ? rawHum : null);

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
        if (currentSnapshot == null && !skipSnapshot)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        var process = _automationService.ResolveApp(app, pid);
        IntPtr hwnd = GetProcessHwnd(process);

        if (normMethod is "global" or "hardware")
        {
            InputInjector.SendText(hwnd, text, humanize);
        }
        else if (normMethod == "stealth")
        {
            InputInjector.SendTextStealth(hwnd, text, humanize);
        }
        else if (normMethod == "app_post")
        {
            InputInjector.SendTextBackground(hwnd, text, humanize);
        }
        else
        {
            if (humanize != HumanizeProfile.None || !_automationService.InvokeTypeText(process, text))
            {
                InputInjector.SendTextBackground(hwnd, text, humanize);
            }
        }

        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "type_text", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult PressKeyLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("press_key");
        if (!TryResolveAppOrPid(args, out string? app, out int? pid, out string targetLabel, out string? targetErr))
        {
            return ToolCallResult.TextResult(targetErr!, isError: true);
        }

        string? key = GetRequiredString(args, "key");
        if (string.IsNullOrEmpty(key)) return ToolCallResult.TextResult("Missing required argument: key", isError: true);

        string? keyMethod = GetOptionalString(args, "key_method") ?? GetOptionalString(args, "keyMethod");
        InputInjector.ValidateKeyMethod(keyMethod);
        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(args.TryGetValue("humanize", out var rawHum) ? rawHum : null);

        string? keyState = GetOptionalString(args, "key_state")
                           ?? GetOptionalString(args, "keyState")
                           ?? GetOptionalString(args, "action");
        string normPreviewState = InputInjector.NormalizeKeyState(keyState);
        var (previewMods, previewMainVk) = InputInjector.ParseKeyChord(key);
        InputInjector.EnsureChordNotReservedPanic(previewMods, previewMainVk, normPreviewState);

        int? holdMs = GetOptionalInt(args, "hold_ms") ?? GetOptionalInt(args, "holdMs");
        int repeat = GetOptionalInt(args, "repeat") ?? 1;
        int repeatIntervalMs = GetOptionalInt(args, "repeat_interval_ms") ?? GetOptionalInt(args, "repeatIntervalMs") ?? 15;

        bool skipSnapshot = IsSkipSnapshot(args);
        var currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
        if (currentSnapshot == null && !skipSnapshot)
        {
            return ToolCallResult.TextResult($"No app state is available for {targetLabel}. Run get_app_state before action tools.", isError: true);
        }

        var process = _automationService.ResolveApp(app, pid);
        IntPtr hwnd = GetProcessHwnd(process);

        InputInjector.ExecutePressKey(hwnd, key, keyMethod, keyState, holdMs, repeat, repeatIntervalMs, humanize);
        return FinalizeAction(app, pid, targetLabel, skipSnapshot, "press_key", currentSnapshot?.ClientOnly == true);
    }

    internal ToolCallResult ExecuteBatchLocked(Dictionary<string, object?> args)
    {
        try
        {
            PanicBrake.EnsureArmedOnActionEntry("batch_actions");

            string? defaultApp = GetOptionalString(args, "app");
            var (defaultPid, pidErr) = GetOptionalStrictPid(args);
            if (pidErr != null)
            {
                return ToolCallResult.TextResult(pidErr, isError: true);
            }

            object? batchHumanize = args.TryGetValue("humanize", out var rawBatchHum) ? rawBatchHum : null;
            if (batchHumanize != null)
            {
                _ = HumanizedPhysics.ResolveProfile(batchHumanize);
            }

            bool stopOnError = GetOptionalBool(args, "stop_on_error") ?? GetOptionalBool(args, "stopOnError") ?? true;
            bool releaseOnError = GetOptionalBool(args, "release_on_error") ?? GetOptionalBool(args, "releaseOnError") ?? true;
            bool skipSnapshot = IsSkipSnapshot(args, defaultValue: true);

            if (!TryExtractStepDictionaries(args, out var stepList, out string? parseError))
            {
                return ToolCallResult.TextResult(parseError ?? "Invalid steps array", isError: true);
            }

            if (stepList.Count < 1 || stepList.Count > 200)
            {
                return ToolCallResult.TextResult("batch_actions requires between 1 and 200 steps", isError: true);
            }

            // Upfront 0-syscall validation of nested execute_timeslices and synthetic Ctrl+F12 chords across all steps
            PreValidateBatchStepsZeroSyscall(stepList);

            // Drain any pending timeslice handoff before executing batch steps
            _ = ActiveInputTracker.CancelAndDrainPendingHandoff();

            long batchReleaseEpoch = ActiveInputTracker.ReleaseEpoch;
            var sw = Stopwatch.StartNew();
            int executedSteps = 0;
            bool releasedOnError = false;
            string? firstError = null;
            ProblemDetails? firstProblem = null;
            string? lastTargetApp = defaultApp;
            int? lastTargetPid = defaultPid;

            for (int i = 0; i < stepList.Count; i++)
            {
                if (PanicBrake.PollAndTripIfPressed("batch_actions"))
                {
                    _ = ActiveInputTracker.ReleaseAll();
                    throw new EmergencyStoppedException();
                }

                var rawStep = stepList[i];
                var stepArgs = new Dictionary<string, object?>(rawStep, StringComparer.OrdinalIgnoreCase);

                string? stepType = GetOptionalString(stepArgs, "type") ?? GetOptionalString(stepArgs, "action");
                if (string.IsNullOrWhiteSpace(stepType))
                {
                    firstError ??= $"Step {i}: missing required 'type' (or 'action') field.";
                    if (releaseOnError)
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        releasedOnError = true;
                    }
                    if (stopOnError) break;
                    continue;
                }

                string normType = stepType.Trim().ToLowerInvariant();
                if (normType == "trajectory")
                {
                    normType = "follow_trajectory";
                }

                try
                {
                    if (normType == "wait")
                    {
                        double? waitMs = GetOptionalDouble(stepArgs, "ms")
                                         ?? GetOptionalDouble(stepArgs, "duration_ms")
                                         ?? GetOptionalDouble(stepArgs, "milliseconds");
                        if (!waitMs.HasValue || !double.IsFinite(waitMs.Value) || waitMs.Value < 0 || waitMs.Value > 30_000)
                        {
                            throw new ArgumentException("wait step requires 'ms' between 0 and 30000.");
                        }
                        var waitRes = PrecisionTimer.WaitMsInterruptible(
                            waitMs.Value,
                            CancellationToken.None,
                            batchReleaseEpoch,
                            "batch_actions");
                        if (waitRes == TimerWaitOutcome.EmergencyStopped || PanicBrake.IsTripped)
                        {
                            _ = ActiveInputTracker.ReleaseAll();
                            throw new EmergencyStoppedException();
                        }
                        executedSteps++;
                        continue;
                    }

                    if (normType == "release_inputs")
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        batchReleaseEpoch = ActiveInputTracker.ReleaseEpoch;
                        executedSteps++;
                        continue;
                    }

                    if (normType is "wait_for" or "wait-for")
                    {
                        throw new ArgumentException("Nested 'wait_for' inside batch_actions is forbidden to prevent ActionLock starvation.");
                    }

                    if (normType is "execute_timeslices" or "timeslices" or "execute-timeslices")
                    {
                        throw new UnsupportedWithModeException("Nested 'execute_timeslices' inside batch_actions is forbidden.");
                    }

                    if (normType is not ("press_key" or "click" or "move_mouse" or "follow_trajectory" or "type_text" or "scroll" or "drag"))
                    {
                        throw new ArgumentException(
                            $"Unsupported batch step type '{stepType}'. Supported types: press_key, click, move_mouse, follow_trajectory, type_text, scroll, drag, wait, release_inputs.");
                    }

                    // If 'action' was used to specify the step type (e.g. action="press_key"), remove 'action' before PressKey reads it as key_state alias
                    if (normType == "press_key" &&
                        stepArgs.TryGetValue("action", out var actVal) &&
                        string.Equals(actVal?.ToString()?.Trim(), "press_key", StringComparison.OrdinalIgnoreCase))
                    {
                        stepArgs.Remove("action");
                    }

                    if (batchHumanize != null &&
                        normType != "follow_trajectory" &&
                        !stepArgs.ContainsKey("humanize"))
                    {
                        stepArgs["humanize"] = batchHumanize;
                    }

                    bool stepHasApp = stepArgs.ContainsKey("app") && !string.IsNullOrWhiteSpace(stepArgs["app"]?.ToString());
                    bool stepHasPid = stepArgs.ContainsKey("pid") && stepArgs["pid"] != null;

                    if (!stepHasApp && !stepHasPid)
                    {
                        if (!string.IsNullOrWhiteSpace(defaultApp))
                        {
                            stepArgs["app"] = defaultApp;
                        }
                        if (defaultPid.HasValue)
                        {
                            stepArgs["pid"] = defaultPid.Value;
                        }
                    }
                    else
                    {
                        if (stepHasApp)
                        {
                            lastTargetApp = stepArgs["app"]?.ToString()?.Trim();
                        }
                        if (stepHasPid && int.TryParse(stepArgs["pid"]?.ToString(), out int sp) && sp > 0)
                        {
                            lastTargetPid = sp;
                        }
                    }

                    // Force intermediate steps to skip snapshot rebuild
                    stepArgs["skip_snapshot"] = true;

                    ToolCallResult stepRes = normType switch
                    {
                        "press_key" => PressKeyLocked(stepArgs),
                        "click" => ClickLocked(stepArgs),
                        "move_mouse" => MoveMouseLocked(stepArgs),
                        "follow_trajectory" => FollowTrajectoryLocked(stepArgs),
                        "type_text" => TypeTextLocked(stepArgs),
                        "scroll" => ScrollLocked(stepArgs),
                        "drag" => DragLocked(stepArgs),
                        _ => ToolCallResult.TextResult($"Unsupported step '{normType}'", isError: true)
                    };

                    if (stepRes.HttpStatusCode == 409 && stepRes.Problem == null)
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        throw new EmergencyStoppedException(stepRes.TimesliceResult?.Error ?? "Emergency stop (Ctrl+F12) triggered.");
                    }

                    if (stepRes.IsError)
                    {
                        firstProblem ??= stepRes.Problem;
                        string errDetail = stepRes.Content.FirstOrDefault()?.Text ?? "Unknown step error";
                        throw new InvalidOperationException(errDetail);
                    }

                    executedSteps++;
                }
                catch (EmergencyStoppedException)
                {
                    throw;
                }
                catch (CoordinateTransformException ex)
                {
                    firstProblem ??= ex.Problem;
                    firstError ??= $"Step {i} ({normType}): {ex.Message}";
                    if (releaseOnError)
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        releasedOnError = true;
                    }
                    if (stopOnError)
                    {
                        break;
                    }
                }
                catch (TimesliceValidationException ex)
                {
                    firstProblem ??= ex.ToProblemDetails();
                    firstError ??= $"Step {i} ({normType}): {ex.Message}";
                    if (releaseOnError)
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        releasedOnError = true;
                    }
                    if (stopOnError)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    firstError ??= $"Step {i} ({normType}): {ex.Message}";
                    if (releaseOnError)
                    {
                        _ = ActiveInputTracker.ReleaseAll();
                        releasedOnError = true;
                    }
                    if (stopOnError)
                    {
                        break;
                    }
                }
            }

            sw.Stop();
            var batchSummary = new BatchExecutionResult
            {
                Ok = firstError == null,
                ExecutedSteps = executedSteps,
                TotalSteps = stepList.Count,
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                ReleasedOnError = releasedOnError,
                Error = firstError
            };

            string summaryJson = JsonSerializer.Serialize(batchSummary, JsonOptions);
            if (!batchSummary.Ok || skipSnapshot || (string.IsNullOrWhiteSpace(lastTargetApp) && !lastTargetPid.HasValue))
            {
                var res = ToolCallResult.TextResult(summaryJson, isError: !batchSummary.Ok);
                if (firstProblem != null)
                {
                    res.Problem = firstProblem;
                    res.HttpStatusCode = firstProblem.Status;
                }
                return res;
            }

            PrecisionTimer.WaitMs(12);
            var prevSnap = _automationService.GetCurrentSnapshot(lastTargetApp, lastTargetPid);
            var refreshed = _automationService.BuildSnapshot(lastTargetApp, clientOnly: prevSnap?.ClientOnly == true, pid: lastTargetPid);
            var snapResult = refreshed.ToToolCallResult();
            snapResult.Content.Insert(0, new ContentItem { Type = "text", Text = summaryJson });
            return snapResult;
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

    private static void PreValidateBatchStepsZeroSyscall(List<Dictionary<string, object?>> stepList)
    {
        var simulatedHeldVks = new HashSet<int>();
        if (ActiveInputTracker.IsAnyCtrlHeld())
        {
            simulatedHeldVks.Add(PanicBrake.VK_CONTROL);
        }
        if (ActiveInputTracker.IsKeyHeld(PanicBrake.VK_F12))
        {
            simulatedHeldVks.Add(PanicBrake.VK_F12);
        }

        for (int i = 0; i < stepList.Count; i++)
        {
            var step = new Dictionary<string, object?>(stepList[i], StringComparer.OrdinalIgnoreCase);
            string? rawType = GetOptionalString(step, "type") ?? GetOptionalString(step, "action");
            if (string.IsNullOrWhiteSpace(rawType))
            {
                continue;
            }

            string normType = rawType.Trim().ToLowerInvariant();
            if (normType is "execute_timeslices" or "timeslices" or "execute-timeslices")
            {
                throw new UnsupportedWithModeException("Nested 'execute_timeslices' inside batch_actions is forbidden.");
            }

            if (normType is "release_inputs" or "release-inputs")
            {
                simulatedHeldVks.Clear();
                continue;
            }

            if (normType is "press_key" or "press-key")
            {
                if (step.TryGetValue("action", out var actVal) &&
                    string.Equals(actVal?.ToString()?.Trim(), "press_key", StringComparison.OrdinalIgnoreCase))
                {
                    step.Remove("action");
                }

                string? key = GetOptionalString(step, "key");
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                string stateRaw = GetOptionalString(step, "key_state")
                                  ?? GetOptionalString(step, "keyState")
                                  ?? GetOptionalString(step, "action")
                                  ?? "tap";
                string normState = stateRaw.Trim().ToLowerInvariant();
                if (normState is not ("tap" or "down" or "up"))
                {
                    continue;
                }

                List<int> mods;
                int mainVk;
                try
                {
                    (mods, mainVk) = InputInjector.ParseKeyChord(key);
                }
                catch
                {
                    continue;
                }

                bool candCtrl = PanicBrake.IsCtrlVk(mainVk) || mods.Any(PanicBrake.IsCtrlVk);
                bool candF12 = mainVk == PanicBrake.VK_F12 || mods.Contains(PanicBrake.VK_F12);

                if (normState != "up")
                {
                    if (candCtrl && candF12)
                    {
                        throw new ReservedChordException();
                    }

                    bool heldCtrl = simulatedHeldVks.Any(PanicBrake.IsCtrlVk);
                    bool heldF12 = simulatedHeldVks.Contains(PanicBrake.VK_F12);
                    if ((candCtrl && heldF12) || (candF12 && heldCtrl))
                    {
                        throw new ReservedChordException();
                    }

                    if (normState == "down")
                    {
                        foreach (int m in mods) simulatedHeldVks.Add(m);
                        simulatedHeldVks.Add(mainVk);
                    }
                }
                else
                {
                    foreach (int m in mods) simulatedHeldVks.Remove(m);
                    simulatedHeldVks.Remove(mainVk);
                    if (PanicBrake.IsCtrlVk(mainVk) || mods.Any(PanicBrake.IsCtrlVk))
                    {
                        simulatedHeldVks.RemoveWhere(PanicBrake.IsCtrlVk);
                    }
                }
            }
        }
    }

    internal ToolCallResult FollowTrajectoryLocked(Dictionary<string, object?> args)
    {
        PanicBrake.EnsureArmedOnActionEntry("follow_trajectory");
        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            return ToolCallResult.TextResult(pidErr, isError: true);
        }

        // follow_trajectory defaults strictly to None unless humanize is explicitly provided per-call
        HumanizeProfile humanize = HumanizedPhysics.ResolveProfile(
            args.TryGetValue("humanize", out var rawHum) ? rawHum : null,
            isTrajectoryTool: true);

        double intervalMs = GetOptionalDouble(args, "interval_ms") ?? GetOptionalDouble(args, "intervalMs") ?? (1000.0 / 60.0);
        if (!double.IsFinite(intervalMs) || intervalMs < 0.0 || intervalMs > 5000.0)
        {
            return ToolCallResult.TextResult("interval_ms must be between 0 and 5000", isError: true);
        }

        if (!TryExtractWaypoints(args, intervalMs, out var waypoints, out string? wpError))
        {
            return ToolCallResult.TextResult(wpError ?? "Invalid waypoints array", isError: true);
        }

        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);
        string? method = GetOptionalString(args, "method");
        string? mouseButton = GetOptionalString(args, "mouse_button") ?? GetOptionalString(args, "mouseButton");
        bool holdButton = GetOptionalBool(args, "hold_button") ?? GetOptionalBool(args, "holdButton") ?? false;
        bool skipSnapshot = IsSkipSnapshot(args, defaultValue: true);

        bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
        string normSpace = CoordinateTransform.ParseCoordinateSpace(
            coordinateSpace,
            defaultSpace: hasTargetApp ? "window" : "screen");
        if (!hasTargetApp && normSpace is "window" or "client")
        {
            return ToolCallResult.TextResult($"coordinate_space '{normSpace}' requires a target application ('app' or 'pid').", isError: true);
        }

        _ = ActiveInputTracker.NormalizeButtonName(mouseButton ?? "left");
        if (!string.IsNullOrWhiteSpace(method))
        {
            string m = method.Trim().ToLowerInvariant();
            if (m is not ("hardware" or "global" or "stealth" or "app_post" or "auto"))
            {
                return ToolCallResult.TextResult($"Invalid trajectory method '{method}'. Valid options are: hardware, global, stealth, app_post, auto.", isError: true);
            }
        }
        double prevWpTime = 0.0;
        for (int i = 0; i < waypoints.Count; i++)
        {
            var wp = waypoints[i];
            if (!double.IsFinite(wp.X) || !double.IsFinite(wp.Y) || !double.IsFinite(wp.TimeMs) || wp.TimeMs < 0.0 || wp.TimeMs > 60_000.0)
            {
                return ToolCallResult.TextResult($"Waypoint[{i}] coordinates must be finite and t_ms must be between 0 and 60000.", isError: true);
            }
            if (i > 0 && wp.TimeMs < prevWpTime)
            {
                return ToolCallResult.TextResult($"Waypoint[{i}] t_ms ({wp.TimeMs}) must be monotonically non-decreasing (>= {prevWpTime}).", isError: true);
            }
            prevWpTime = wp.TimeMs;
        }

        IntPtr hwnd = IntPtr.Zero;
        int resolvedPid = pid ?? 0;
        Frame? windowBounds = null;
        AppSnapshot? currentSnapshot = null;

        if (hasTargetApp)
        {
            var process = _automationService.ResolveApp(app, pid);
            hwnd = GetProcessHwnd(process);
            resolvedPid = process.Id;
            currentSnapshot = _automationService.GetCurrentSnapshot(app, pid);
            windowBounds = currentSnapshot?.WindowBounds;
            if (windowBounds == null && NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                windowBounds = new Frame(
                    rect.Left,
                    rect.Top,
                    Math.Max(0, rect.Right - rect.Left),
                    Math.Max(0, rect.Bottom - rect.Top));
            }
        }

        var execResult = InputInjector.ExecuteTrajectory(
            hwnd,
            windowBounds,
            waypoints,
            coordinateSpace,
            currentSnapshot?.ClientOnly == true,
            method,
            mouseButton,
            holdButton,
            humanize,
            explicitImageWidth,
            explicitImageHeight,
            resolvedPid);

        string summaryJson = JsonSerializer.Serialize(execResult, JsonOptions);
        if (skipSnapshot || !hasTargetApp)
        {
            return ToolCallResult.TextResult(summaryJson, isError: false);
        }

        PrecisionTimer.WaitMs(12);
        var refreshed = _automationService.BuildSnapshot(app, clientOnly: currentSnapshot?.ClientOnly == true, pid: pid);
        var snapResult = refreshed.ToToolCallResult();
        snapResult.Content.Insert(0, new ContentItem { Type = "text", Text = summaryJson });
        return snapResult;
    }

    internal ToolCallResult ExecuteTimeslicesLocked(
        Dictionary<string, object?> args,
        CancellationToken cancellationToken = default)
    {
        // 1. Check PanicBrake auto-rearm / held-on-entry BEFORE any validation or OS syscall
        PanicBrake.EnsureArmedOnActionEntry("execute_timeslices");

        string? app = GetOptionalString(args, "app");
        var (pid, pidErr) = GetOptionalStrictPid(args);
        if (pidErr != null)
        {
            throw new InvalidSliceBoundsException(pidErr);
        }

        if (args.TryGetValue("humanize", out var rawHum) && rawHum != null)
        {
            HumanizeProfile humProfile;
            try
            {
                humProfile = HumanizedPhysics.ResolveProfile(rawHum, isTrajectoryTool: true);
            }
            catch (ArgumentException ex)
            {
                throw new UnsupportedWithModeException(ex.Message);
            }

            if (humProfile != HumanizeProfile.None)
            {
                throw new UnsupportedWithModeException(
                    "humanize profiles other than 'none' are not supported on execute_timeslices; use follow_trajectory for continuous curved paths.");
            }
        }

        bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
        string? method = GetOptionalString(args, "method");
        string? coordinateSpace = GetOptionalCoordinateSpace(args);
        var (explicitImageWidth, explicitImageHeight) = GetOptionalImageGeometry(args);
        double sliceMs = ReadRequiredOrDefaultFiniteDouble(args, "slice_ms", "sliceMs", TimesliceEngine.DefaultSliceMs);
        double? tapMs = ReadOptionalFiniteDouble(args, "tap_ms", "tapMs");
        double? totalDeltaX = ReadOptionalFiniteDouble(args, "total_delta_x", "totalDeltaX");
        double? totalDeltaY = ReadOptionalFiniteDouble(args, "total_delta_y", "totalDeltaY");
        string? focusPolicy = GetOptionalString(args, "focus_policy") ?? GetOptionalString(args, "focusPolicy");
        int focusTimeoutMs = ReadOptionalStrictInt(args, "focus_timeout_ms", "focusTimeoutMs") ?? TimesliceEngine.DefaultFocusTimeoutMs;
        bool allowSamePid = GetOptionalBool(args, "allow_same_pid") ?? GetOptionalBool(args, "allowSamePid") ?? true;
        bool ensureFreshAfterFocus = GetOptionalBool(args, "ensure_fresh_after_focus") ?? GetOptionalBool(args, "ensureFreshAfterFocus") ?? false;
        int handoffGraceMs = ReadOptionalStrictInt(args, "handoff_grace_ms", "handoffGraceMs") ?? TimesliceEngine.DefaultHandoffGraceMs;
        List<string>? handoffReleaseKeys = ExtractOptionalStringList(args, "handoff_release_keys", "handoffReleaseKeys");
        bool skipSnapshot = IsSkipSnapshot(args, defaultValue: true);

        var slices = ExtractTimesliceSteps(args);
        AppSnapshot? currentSnapshot = hasTargetApp ? _automationService.GetCurrentSnapshot(app, pid) : null;

        // 2. Upfront 0-syscall validation & compilation BEFORE ResolveApp
        var preReq = new TimesliceExecutionRequest
        {
            App = app,
            Pid = pid,
            HasTargetApp = hasTargetApp,
            TargetHwnd = IntPtr.Zero,
            TargetPid = pid ?? 0,
            WindowBounds = currentSnapshot?.WindowBounds,
            SnapshotClientOnly = currentSnapshot?.ClientOnly == true,
            Method = method,
            CoordinateSpace = coordinateSpace,
            SliceMs = sliceMs,
            TapMs = tapMs,
            TotalDeltaX = totalDeltaX,
            TotalDeltaY = totalDeltaY,
            FocusPolicy = focusPolicy,
            FocusTimeoutMs = focusTimeoutMs,
            AllowSamePid = allowSamePid,
            EnsureFreshAfterFocus = ensureFreshAfterFocus,
            HandoffGraceMs = handoffGraceMs,
            HandoffReleaseKeys = handoffReleaseKeys,
            ExplicitImageWidth = explicitImageWidth,
            ExplicitImageHeight = explicitImageHeight,
            Slices = slices
        };

        var plan = TimesliceEngine.ValidateAndCompile(preReq);

        // 3. Resolve target HWND / PID / WindowBounds when targeting an application
        IntPtr hwnd = IntPtr.Zero;
        int resolvedPid = pid ?? 0;
        Frame? windowBounds = currentSnapshot?.WindowBounds;

        if (hasTargetApp)
        {
            var targetOverride = Volatile.Read(ref TimesliceEngine.TargetResolutionOverride);
            if (targetOverride != null)
            {
                var resolved = targetOverride(app, pid);
                hwnd = resolved.Hwnd;
                resolvedPid = resolved.Pid;
                windowBounds ??= resolved.WindowBounds;
            }
            else
            {
                var process = _automationService.ResolveApp(app, pid);
                hwnd = GetProcessHwnd(process);
                resolvedPid = process.Id;
                if (windowBounds == null && hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out var rect))
                {
                    windowBounds = new Frame(
                        rect.Left,
                        rect.Top,
                        Math.Max(0, rect.Right - rect.Left),
                        Math.Max(0, rect.Bottom - rect.Top));
                }
            }
        }

        var execReq = new TimesliceExecutionRequest
        {
            App = app,
            Pid = pid,
            HasTargetApp = hasTargetApp,
            TargetHwnd = hwnd,
            TargetPid = resolvedPid,
            WindowBounds = windowBounds,
            SnapshotClientOnly = currentSnapshot?.ClientOnly == true,
            Method = method,
            CoordinateSpace = coordinateSpace,
            SliceMs = sliceMs,
            TapMs = tapMs,
            TotalDeltaX = totalDeltaX,
            TotalDeltaY = totalDeltaY,
            FocusPolicy = focusPolicy,
            FocusTimeoutMs = focusTimeoutMs,
            AllowSamePid = allowSamePid,
            EnsureFreshAfterFocus = ensureFreshAfterFocus,
            HandoffGraceMs = handoffGraceMs,
            HandoffReleaseKeys = handoffReleaseKeys,
            ExplicitImageWidth = explicitImageWidth,
            ExplicitImageHeight = explicitImageHeight,
            Slices = slices
        };

        var batchResult = TimesliceEngine.ExecuteCompiled(execReq, plan, cancellationToken);
        string summaryJson = JsonSerializer.Serialize(batchResult, JsonOptions);

        if (!batchResult.Ok || skipSnapshot || !hasTargetApp)
        {
            return new ToolCallResult
            {
                Content = [new ContentItem { Type = "text", Text = summaryJson }],
                IsError = !batchResult.Ok,
                TimesliceResult = batchResult,
                HttpStatusCode = batchResult.Ok ? 200 : 409
            };
        }

        PrecisionTimer.WaitMs(12);
        var refreshedSnap = _automationService.BuildSnapshot(app, clientOnly: currentSnapshot?.ClientOnly == true, pid: pid);
        var snapOut = refreshedSnap.ToToolCallResult();
        snapOut.Content.Insert(0, new ContentItem { Type = "text", Text = summaryJson });
        snapOut.TimesliceResult = batchResult;
        snapOut.HttpStatusCode = 200;
        return snapOut;
    }

    internal static ToolCallResult ReleaseInputs()
    {
        var released = ActiveInputTracker.ReleaseAll();
        string json = JsonSerializer.Serialize(released, JsonOptions);
        return ToolCallResult.TextResult(json, isError: false);
    }

    private static List<TimesliceStep> ExtractTimesliceSteps(Dictionary<string, object?> args)
    {
        if (!args.TryGetValue("slices", out var rawSlices) || rawSlices == null)
        {
            throw new InvalidSliceBoundsException("Missing required argument: slices.");
        }

        if (!TryNormalizeObjectList(rawSlices, "slices", out var sliceDicts, out string? normErr))
        {
            throw new InvalidSliceBoundsException(normErr ?? "Invalid slices array.");
        }

        if (sliceDicts.Count < TimesliceEngine.MinSlices || sliceDicts.Count > TimesliceEngine.MaxSlices)
        {
            throw new InvalidSliceBoundsException(
                $"slices must contain between {TimesliceEngine.MinSlices} and {TimesliceEngine.MaxSlices} items.");
        }

        var result = new List<TimesliceStep>(sliceDicts.Count);
        for (int i = 0; i < sliceDicts.Count; i++)
        {
            var d = sliceDicts[i];
            result.Add(new TimesliceStep
            {
                Hold = ExtractOptionalStringList(d, "hold", "hold"),
                Tap = ExtractOptionalStringList(d, "tap", "tap"),
                DeltaX = ReadOptionalFiniteDouble(d, "delta_x", "deltaX", $"slices[{i}].delta_x"),
                DeltaY = ReadOptionalFiniteDouble(d, "delta_y", "deltaY", $"slices[{i}].delta_y"),
                X = ReadOptionalFiniteDouble(d, "x", "x", $"slices[{i}].x"),
                Y = ReadOptionalFiniteDouble(d, "y", "y", $"slices[{i}].y"),
                WheelDelta = ReadOptionalFiniteDouble(d, "wheel_delta", "wheelDelta", $"slices[{i}].wheel_delta")
                             ?? ReadOptionalFiniteDouble(d, "wheel_y", "wheelY", $"slices[{i}].wheel_y"),
                HWheelDelta = ReadOptionalFiniteDouble(d, "hwheel_delta", "hwheelDelta", $"slices[{i}].hwheel_delta")
                              ?? ReadOptionalFiniteDouble(d, "wheel_x", "wheelX", $"slices[{i}].wheel_x"),
                DurationMs = ReadOptionalFiniteDouble(d, "duration_ms", "durationMs", $"slices[{i}].duration_ms"),
                TapMs = ReadOptionalFiniteDouble(d, "tap_ms", "tapMs", $"slices[{i}].tap_ms")
            });
        }

        return result;
    }

    private static List<string>? ExtractOptionalStringList(Dictionary<string, object?> args, string snakeKey, string camelKey)
    {
        object? raw = null;
        if (!args.TryGetValue(snakeKey, out raw) || raw == null)
        {
            if (!string.Equals(snakeKey, camelKey, StringComparison.Ordinal))
            {
                args.TryGetValue(camelKey, out raw);
            }
        }

        if (raw == null)
        {
            return null;
        }

        if (raw is string jsonStr)
        {
            string trimmed = jsonStr.Trim();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    raw = JsonElementToObject(doc.RootElement);
                }
                catch (Exception ex)
                {
                    throw new InvalidKeyTokenException($"Invalid JSON array in '{snakeKey}': {ex.Message}");
                }
            }
            else
            {
                return [trimmed];
            }
        }
        else if (raw is JsonElement je)
        {
            raw = JsonElementToObject(je);
        }

        if (raw is not IEnumerable<object?> enumerable)
        {
            throw new InvalidKeyTokenException($"'{snakeKey}' must be an array of strings.");
        }

        var list = new List<string>();
        foreach (var item in enumerable)
        {
            if (item == null)
            {
                throw new InvalidKeyTokenException($"'{snakeKey}' cannot contain null elements.");
            }
            list.Add(item.ToString() ?? string.Empty);
        }

        return list;
    }

    private static double ReadRequiredOrDefaultFiniteDouble(
        Dictionary<string, object?> args,
        string snakeKey,
        string camelKey,
        double defaultValue) =>
        ReadOptionalFiniteDouble(args, snakeKey, camelKey) ?? defaultValue;

    private static double? ReadOptionalFiniteDouble(
        Dictionary<string, object?> args,
        string snakeKey,
        string camelKey,
        string? labelOverride = null)
    {
        object? raw = null;
        if (!args.TryGetValue(snakeKey, out raw) || raw == null)
        {
            if (!string.Equals(snakeKey, camelKey, StringComparison.Ordinal))
            {
                args.TryGetValue(camelKey, out raw);
            }
        }

        if (raw == null)
        {
            return null;
        }

        if (TryConvertToDouble(raw, out double d) && double.IsFinite(d))
        {
            return d;
        }

        throw new InvalidSliceBoundsException($"'{labelOverride ?? snakeKey}' must be a finite number.");
    }

    private static int? ReadOptionalStrictInt(Dictionary<string, object?> args, string snakeKey, string camelKey)
    {
        object? raw = null;
        if (!args.TryGetValue(snakeKey, out raw) || raw == null)
        {
            if (!string.Equals(snakeKey, camelKey, StringComparison.Ordinal))
            {
                args.TryGetValue(camelKey, out raw);
            }
        }

        if (raw == null)
        {
            return null;
        }

        if (raw is int i) return i;
        if (raw is long l && l >= int.MinValue && l <= int.MaxValue) return (int)l;
        if (raw is double d && double.IsFinite(d) && Math.Abs(d - Math.Round(d)) < 1e-9 && d >= int.MinValue && d <= int.MaxValue)
        {
            return (int)Math.Round(d);
        }
        if (int.TryParse(raw.ToString(), out int parsed))
        {
            return parsed;
        }

        throw new InvalidSliceBoundsException($"'{snakeKey}' must be an integer.");
    }

    private static bool TryExtractWaypoints(
        Dictionary<string, object?> args,
        double intervalMs,
        out List<TrajectoryWaypoint> waypoints,
        out string? error)
    {
        waypoints = [];
        error = null;

        if (!args.TryGetValue("waypoints", out var raw) || raw == null)
        {
            error = "Missing required argument: waypoints";
            return false;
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
                error = $"Invalid JSON in waypoints: {ex.Message}";
                return false;
            }
        }
        else if (raw is JsonElement je)
        {
            raw = JsonElementToObject(je);
        }

        if (raw is not IEnumerable<object?> enumerable)
        {
            error = "waypoints must be an array of waypoint objects or [x, y, t_ms?] arrays";
            return false;
        }

        double prevTime = 0.0;
        int index = 0;
        foreach (var item in enumerable)
        {
            object? currentItem = item is JsonElement elem ? JsonElementToObject(elem) : item;

            if (currentItem is Dictionary<string, object?> dict)
            {
                var wpDict = new Dictionary<string, object?>(dict, StringComparer.OrdinalIgnoreCase);
                double? x = GetOptionalDouble(wpDict, "x");
                double? y = GetOptionalDouble(wpDict, "y");
                if (!x.HasValue || !y.HasValue)
                {
                    error = $"Waypoint[{index}] requires numeric 'x' and 'y' fields.";
                    return false;
                }

                double? explicitTime = GetOptionalDouble(wpDict, "t_ms")
                                       ?? GetOptionalDouble(wpDict, "tMs")
                                       ?? GetOptionalDouble(wpDict, "time_ms")
                                       ?? GetOptionalDouble(wpDict, "timeMs");

                double resolvedTime = explicitTime ?? (index == 0 ? 0.0 : prevTime + intervalMs);
                string btnState = GetOptionalString(wpDict, "button_state")
                                  ?? GetOptionalString(wpDict, "buttonState")
                                  ?? "none";

                waypoints.Add(new TrajectoryWaypoint
                {
                    X = x.Value,
                    Y = y.Value,
                    TimeMs = resolvedTime,
                    ButtonState = btnState
                });
                prevTime = resolvedTime;
            }
            else if (currentItem is IList<object?> arr && arr.Count >= 2)
            {
                if (!TryConvertToDouble(arr[0], out double x) || !TryConvertToDouble(arr[1], out double y))
                {
                    error = $"Waypoint[{index}] array coordinates [x, y] must be valid numbers.";
                    return false;
                }

                double resolvedTime;
                if (arr.Count >= 3 && arr[2] != null)
                {
                    if (!TryConvertToDouble(arr[2], out resolvedTime))
                    {
                        error = $"Waypoint[{index}] array t_ms must be a valid number.";
                        return false;
                    }
                }
                else
                {
                    resolvedTime = index == 0 ? 0.0 : prevTime + intervalMs;
                }

                waypoints.Add(new TrajectoryWaypoint
                {
                    X = x,
                    Y = y,
                    TimeMs = resolvedTime,
                    ButtonState = "none"
                });
                prevTime = resolvedTime;
            }
            else
            {
                error = $"Waypoint[{index}] must be an object {{x, y, t_ms?}} or numeric array [x, y, t_ms?].";
                return false;
            }

            index++;
            if (index > 2400)
            {
                error = "waypoints count exceeds maximum of 2400.";
                return false;
            }
        }

        if (waypoints.Count == 0)
        {
            error = "waypoints must contain between 1 and 2400 items.";
            return false;
        }

        return true;
    }

    private static bool TryExtractStepDictionaries(
        Dictionary<string, object?> args,
        out List<Dictionary<string, object?>> steps,
        out string? error)
    {
        steps = [];
        error = null;

        if (!args.TryGetValue("steps", out var rawSteps) || rawSteps == null)
        {
            error = "Missing required argument: steps";
            return false;
        }

        if (rawSteps is string jsonStr)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonStr);
                rawSteps = JsonElementToObject(doc.RootElement);
            }
            catch (Exception ex)
            {
                error = $"Invalid JSON in steps: {ex.Message}";
                return false;
            }
        }
        else if (rawSteps is JsonElement je)
        {
            rawSteps = JsonElementToObject(je);
        }

        if (rawSteps is not IEnumerable<object?> enumerable)
        {
            error = "steps must be an array of step objects";
            return false;
        }

        foreach (var item in enumerable)
        {
            if (item is Dictionary<string, object?> dict)
            {
                steps.Add(dict);
            }
            else if (item is JsonElement elem && elem.ValueKind == JsonValueKind.Object)
            {
                var converted = JsonElementToObject(elem) as Dictionary<string, object?>;
                if (converted != null) steps.Add(converted);
            }
            else
            {
                error = "Each item in steps must be an object";
                return false;
            }
        }

        return true;
    }
}
