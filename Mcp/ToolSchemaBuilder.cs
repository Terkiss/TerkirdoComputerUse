using TerkirdoComputer.Core;

namespace TerkirdoComputer.Mcp;

public static class ToolSchemaBuilder
{
    private const string AppDesc = "App name, window title, numeric PID, or strict 'pid:<id>' (e.g. 'pid:12345')";
    private const string PidDesc = "Optional explicit strict PID of the target process (never falls back to sibling processes).";

    private static readonly List<string> SixCoordinateSpaces =
        ["window", "client", "screen", "image", "normalized", "vlm1000"];

    private static readonly List<string> CaptureBackends =
        ["auto", "wgc", "dxgi", "print_window"];

    private static Dictionary<string, object?> DefaultAnnotations() =>
        new()
        {
            ["destructiveHint"] = false,
            ["openWorldHint"] = false
        };

    private static Dictionary<string, object?> ReadOnlyAnnotations() =>
        new()
        {
            ["destructiveHint"] = false,
            ["idempotentHint"] = true,
            ["openWorldHint"] = false,
            ["readOnlyHint"] = true
        };

    public static List<ToolDefinition> BuildAll() =>
    [
        BuildClick(),
        BuildMoveMouse(),
        BuildFollowTrajectory(),
        BuildExecuteTimeslices(),
        BuildProbeScreen(),
        BuildWaitFor(),
        BuildManageSharedFrame(),
        BuildDrag(),
        BuildQuery(),
        BuildGetAppState(),
        BuildListApps(),
        BuildPerformSecondaryAction(),
        BuildPressKey(),
        BuildBatchActions(),
        BuildReleaseInputs(),
        BuildScroll(),
        BuildSetValue(),
        BuildSelectText(),
        BuildTypeText(),
        BuildGetClipboard(),
        BuildSetClipboard(),
        BuildManageWindow(),
        BuildCaptureScreen(),
        BuildLaunchApp(),
        BuildCloseApp(),
        BuildGetCursorState()
    ];

