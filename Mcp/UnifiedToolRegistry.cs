using System.Collections.Frozen;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Mcp;

public enum ExecutionKind
{
    ReadOnlyLockFree = 0,
    ActionLocked = 1,
    ProcessLifecycle = 2
}

public sealed record ToolDescriptor(
    string Name,
    IReadOnlyList<string> Aliases,
    ExecutionKind ExecutionKind,
    Func<ToolDefinition> SchemaBuilder,
    Func<ToolHandlers, Dictionary<string, object?>, CancellationToken, ToolCallResult> Handler);

public static class UnifiedToolRegistry
{
    private static readonly ToolDescriptor[] Descriptors =
    [
        new(
            "click",
            [],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildClick,
            static (h, a, _) => h.ClickLocked(a)),
        new(
            "move_mouse",
            ["move-mouse"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildMoveMouse,
            static (h, a, _) => h.MoveMouseLocked(a)),
        new(
            "follow_trajectory",
            ["follow-trajectory", "trajectory"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildFollowTrajectory,
            static (h, a, _) => h.FollowTrajectoryLocked(a)),
        new(
            "execute_timeslices",
            ["execute-timeslices", "timeslices"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildExecuteTimeslices,
            static (h, a, ct) => h.ExecuteTimeslicesLocked(a, ct)),
        new(
            "probe_screen",
            ["probe", "probe-screen"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildProbeScreen,
            static (h, a, _) => h.ProbeScreen(a)),
        new(
            "wait_for",
            ["wait-for"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildWaitFor,
            static (h, a, ct) => h.WaitFor(a, ct)),
        new(
            "manage_shared_frame",
            ["shared_frame", "shared-frame", "manage-shared-frame"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildManageSharedFrame,
            static (h, a, _) => h.ManageSharedFrame(a)),
        new(
            "drag",
            [],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildDrag,
            static (h, a, _) => h.DragLocked(a)),
        new(
            "query",
            ["query_elements", "query-elements"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildQuery,
            static (h, a, _) => h.Query(a)),
        new(
            "get_app_state",
            ["get-app-state"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildGetAppState,
            static (h, a, _) => h.GetAppState(a)),
        new(
            "list_apps",
            ["list-apps"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildListApps,
            static (h, _, _) => h.ListApps()),
        new(
            "perform_secondary_action",
            ["perform-secondary-action", "secondary"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildPerformSecondaryAction,
            static (h, a, _) => h.PerformSecondaryActionLocked(a)),
        new(
            "press_key",
            ["press-key"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildPressKey,
            static (h, a, _) => h.PressKeyLocked(a)),
        new(
            "batch_actions",
            ["batch-actions", "batch"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildBatchActions,
            static (h, a, _) => h.ExecuteBatchLocked(a)),
        new(
            "release_inputs",
            ["release-inputs"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildReleaseInputs,
            static (_, _, _) => ToolHandlers.ReleaseInputs()),
        new(
            "scroll",
            [],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildScroll,
            static (h, a, _) => h.ScrollLocked(a)),
        new(
            "set_value",
            ["set-value"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildSetValue,
            static (h, a, _) => h.SetValueLocked(a)),
        new(
            "select_text",
            ["select-text"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildSelectText,
            static (h, a, _) => h.SelectTextLocked(a)),
        new(
            "type_text",
            ["type-text", "type"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildTypeText,
            static (h, a, _) => h.TypeTextLocked(a)),
        new(
            "get_clipboard",
            ["get-clipboard"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildGetClipboard,
            static (h, a, _) => h.GetClipboard(a)),
        new(
            "set_clipboard",
            ["set-clipboard"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildSetClipboard,
            static (h, a, _) => h.SetClipboardLocked(a)),
        new(
            "manage_window",
            ["manage-window"],
            ExecutionKind.ActionLocked,
            ToolSchemaBuilder.BuildManageWindow,
            static (h, a, _) => h.ManageWindowLocked(a)),
        new(
            "capture_screen",
            ["capture-screen"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildCaptureScreen,
            static (h, a, _) => h.CaptureScreen(a)),
        new(
            "launch_app",
            ["launch-app"],
            ExecutionKind.ProcessLifecycle,
            ToolSchemaBuilder.BuildLaunchApp,
            static (h, a, _) => h.LaunchApp(a)),
        new(
            "close_app",
            ["close-app"],
            ExecutionKind.ProcessLifecycle,
            ToolSchemaBuilder.BuildCloseApp,
            static (h, a, _) => h.CloseApp(a)),
        new(
            "get_cursor_state",
            ["cursor_state", "cursor-state", "get-cursor-state"],
            ExecutionKind.ReadOnlyLockFree,
            ToolSchemaBuilder.BuildGetCursorState,
            static (h, a, _) => h.GetCursorState(a))
    ];

    public static FrozenDictionary<string, ToolDescriptor> ByCanonicalName { get; } = BuildCanonicalMap();

    public static FrozenDictionary<string, ToolDescriptor> ByNameOrAlias { get; } = BuildNameOrAliasMap();

    public static IReadOnlyList<ToolDescriptor> OrderedDescriptors => Descriptors;

    private static FrozenDictionary<string, ToolDescriptor> BuildCanonicalMap()
    {
        var map = new Dictionary<string, ToolDescriptor>(Descriptors.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in Descriptors)
        {
            map.Add(descriptor.Name, descriptor);
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static FrozenDictionary<string, ToolDescriptor> BuildNameOrAliasMap()
    {
        var map = new Dictionary<string, ToolDescriptor>(Descriptors.Length * 3, StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in Descriptors)
        {
            map.Add(descriptor.Name, descriptor);
            foreach (string alias in descriptor.Aliases)
            {
                map.Add(alias, descriptor);
            }
        }
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryGetDescriptor(string? nameOrAlias, out ToolDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(nameOrAlias))
        {
            descriptor = null;
            return false;
        }

        return ByNameOrAlias.TryGetValue(nameOrAlias.Trim(), out descriptor);
    }

    public static bool IsReadOnlyLockFree(string? nameOrAlias) =>
        TryGetDescriptor(nameOrAlias, out var descriptor) &&
        descriptor?.ExecutionKind == ExecutionKind.ReadOnlyLockFree;

    public static bool IsActionLocked(string? nameOrAlias) =>
        TryGetDescriptor(nameOrAlias, out var descriptor) &&
        descriptor?.ExecutionKind == ExecutionKind.ActionLocked;

    public static bool IsProcessLifecycle(string? nameOrAlias) =>
        TryGetDescriptor(nameOrAlias, out var descriptor) &&
        descriptor?.ExecutionKind == ExecutionKind.ProcessLifecycle;

    public static List<ToolDefinition> GetToolDefinitions()
    {
        var definitions = new List<ToolDefinition>(Descriptors.Length);
        foreach (var descriptor in Descriptors)
        {
            definitions.Add(descriptor.SchemaBuilder());
        }
        return definitions;
    }
}
