using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TerkirdoComputer.Core;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest.Endpoints;

internal static class OsAndDaemonEndpoints
{
    public static void Map(
        WebApplication app,
        TokenManager tokenManager,
        DaemonRuntimeState runtimeState,
        Func<int> getActiveWsSessionCount,
        int port,
        bool allowRemote)
    {
        // --- Public Endpoints ---
        app.MapGet("/health", (HttpContext context) =>
        {
            string requestHost = context.Request.Host.Host;
            string resolvedUrl = (string.Equals(requestHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "[::1]", StringComparison.OrdinalIgnoreCase))
                ? $"http://127.0.0.1:{port}"
                : $"http://{requestHost}:{port}";

            return Results.Ok(new
            {
                status = runtimeState.IsDraining ? "draining" : "healthy",
                state = runtimeState.State.ToString().ToLowerInvariant(),
                version = BuildInfo.Version,
                runtime = "TerkirdoComputer .NET 10 Pure Real-Time I/O Dual-Mode Daemon",
                activePort = port,
                activeUrl = resolvedUrl,
                discoveryPort = RestServer.DiscoveryPort,
                allowRemote = allowRemote,
                instanceId = runtimeState.InstanceId,
                timestamp = DateTime.UtcNow
            });
        });

        app.MapGet("/discover", (HttpContext context) =>
        {
            string requestHost = context.Request.Host.Host;
            string resolvedUrl = (string.Equals(requestHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "[::1]", StringComparison.OrdinalIgnoreCase))
                ? $"http://127.0.0.1:{port}"
                : $"http://{requestHost}:{port}";

            return Results.Ok(new
            {
                service = "TerkirdoComputer",
                version = BuildInfo.Version,
                status = "ready",
                activePort = port,
                activeUrl = resolvedUrl,
                discoveryPort = RestServer.DiscoveryPort,
                allowRemote = allowRemote,
                handoff = new
                {
                    description = "Port 5005 is the well-known discovery and handoff gateway. Route all desktop CUA operations to activeUrl.",
                    target = resolvedUrl,
                    tokenPath = tokenManager.TokenFilePath
                },
                endpoints = new
                {
                    health = "/health",
                    swagger = "/swagger",
                    openapi = "/openapi.json",
                    apps = "/api/apps",
                    actions = "/api/actions",
                    trajectory = "/api/actions/trajectory",
                    timeslices = "/api/actions/timeslices",
                    visionProbe = "/api/vision/probe",
                    visionWait = "/api/vision/wait",
                    visionCursor = "/api/vision/cursor",
                    sharedFrame = "/api/vision/shared-frame",
                    daemonStatus = "/api/daemon/status",
                    daemonStop = "/api/daemon/stop",
                    wsControl = "/ws/control"
                },
                timestamp = DateTime.UtcNow
            });
        });

        app.MapGet("/api/discover", () => Results.Redirect("/discover"));

        app.MapGet("/openapi.json", () => Results.Content(SwaggerDocHelper.GetOpenApiJson(port), "application/json"));
        app.MapGet("/swagger", () => Results.Content(SwaggerDocHelper.GetSwaggerHtml(), "text/html"));
        app.MapGet("/swagger/index.html", () => Results.Content(SwaggerDocHelper.GetSwaggerHtml(), "text/html"));

        // --- Diagnostics ---
        app.MapGet("/api/doctor", () =>
        {
            int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSCREEN);
            int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSCREEN);
            bool dxgi = ScreenCapture.IsDxgiSupported();
            bool elevated = NativeMethods.IsProcessElevated(System.Diagnostics.Process.GetCurrentProcess().Handle);

            return Results.Ok(new
            {
                version = BuildInfo.Version,
                elevation = elevated ? "Elevated (Administrator)" : "Standard User",
                resolution = $"{width}x{height}",
                dxgiAvailable = dxgi,
                framework = ".NET 10.0 (Native C#)",
                uipiDefense = true
            });
        });

        // --- Daemon Lifecycle Control (Loopback + Bearer Authenticated ONLY, NEVER on public auth whitelist) ---
        app.MapGet("/api/daemon/status", (HttpContext httpContext) =>
        {
            if (!RestContractHelpers.IsLoopbackCaller(httpContext))
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.DaemonStopForbidden(
                        "Daemon status endpoint is restricted to local loopback callers even when --allow-remote is enabled.",
                        hint: "Query /api/daemon/status from 127.0.0.1 or ::1."));
            }

            return Results.Ok(runtimeState.BuildStatusPayload(
                activeWsSessions: getActiveWsSessionCount(),
                heldInputs: ActiveInputTracker.ActiveCount));
        });

        app.MapPost("/api/daemon/stop", async (HttpContext httpContext) =>
        {
            if (!RestContractHelpers.IsLoopbackCaller(httpContext))
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.DaemonStopForbidden(
                        "Daemon stop endpoint is restricted to local loopback callers even when --allow-remote is enabled.",
                        hint: "Send POST /api/daemon/stop from 127.0.0.1 or ::1."));
            }

            if (httpContext.Request.Headers.TryGetValue("Origin", out var originValues))
            {
                string rawOrigin = originValues.ToString().Trim();
                if (!string.IsNullOrEmpty(rawOrigin) && !RestContractHelpers.IsLoopbackOrigin(rawOrigin))
                {
                    return RestContractHelpers.ProblemResult(
                        ProblemDetails.DaemonStopForbidden(
                            $"Origin '{rawOrigin}' is not permitted for daemon stop requests.",
                            hint: "Omit the Origin header or use a local loopback origin."));
                }
            }

            if (!httpContext.Request.HasJsonContentType())
            {
                return RestContractHelpers.ProblemResult(new ProblemDetails
                {
                    Type = "urn:terkirdo:error:unsupported-media-type",
                    Title = "Unsupported Media Type",
                    Status = StatusCodes.Status415UnsupportedMediaType,
                    Detail = "POST /api/daemon/stop requires Content-Type: application/json.",
                    Hint = "Send JSON body {\"instanceId\": \"<instanceId>\"} with Content-Type: application/json."
                });
            }

            DaemonStopRequest? req;
            try
            {
                req = await httpContext.Request.ReadFromJsonAsync<DaemonStopRequest>(cancellationToken: httpContext.RequestAborted);
            }
            catch (JsonException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments($"Invalid JSON payload: {ex.Message}"));
            }

            string? providedInstanceId = CoordinateTransform.ResolveStringAlias(
                req?.InstanceIdSnake,
                req?.InstanceId,
                "instance_id",
                "instanceId",
                ignoreCase: false);

            if (string.IsNullOrWhiteSpace(providedInstanceId) ||
                !string.Equals(providedInstanceId.Trim(), runtimeState.InstanceId, StringComparison.Ordinal))
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.DaemonInstanceMismatch(
                        $"Provided instanceId '{providedInstanceId ?? string.Empty}' does not match active daemon instance.",
                        hint: "Read the current instanceId from ~/.terkirdo/serve.json or GET /api/daemon/status."));
            }

            _ = runtimeState.MarkDraining();

            httpContext.Response.StatusCode = StatusCodes.Status202Accepted;
            await httpContext.Response.WriteAsJsonAsync(new
            {
                ok = true,
                accepted = true,
                state = "draining",
                pid = runtimeState.Pid,
                instanceId = runtimeState.InstanceId
            }, CancellationToken.None);
            await httpContext.Response.CompleteAsync();

            _ = Task.Run(() =>
            {
                try
                {
                    app.Lifetime.StopApplication();
                }
                catch
                {
                    // Ignore stop exceptions if already shutting down
                }
            });

            return Results.Empty;
        });

        // --- OS Extensions: Clipboard ---
        app.MapGet("/api/clipboard", (string? format) =>
        {
            try
            {
                var data = ClipboardService.GetClipboard(format ?? "text");
                return Results.Ok(data);
            }
            catch (ClipboardLockedException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.ClipboardLocked(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });

        app.MapPost("/api/clipboard", async (ClipboardSetRequest req) =>
        {
            try
            {
                string? imgBase64 = CoordinateTransform.ResolveStringAlias(
                    req.ImageBase64Snake,
                    req.ImageBase64,
                    "image_base64",
                    "imageBase64",
                    ignoreCase: false);

                return await ActionLock.ExecuteAsync(() =>
                {
                    bool paste = req.Paste ?? false;
                    if (paste)
                    {
                        PanicBrake.EnsureArmedOnActionEntry("set_clipboard");
                        PanicBrake.EnsureNotReservedPanicChord([PanicBrake.VK_CONTROL, 0x56]);
                        _ = ActiveInputTracker.CancelAndDrainPendingHandoff();
                    }
                    var result = ClipboardService.SetClipboard(req.Text, imgBase64, paste);
                    return Results.Ok(result);
                }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (TimesliceValidationException ex)
            {
                return RestContractHelpers.ProblemResult(ex.ToProblemDetails());
            }
            catch (EmergencyStoppedException ex)
            {
                return Results.Json(new TimesliceBatchResult
                {
                    Ok = false,
                    Status = "emergency_stopped",
                    HandoffState = "released",
                    Error = ex.Message
                }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (ClipboardLockedException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.ClipboardLocked(ex.Message));
            }
            catch (TimeoutException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.Timeout(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });

        // --- OS Extensions: Window Management ---
        static async Task<IResult> HandleManageWindowAsync(string? effectiveApp, ManageWindowRequest req, bool requireExplicitTarget)
        {
            if (requireExplicitTarget && string.IsNullOrWhiteSpace(effectiveApp) && !req.Pid.HasValue)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments("Missing target application: specify '\"pid\": <positive-int>' (from GET /api/apps items[i].pid) or '\"app\": \"<name>\"' in the JSON body."));
            }

            if (req.Pid.HasValue && req.Pid.Value <= 0)
            {
                return RestContractHelpers.ProblemResult(
                    ProblemDetails.InvalidArguments($"Invalid pid '{req.Pid.Value}': pid must be a positive integer. Tip: Query GET /api/apps and use items[i].pid, and avoid PowerShell built-in $PID."));
            }

            try
            {
                bool ensureFresh = CoordinateTransform.ResolveAlias(
                    req.EnsureFreshAfterFocusSnake,
                    req.EnsureFreshAfterFocus,
                    "ensure_fresh_after_focus",
                    "ensureFreshAfterFocus") ?? false;

                if (!req.Pid.HasValue && !string.IsNullOrWhiteSpace(effectiveApp))
                {
                    _ = WindowManager.TryParseStrictPidPrefix(effectiveApp, out _);
                }

                return await ActionLock.ExecuteAsync(() =>
                {
                    var result = WindowManager.ManageWindow(effectiveApp, req.Pid, req.Action, req.X, req.Y, req.Width, req.Height, ensureFresh);
                    return Results.Ok(result);
                }, timeoutMs: RestEndpoints.EffectiveActionLockTimeoutMs);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(ex.Message));
            }
            catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception winEx && winEx.NativeErrorCode == 5)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(winEx.Message));
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = req.Pid is > 0 ? $"pid:{req.Pid.Value}" : (effectiveApp ?? "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = req.Pid is > 0 ? $"pid:{req.Pid.Value}" : (effectiveApp ?? "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (TimeoutException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.Timeout(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        }

        app.MapPost("/api/windows/manage", (ManageWindowRequest req) =>
            HandleManageWindowAsync(req.App, req, requireExplicitTarget: true));

        app.MapPost("/api/windows/{app}/manage", (string app, ManageWindowRequest req) =>
            HandleManageWindowAsync(app, req, requireExplicitTarget: false));

        // --- OS Extensions: Process Lifecycle Management ---
        app.MapPost("/api/processes/launch", (ProcessLaunchRequest req) =>
        {
            try
            {
                string? workingDir = CoordinateTransform.ResolveStringAlias(
                    req.WorkingDirSnake,
                    req.WorkingDir,
                    "working_dir",
                    "workingDir",
                    ignoreCase: false);
                var result = ProcessManager.LaunchApp(req.Path, req.Args, workingDir);
                return Results.Ok(result);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(ex.Message));
            }
            catch (ArgumentException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                if (ex.InnerException is System.ComponentModel.Win32Exception winEx && winEx.NativeErrorCode == 5)
                {
                    return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(winEx.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });

        app.MapPost("/api/processes/close", (ProcessCloseRequest req) =>
        {
            try
            {
                int timeoutMs = CoordinateTransform.ResolveAlias(
                    req.TimeoutMsSnake,
                    req.TimeoutMs,
                    "timeout_ms",
                    "timeoutMs") ?? 3000;
                var result = ProcessManager.CloseApp(req.App, req.Pid, req.Force ?? false, timeoutMs);
                return Results.Ok(result);
            }
            catch (CoordinateTransformException ex)
            {
                return RestContractHelpers.ProblemResult(ex.Problem);
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(ex.Message));
            }
            catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception winEx && winEx.NativeErrorCode == 5)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.PrivilegeViolation(winEx.Message));
            }
            catch (ArgumentException ex)
            {
                if (ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase))
                {
                    string target = req.Pid is > 0 ? $"pid:{req.Pid.Value}" : (req.App ?? "unknown");
                    return RestContractHelpers.ProblemResult(ProblemDetails.AppNotFound(target, ex.Message));
                }
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (InvalidOperationException ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InvalidArguments(ex.Message));
            }
            catch (Exception ex)
            {
                return RestContractHelpers.ProblemResult(ProblemDetails.InternalError(ex.Message));
            }
        });
    }
}