    public static ToolDefinition BuildClick() =>
        new()
        {
            Name = "click",
            Description = "Click, hold down, or release a mouse button on an element by index or pixel coordinates. Supports 6-value coordinate_space ('window', 'client', 'screen', 'image', 'normalized', 'vlm1000'), game-grade hold_ms, and stateful down/up. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["element_index"] = StringProperty("Element index to click"),
                ["x"] = NumberProperty("X coordinate in the selected coordinate_space"),
                ["y"] = NumberProperty("Y coordinate in the selected coordinate_space"),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame: 'window' (default unless client_only snapshot is active), 'client' (pure game canvas excluding title bar and DWM borders), 'screen' (absolute virtual desktop), 'image' (pixels of the last/explicit screenshot), 'normalized' ([0,1]), or 'vlm1000' ([0,1000]).",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["click_count"] = IntegerProperty("Number of clicks. Defaults to 1"),
                ["mouse_button"] = EnumStringProperty("Mouse button to click. Defaults to left.", ["left", "right", "middle"]),
                ["button_state"] = EnumStringProperty("Mouse button state transition: click (default), down (hold with auto-release safety TTL), or up (release).", ["click", "down", "up"]),
                ["hold_ms"] = BoundedIntegerProperty("Hold duration in ms for click, or max auto-release safety TTL in ms when button_state is 'down' (0..60000).", 0, 60000),
                ["click_method"] = EnumStringProperty(
                    "Click implementation: auto (default), accessibility, app_post, stealth, sky_click, global, or hardware. Accessibility requires element_index. Windows supports app_post (100% background HWND messages with activation spoofing), stealth (~40ms micro-swap & focus/cursor restore for games), and global/hardware for DirectInput/DirectX games.",
                    ["auto", "accessibility", "app_post", "stealth", "sky_click", "global", "hardware"]),
                ["humanize"] = HumanizeProperty("Optional biomechanical humanization profile: 'none' (default), 'subtle', 'natural', 'fast', or boolean true/false."),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture for fast batching. Also allows coordinate-only clicks without a prior get_app_state call. Defaults to false.")
            }, ["app"])
        };

    public static ToolDefinition BuildMoveMouse() =>
        new()
        {
            Name = "move_mouse",
            Description = "Move the mouse cursor to coordinates (x, y) in any of the 6 coordinate_space modes for hover detection, or inject pure RawInput relative motion (delta_x, delta_y) via SendInput(MOUSEEVENTF_MOVE) for 3D FPS/TPS/RPG camera rotation. Defaults to skip_snapshot=true. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional app name, window title, numeric PID, or 'pid:<id>' (required for window/client x/y or app_post; optional for 3D camera delta_x/delta_y)."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["x"] = NumberProperty("Target X coordinate in the selected coordinate_space."),
                ["y"] = NumberProperty("Target Y coordinate in the selected coordinate_space."),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame for absolute x/y: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["delta_x"] = NumberProperty("Relative horizontal motion in pixels (SendInput MOUSEEVENTF_MOVE without MOUSEEVENTF_ABSOLUTE for 3D camera rotation)."),
                ["delta_y"] = NumberProperty("Relative vertical motion in pixels (SendInput MOUSEEVENTF_MOVE without MOUSEEVENTF_ABSOLUTE for 3D camera rotation)."),
                ["steps"] = BoundedIntegerProperty("Number of smooth error-accumulating interpolation steps (1..240). Defaults to 1.", 1, 240),
                ["duration_ms"] = BoundedIntegerProperty("Total interpolation duration in milliseconds (0..5000). Defaults to 0.", 0, 5000),
                ["method"] = EnumStringProperty("Movement delivery method: hardware (default for delta_x/delta_y), global, auto, stealth, or app_post.", ["hardware", "global", "auto", "stealth", "app_post"]),
                ["humanize"] = HumanizeProperty("Optional biomechanical humanization profile (Minimum-Jerk + monitor-clamped Cubic Bezier, 0px final error): 'none', 'subtle', 'natural', 'fast', or boolean."),
                ["skip_snapshot"] = BooleanProperty("Skips post-action UIA tree rebuild and screenshot capture. Defaults to true for sub-millisecond movement.")
            }, [])
        };

    public static ToolDefinition BuildFollowTrajectory() =>
        new()
        {
            Name = "follow_trajectory",
            Description = "Play a continuous 60Hz-120Hz cursor trajectory (1..2400 timed waypoints up to 60s) scheduled against a monotonic QPC epoch with zero cumulative drift and optional hold_button auto-release safety. Designed for real-time tracking, rhythm/QTE paths, and anti-macro moving targets. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>' (required for 'client'/'window' coordinate_space or 'app_post'/'stealth' method)."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["waypoints"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = 2400,
                    ["description"] = "Ordered list of waypoints. Each item may be {x, y, t_ms?, button_state?} or [x, y] / [x, y, t_ms].",
                    ["items"] = new Dictionary<string, object?> { ["additionalProperties"] = true }
                },
                ["interval_ms"] = NumberProperty("Default cadence in milliseconds when waypoints omit t_ms (0..5000). Defaults to 16.6667 (60Hz)."),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["method"] = EnumStringProperty("Delivery method: hardware (default), global, stealth, app_post, or auto.", ["hardware", "global", "stealth", "app_post", "auto"]),
                ["mouse_button"] = EnumStringProperty("Mouse button when hold_button or per-waypoint button_state is used. Defaults to left.", ["left", "right", "middle"]),
                ["hold_button"] = BooleanProperty("If true, holds mouse_button down at waypoint 0 and guarantees release at completion or error. Defaults to false."),
                ["humanize"] = HumanizeProperty("Explicit per-call humanize profile ('none' default; does not inherit global config unless specified here)."),
                ["skip_snapshot"] = BooleanProperty("Skips post-trajectory UIA/screenshot rebuild. Defaults to true.")
            }, ["waypoints"])
        };

    public static ToolDefinition BuildExecuteTimeslices() =>
        new()
        {
            Name = "execute_timeslices",
            Description = "Execute a stateful, QPC-scheduled multi-input timeslice matrix (1..600 slices, 8..1000ms per slice, <= 30s batch cap) with Set-Diff chord continuity (zero redundant KEYUP/KEYDOWN), sub-slice tap pulses, zero-remainder SplitEvenly 3D camera deltas, 2D pointer placement in any of 6 coordinate_space modes, non-blocking post-ActionLock handoff_grace_ms continuity, PID-aware FocusInterlock, ensure_fresh_after_focus, and Ctrl+F12 PanicBrake safety. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>'. Omit (with pid omitted) for global desktop mode."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["method"] = EnumStringProperty("Input delivery method: hardware (default), global, stealth, app_post, or auto.", ["hardware", "global", "stealth", "app_post", "auto"]),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame when slices specify 2D (x, y): 'client' (default when targeting an app/pid), 'window', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["slice_ms"] = BoundedNumberProperty("Default slice duration in milliseconds (8.0..1000.0). Defaults to 33.3333 (30Hz).", 8.0, 1000.0),
                ["tap_ms"] = NumberProperty("Optional default intra-slice tap pulse duration in milliseconds (1.0..slice_ms-2.5; defaults to min(16.0, dur*0.5) on hardware or 0 on app_post)."),
                ["total_delta_x"] = NumberProperty("Optional batch-wide relative horizontal 3D camera motion distributed across all slices via zero-remainder SplitEvenly (mutually exclusive with per-slice delta_x/delta_y and x/y)."),
                ["total_delta_y"] = NumberProperty("Optional batch-wide relative vertical 3D camera motion distributed across all slices via zero-remainder SplitEvenly (mutually exclusive with per-slice delta_x/delta_y and x/y)."),
                ["focus_policy"] = EnumStringProperty("External foreground focus loss policy when targeting an app/pid: 'abort' (default, returns 409 focus_lost) or 'pause_and_resume' (releases holds, polls at 16ms, shifts QPC epoch, and re-asserts holds on regain).", ["abort", "pause_and_resume"]),
                ["focus_timeout_ms"] = BoundedIntegerProperty("Cumulative focus wait budget in milliseconds for 'pause_and_resume' (100..30000, runtime-clamped so total ActionLock residency <= 30000ms). Defaults to 5000.", 100, 30000),
                ["allow_same_pid"] = BooleanProperty("Treat child/popup/modal windows owned by the same target PID as focused. Defaults to true."),
                ["ensure_fresh_after_focus"] = BooleanProperty("If true, actively pumps dominant-monitor DXGI SurfaceFrameGeneration up to 80ms after foreground activation or focus regain before slice injection. Defaults to false."),
                ["handoff_grace_ms"] = BoundedIntegerProperty("Post-ActionLock hold retention grace window in milliseconds (0..2000) for zero-gap cross-batch combo continuity (0 releases all holds immediately). Defaults to 100.", 0, 2000),
                ["handoff_release_keys"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["description"] = "Optional list of held tokens to release immediately at batch completion while retaining remaining holds across handoff_grace_ms.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "string" }
                },
                ["skip_snapshot"] = BooleanProperty("Skips post-batch UIA tree rebuild and screenshot capture. Defaults to true."),
                ["slices"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = 600,
                    ["description"] = "Ordered list of 1..600 timeslice step objects: {hold?: string[], tap?: string[], delta_x?: number, delta_y?: number, x?: number, y?: number, wheel_delta?: number, hwheel_delta?: number, duration_ms?: 8..1000, tap_ms?: number}. Mouse buttons use 'lmb'/'rmb'/'mmb'; 'left'/'right'/'up'/'down' are strictly Arrow keys.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = true }
                }
            }, ["slices"])
        };

    public static ToolDefinition BuildProbeScreen() =>
        new()
        {
            Name = "probe_screen",
            Description = "Sub-millisecond UIA-less game perception sensor. Captures a single tight bounding box without PNG/JPEG/Base64 encoding and computes RGB point matches, 64-bit FNV-1a region hashes, color match ratios, cursor telemetry, and matching-pixel center-of-mass (centroidX, centroidY) in the requested coordinate_space. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>'. Omit to probe a display directly."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["display"] = StringProperty("Display index ('1', '2', ...) or 'all' when app/pid is omitted. Defaults to '1'."),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["include_cursor"] = BooleanProperty("Include structured cursor state telemetry in the probe result. Defaults to true."),
                ["points"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["maxItems"] = 256,
                    ["description"] = "Up to 256 pixel sample points: {x, y, label?, expected_hex?, tolerance? (0..255, default 16), negate?}.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = true }
                },
                ["regions"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["maxItems"] = 32,
                    ["description"] = "Up to 32 rectangular regions: {x, y, width, height, label?, target_hex?, tolerance? (0..255, default 24)} returning fnv1aHash, matchRatio, and centroidX/centroidY.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = true }
                },
                ["ensure_fresh_after_focus"] = BooleanProperty("If true, actively pumps DXGI SurfaceFrameGeneration up to 80ms after a recent foreground switch so a newly composited frame is probed. Defaults to false.")
            }, [])
        };

    public static ToolDefinition BuildWaitFor() =>
        new()
        {
            Name = "wait_for",
            Description = "Synchronous 120Hz low-level pixel/hash/centroid signal reflex engine. Polls point colors, 64-bit FNV-1a region hash changes ('initial' or '0x...'), or target-color match thresholds outside ActionLock and optionally fires an immediate (<2ms) in-process on_match reaction (supporting @centroid / @centroid:<label> coordinate binding). Returns matched:false, timedOut:true without error on normal timeout. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>'."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["display"] = StringProperty("Display index ('1', '2', ...) or 'all' when app/pid is omitted. Defaults to '1'."),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["points"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["maxItems"] = 256,
                    ["description"] = "Pixel conditions: {x, y, expected_hex, tolerance? (0..255), negate?, label?}.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = true }
                },
                ["regions"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["maxItems"] = 32,
                    ["description"] = "Region conditions: {x, y, width, height, label?, target_hex?, tolerance?, min_match_count?, min_match_ratio?, changed_from_hash? ('initial' or '0x...')}.",
                    ["items"] = new Dictionary<string, object?> { ["type"] = "object", ["additionalProperties"] = true }
                },
                ["poll_hz"] = BoundedIntegerProperty("Polling frequency in Hz (1..240). Defaults to 120.", 1, 240),
                ["timeout_ms"] = BoundedIntegerProperty("Maximum wait duration in milliseconds (10..60000). Defaults to 5000.", 10, 60000),
                ["match_mode"] = EnumStringProperty("Logical aggregation across predicates: 'all' (default) or 'any'.", ["all", "any"]),
                ["consecutive_hits"] = BoundedIntegerProperty("Consecutive matching polls required before triggering (1..10). Defaults to 1.", 1, 10),
                ["on_match"] = new Dictionary<string, object?>
                {
                    ["type"] = "object",
                    ["description"] = "Optional immediate (<2ms) reaction on match: {type: 'click'|'move_mouse'|'press_key'|'drag'|'scroll'|'batch_actions'|'execute_timeslices'|'release_inputs', target?: '@centroid'|'@centroid:<label>', use_matched_centroid?: bool, offset_x?: number, offset_y?: number, ...}.",
                    ["additionalProperties"] = true
                }
            }, [])
        };

    public static ToolDefinition BuildManageSharedFrame() =>
        new()
        {
            Name = "manage_shared_frame",
            Description = "Start, stop, or inspect the Windows Local\\ zero-copy MemoryMappedFile BGRA32 frame publisher ('TKSM' 64-byte Per-Slot + Global Seqlock Double-Buffer) for <0.05ms Python mmap/numpy and C# real-time vision loops. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["action"] = EnumStringProperty("Stream lifecycle command: 'start', 'stop', or 'status'.", ["start", "stop", "status"]),
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>'."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["display"] = StringProperty("Display index ('1', '2', ...) when app/pid is omitted. Defaults to '1'."),
                ["client_only"] = BooleanProperty("Capture pure game client canvas excluding titlebar/DWM borders when targeting an app. Defaults to true."),
                ["region_x"] = NumberProperty("Optional ROI X offset."),
                ["region_y"] = NumberProperty("Optional ROI Y offset."),
                ["region_width"] = NumberProperty("Optional ROI width (> 0)."),
                ["region_height"] = NumberProperty("Optional ROI height (> 0)."),
                ["max_fps"] = BoundedIntegerProperty("Maximum publish rate in FPS (1..240). Defaults to 60.", 1, 240),
                ["only_on_change"] = BooleanProperty("Skip publishing duplicate static frames via 64-bit FNV-1a comparison. Defaults to true."),
                ["owner_pid"] = PositiveIntegerProperty("Optional consumer PID; stream auto-stops within 250ms if owner_pid exits.")
            }, ["action"])
        };

    public static ToolDefinition BuildDrag() =>
        new()
        {
            Name = "drag",
            Description = "Drag from one point to another using coordinates in any of 6 coordinate_space modes ('window', 'client', 'screen', 'image', 'normalized', 'vlm1000') and background app_post or smooth physical hardware/stealth SendInput dragging for game inventories and maps. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["from_x"] = NumberProperty("Start X coordinate"),
                ["from_y"] = NumberProperty("Start Y coordinate"),
                ["to_x"] = NumberProperty("End X coordinate"),
                ["to_y"] = NumberProperty("End Y coordinate"),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["duration_ms"] = BoundedIntegerProperty("Total drag duration in milliseconds (0..10000). Defaults to 80.", 0, 10000),
                ["drag_method"] = EnumStringProperty("Drag delivery method: auto (default), app_post, stealth, global, or hardware.", ["auto", "app_post", "stealth", "global", "hardware"]),
                ["humanize"] = HumanizeProperty("Optional biomechanical humanization profile: 'none', 'subtle', 'natural', 'fast', or boolean."),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture for fast batching. Defaults to false.")
            }, ["app", "from_x", "from_y", "to_x", "to_y"])
        };

    public static ToolDefinition BuildQuery() =>
        new()
        {
            Name = "query",
            Description = "Search an app's accessibility hierarchy for matching elements without capturing a screenshot or rendering the full accessibility tree. Returns matching element indexes that can be used with click, set_value, select_text, scroll, and perform_secondary_action. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["text"] = StringProperty("Match against element title, label, value, or identifier. Case-insensitive substring by default."),
                ["role"] = StringProperty("Match against accessibility role or control type (for example Button, TextField, Edit, CheckBox). Case-insensitive substring by default."),
                ["exact"] = BooleanProperty("Require exact case-insensitive matches for text and role instead of substring matches. Defaults to false."),
                ["limit"] = BoundedIntegerProperty("Maximum matching elements to return. Defaults to 20, maximum 100.", 1, 100),
                ["max_nodes"] = BoundedIntegerProperty("Maximum accessibility nodes to inspect before stopping. Defaults to 500, maximum 5000.", 1, 5000),
                ["window_id"] = PositiveIntegerProperty("Optional window handle/ID to scope the search to a specific window.")
            }, ["app"])
        };

    public static ToolDefinition BuildGetAppState() =>
        new()
        {
            Name = "get_app_state",
            Description = "Get the state of an already running app's key window and return a screenshot (full window, client_only game canvas, or optional ROI sub-region), window/client bounds, image/capture geometry, cursor state, and accessibility tree. This must be called once per assistant turn before interacting with the app. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["text_limit"] = TextLimitProperty("Maximum text characters to return. Use \"max\" for full text. Defaults to 500."),
                ["max_tree_nodes"] = PositiveIntegerProperty("Maximum accessibility tree nodes to render. Defaults to 1200."),
                ["max_tree_depth"] = PositiveIntegerProperty("Maximum accessibility tree depth to render. Defaults to 64."),
                ["include_ax"] = BooleanProperty("Include the accessibility tree, visible text, focused element, and element index cache. Defaults to true."),
                ["include_screenshot"] = BooleanProperty("If false, skips window screenshot capture and returns only the accessibility tree and element coordinates. Defaults to true."),
                ["include_cursor"] = BooleanProperty("Include structured cursor state telemetry in the snapshot. Defaults to true."),
                ["draw_cursor"] = BooleanProperty("Composite the current OS cursor icon onto the returned screenshot image. Defaults to false."),
                ["capture_backend"] = EnumStringProperty(
                    "Capture backend override: 'auto' (default), 'wgc' (Windows Graphics Capture), 'dxgi' (Desktop Duplication), or 'print_window'.",
                    CaptureBackends),
                ["coordinate_space"] = EnumStringProperty(
                    "Optional coordinate reference frame hint: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["client_only"] = BooleanProperty("If true, captures only the pure client canvas area (excluding title bar and DWM borders) and sets default coordinateSpace to 'client'. Defaults to false."),
                ["window_placement"] = EnumStringProperty(
                    "Window placement policy for this observation: keep (default), agent_display, or restore.",
                    ["keep", "agent_display", "restore"]),
                ["region_x"] = NumberProperty("Optional window/client-relative ROI X coordinate in pixels (requires region_y, region_width, region_height)."),
                ["region_y"] = NumberProperty("Optional window/client-relative ROI Y coordinate in pixels (requires region_x, region_width, region_height)."),
                ["region_width"] = NumberProperty("Optional window/client-relative ROI width in pixels (> 0)."),
                ["region_height"] = NumberProperty("Optional window/client-relative ROI height in pixels (> 0)."),
                ["ensure_fresh_after_focus"] = BooleanProperty("If true, actively pumps DXGI SurfaceFrameGeneration up to 80ms after a foreground switch so a fresh frame is captured. Defaults to false.")
            }, ["app"])
        };

    public static ToolDefinition BuildListApps() =>
        new()
        {
            Name = "list_apps",
            Description = "List the apps on this computer. Returns the set of apps that are currently running, as well as any that have been used in the last 14 days, including details on usage frequency. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new(), [])
        };

    public static ToolDefinition BuildPerformSecondaryAction() =>
        new()
        {
            Name = "perform_secondary_action",
            Description = "Invoke a secondary accessibility action exposed by an element. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["element_index"] = StringProperty("Element identifier"),
                ["action"] = StringProperty("Secondary accessibility action name"),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture. Defaults to false.")
            }, ["app", "element_index", "action"])
        };

    public static ToolDefinition BuildPressKey() =>
        new()
        {
            Name = "press_key",
            Description = "Press, hold down, or release a key or key-combination on the keyboard, including modifier, navigation, and game movement keys.\n  - Supports xdotool's `key` syntax (\"a\", \"Return\", \"Tab\", \"super+c\", \"Up\", \"KP_0\").\n  - Supports stateful key_state ('tap', 'down', 'up'), hold_ms, and repeat. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["key"] = StringProperty("Key or key-combination to press"),
                ["key_method"] = EnumStringProperty(
                    "Keyboard delivery implementation: auto (default), app_post, stealth, sky_key, global, or hardware.",
                    ["auto", "app_post", "stealth", "sky_key", "global", "hardware"]),
                ["key_state"] = EnumStringProperty("Key state transition: tap (default), down (hold with auto-release safety TTL), or up (release).", ["tap", "down", "up"]),
                ["action"] = EnumStringProperty("Alias for key_state: tap, down, or up.", ["tap", "down", "up"]),
                ["hold_ms"] = BoundedIntegerProperty("Hold duration in ms for 'tap', or max auto-release safety TTL in ms when key_state is 'down' (0..60000, default 30000 for 'down').", 0, 60000),
                ["repeat"] = BoundedIntegerProperty("Number of key taps when key_state is 'tap' (1..100). Defaults to 1.", 1, 100),
                ["repeat_interval_ms"] = BoundedIntegerProperty("Interval in milliseconds between repeated taps (0..5000). Defaults to 15.", 0, 5000),
                ["humanize"] = HumanizeProperty("Optional biomechanical dwell/interval jitter profile: 'none', 'subtle', 'natural', 'fast', or boolean."),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture for fast batching. Also allows pressing keys without a prior get_app_state call. Defaults to false.")
            }, ["app", "key"])
        };

    public static ToolDefinition BuildBatchActions() =>
        new()
        {
            Name = "batch_actions",
            Description = "Execute a sequence of up to 200 input/wait steps (press_key, click, move_mouse, follow_trajectory, type_text, scroll, drag, wait, release_inputs) inside a single in-process ActionLock with zero IPC/HTTP roundtrip overhead and automatic panic-release safety on error. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional default target app or 'pid:<id>' for steps that omit 'app'."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["steps"] = new Dictionary<string, object?>
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["maxItems"] = 200,
                    ["description"] = "Ordered list of step objects. Each step specifies 'type' (or 'action'): press_key, click, move_mouse, follow_trajectory, type_text, scroll, drag, wait (with 'ms' 0..30000), or release_inputs.",
                    ["items"] = new Dictionary<string, object?>
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = true
                    }
                },
                ["humanize"] = HumanizeProperty("Optional default humanize profile propagated to steps that omit 'humanize'."),
                ["stop_on_error"] = BooleanProperty("Stop executing remaining steps immediately if a step fails. Defaults to true."),
                ["release_on_error"] = BooleanProperty("Automatically release all held keys and mouse buttons if a step fails. Defaults to true."),
                ["skip_snapshot"] = BooleanProperty("Skip final UIA/screenshot rebuild after sequence completes. Defaults to true for game combos.")
            }, ["steps"])
        };

    public static ToolDefinition BuildReleaseInputs() =>
        new()
        {
            Name = "release_inputs",
            Description = "Immediately release all held keyboard keys, held mouse buttons, and stuck hardware modifiers tracked by ActiveInputTracker. Safe emergency panic-release tool. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new(), [])
        };

    public static ToolDefinition BuildScroll() =>
        new()
        {
            Name = "scroll",
            Description = "Scroll an element by index or at coordinates (x, y) in any of 6 coordinate_space modes ('window', 'client', 'screen', 'image', 'normalized', 'vlm1000') in a direction by a number of pages, supporting UIA, background app_post, or hardware wheel SendInput for 3D camera zoom and game inventories. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["direction"] = StringProperty("Scroll direction: up, down, left, or right"),
                ["element_index"] = StringProperty("Optional element identifier (required unless x and y coordinates are provided)"),
                ["x"] = NumberProperty("Optional X coordinate for coordinate-based wheel scrolling"),
                ["y"] = NumberProperty("Optional Y coordinate for coordinate-based wheel scrolling"),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame for x/y: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["image_width"] = PositiveIntegerProperty("Optional explicit screenshot width in pixels when coordinate_space='image'."),
                ["image_height"] = PositiveIntegerProperty("Optional explicit screenshot height in pixels when coordinate_space='image'."),
                ["pages"] = NumberProperty("Number of pages to scroll. Fractional values are supported. Defaults to 1"),
                ["scroll_method"] = EnumStringProperty("Scroll delivery method: auto (default), app_post, stealth, global, or hardware (SendInput MOUSEEVENTF_WHEEL/HWHEEL).", ["auto", "app_post", "stealth", "global", "hardware"]),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture. Defaults to false.")
            }, ["app", "direction"])
        };

    public static ToolDefinition BuildSetValue() =>
        new()
        {
            Name = "set_value",
            Description = "Set the value of a settable accessibility element. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["element_index"] = StringProperty("Element identifier"),
                ["value"] = StringProperty("Value to assign"),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture. Defaults to false.")
            }, ["app", "element_index", "value"])
        };

    public static ToolDefinition BuildSelectText() =>
        new()
        {
            Name = "select_text",
            Description = "Select text or place the insertion cursor in a text accessibility element by matching text with optional prefix/suffix disambiguation. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["element_index"] = StringProperty("Text element identifier"),
                ["text"] = StringProperty("Exact text to locate inside the target element"),
                ["prefix"] = StringProperty("Optional exact text immediately preceding the target text to disambiguate repeated matches"),
                ["suffix"] = StringProperty("Optional exact text immediately following the target text to disambiguate repeated matches"),
                ["selection"] = EnumStringProperty(
                    "Selection behavior: text selects the matched text (default), cursor_before places the cursor before it, and cursor_after places the cursor after it.",
                    ["text", "cursor_before", "cursor_after"]),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture. Defaults to false.")
            }, ["app", "element_index", "text"])
        };

    public static ToolDefinition BuildTypeText() =>
        new()
        {
            Name = "type_text",
            Description = "Type literal text using ultra-fast batched keyboard input. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty(AppDesc),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["text"] = StringProperty("Literal text to type"),
                ["key_method"] = EnumStringProperty(
                    "Keyboard delivery implementation: auto (default), app_post, stealth, sky_key, global, or hardware.",
                    ["auto", "app_post", "stealth", "sky_key", "global", "hardware"]),
                ["humanize"] = HumanizeProperty("Optional biomechanical inter-key timing jitter profile: 'none', 'subtle', 'natural', 'fast', or boolean."),
                ["skip_snapshot"] = BooleanProperty("If true, skips post-action UIA tree rebuild and screenshot capture for fast batching. Also allows typing text without a prior get_app_state call. Defaults to false.")
            }, ["app", "text"])
        };

    public static ToolDefinition BuildGetClipboard() =>
        new()
        {
            Name = "get_clipboard",
            Description = "Get the current text or image content from the Windows clipboard. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["format"] = EnumStringProperty("Clipboard format to retrieve: text, image, or all. Defaults to text.", ["text", "image", "all"])
            }, [])
        };

    public static ToolDefinition BuildSetClipboard() =>
        new()
        {
            Name = "set_clipboard",
            Description = "Set text or image content to the Windows clipboard, with optional automatic paste (Ctrl+V) into the active window. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["text"] = StringProperty("Text to write to the clipboard"),
                ["image_base64"] = StringProperty("Base64 encoded image to write to the clipboard"),
                ["paste"] = BooleanProperty("If true, automatically inject Ctrl+V keystroke into active window after setting clipboard")
            }, [])
        };

    public static ToolDefinition BuildManageWindow() =>
        new()
        {
            Name = "manage_window",
            Description = "Manage a window's state, focus, position, or size. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Process name or window title to target"),
                ["pid"] = IntegerProperty("Explicit PID of the target process"),
                ["action"] = EnumStringProperty("Window action to perform", ["focus", "minimize", "maximize", "restore", "move", "resize"]),
                ["x"] = NumberProperty("Target X coordinate for move/resize"),
                ["y"] = NumberProperty("Target Y coordinate for move/resize"),
                ["width"] = NumberProperty("Target width for resize"),
                ["height"] = NumberProperty("Target height for resize"),
                ["ensure_fresh_after_focus"] = BooleanProperty("If true on 'focus' or 'restore', actively pumps dominant-monitor DXGI SurfaceFrameGeneration up to 80ms after activation and returns fresh_frame_acquired. Defaults to false.")
            }, ["action"])
        };

    public static ToolDefinition BuildCaptureScreen() =>
        new()
        {
            Name = "capture_screen",
            Description = "Capture the full multi-monitor virtual desktop, a specific display by index, or an ultra-fast ROI sub-rectangle (x, y, width, height) for game HUDs/HP bars/minimaps, with image/capture geometry and cursor telemetry. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["display"] = StringProperty("Display identifier: 'all' for full virtual desktop, or '1', '2', etc. for specific display index. Defaults to 'all'."),
                ["x"] = NumberProperty("Optional ROI X offset relative to target display (requires y, width, height)."),
                ["y"] = NumberProperty("Optional ROI Y offset relative to target display (requires x, width, height)."),
                ["width"] = NumberProperty("Optional ROI width in pixels (> 0, requires x, y, height)."),
                ["height"] = NumberProperty("Optional ROI height in pixels (> 0, requires x, y, width)."),
                ["coordinate_space"] = EnumStringProperty(
                    "Optional coordinate reference frame hint: 'window', 'client', 'screen', 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces),
                ["format"] = EnumStringProperty("Optional image format override: png or jpg.", ["png", "jpg", "jpeg"]),
                ["max_dimension"] = BoundedIntegerProperty("Optional maximum long-edge dimension override (>= 64).", 64, 16384),
                ["include_cursor"] = BooleanProperty("Include structured cursor state telemetry in the snapshot. Defaults to true."),
                ["draw_cursor"] = BooleanProperty("Composite the current OS cursor icon onto the returned screenshot image. Defaults to false."),
                ["capture_backend"] = EnumStringProperty(
                    "Capture backend override: 'auto' (default), 'wgc', 'dxgi', or 'print_window'.",
                    CaptureBackends),
                ["ensure_fresh_after_focus"] = BooleanProperty("If true, actively pumps DXGI SurfaceFrameGeneration up to 80ms after a recent foreground switch so a fresh frame is captured. Defaults to false.")
            }, [])
        };

    public static ToolDefinition BuildLaunchApp() =>
        new()
        {
            Name = "launch_app",
            Description = "Launch an application safely without invoking a command shell. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["path"] = StringProperty("Executable file path or command to launch"),
                ["args"] = StringProperty("Command-line arguments"),
                ["working_dir"] = StringProperty("Working directory for the process")
            }, ["path"])
        };

    public static ToolDefinition BuildCloseApp() =>
        new()
        {
            Name = "close_app",
            Description = "Close an application gracefully with WM_CLOSE, with fallback to forceful termination after a timeout. This tool is part of plugin `Computer Use`.",
            Annotations = DefaultAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Process name or window title to target"),
                ["pid"] = IntegerProperty("Explicit PID of the target process"),
                ["force"] = BooleanProperty("If true, immediately kills the process tree. Defaults to false (graceful WM_CLOSE)."),
                ["timeout_ms"] = IntegerProperty("Graceful close timeout in milliseconds before force kill. Defaults to 3000.")
            }, [])
        };

    public static ToolDefinition BuildGetCursorState() =>
        new()
        {
            Name = "get_cursor_state",
            Description = "Query the current OS cursor position, visibility, suppression, icon shape, hotspot, clip bounds, pointer mode ('ui', 'locked3d', or 'hidden'), and projected coordinates in any of 6 coordinate_space modes without taking a screenshot. This tool is part of plugin `Computer Use`.",
            Annotations = ReadOnlyAnnotations(),
            InputSchema = ObjectSchema(new()
            {
                ["app"] = StringProperty("Optional target app name, window title, numeric PID, or 'pid:<id>' for window/client-relative projection and insideTarget evaluation."),
                ["pid"] = PositiveIntegerProperty(PidDesc),
                ["display"] = StringProperty("Optional display index ('1', '2', ...) or 'all' when app/pid is omitted."),
                ["coordinate_space"] = EnumStringProperty(
                    "Coordinate reference frame for projected x/y: 'window', 'client' (default when targeting an app/pid), 'screen' (default when no app/pid), 'image', 'normalized', or 'vlm1000'.",
                    SixCoordinateSpaces)
            }, [])
        };

    public static Dictionary<string, object?> ObjectSchema(Dictionary<string, object?> properties, List<string> required)
    {
        var schema = new Dictionary<string, object?>
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }
        return schema;
    }

    public static Dictionary<string, object?> StringProperty(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    public static Dictionary<string, object?> NumberProperty(string description) =>
        new() { ["type"] = "number", ["description"] = description };

    public static Dictionary<string, object?> IntegerProperty(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    public static Dictionary<string, object?> PositiveIntegerProperty(string description) =>
        new() { ["type"] = "integer", ["minimum"] = 1, ["description"] = description };

    public static Dictionary<string, object?> BoundedIntegerProperty(string description, int minimum, int maximum) =>
        new() { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = maximum, ["description"] = description };

    public static Dictionary<string, object?> BoundedNumberProperty(string description, double minimum, double maximum) =>
        new() { ["type"] = "number", ["minimum"] = minimum, ["maximum"] = maximum, ["description"] = description };

    public static Dictionary<string, object?> EnumStringProperty(string description, List<string> values) =>
        new() { ["type"] = "string", ["enum"] = values, ["description"] = description };

    public static Dictionary<string, object?> BooleanProperty(string description) =>
        new() { ["type"] = "boolean", ["description"] = description };

    public static Dictionary<string, object?> HumanizeProperty(string description) =>
        new()
        {
            ["anyOf"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = "boolean" },
                new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new List<string> { "none", "subtle", "natural", "fast" } }
            },
            ["description"] = description
        };

    public static Dictionary<string, object?> TextLimitProperty(string description) =>
        new()
        {
            ["anyOf"] = new List<object?>
            {
                new Dictionary<string, object?> { ["type"] = "integer", ["minimum"] = 1 },
                new Dictionary<string, object?> { ["type"] = "string", ["enum"] = new List<string> { "max" } }
            },
            ["description"] = description
        };
}
