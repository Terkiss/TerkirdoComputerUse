using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TerkirdoComputer.Core;
using TerkirdoComputer.Mcp;
using TerkirdoComputer.Rest.Endpoints;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest;

internal sealed record RestEndpointHandles(
    DaemonRuntimeState RuntimeState,
    WebSocketControlHub WebSocketHub);

public static class RestEndpoints
{
    internal static int? DefaultActionLockTimeoutMsOverrideForTests { get; set; }

    internal static int EffectiveActionLockTimeoutMs => DefaultActionLockTimeoutMsOverrideForTests ?? 30_000;

    private static string? ExtractQuotedMarkerTarget(string message, string marker)
    {
        int markerIdx = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIdx < 0)
        {
            return null;
        }

        int firstQuote = message.IndexOf('"', markerIdx);
        if (firstQuote < 0)
        {
            return null;
        }

        int secondQuote = message.IndexOf('"', firstQuote + 1);
        return secondQuote > firstQuote
            ? message[(firstQuote + 1)..secondQuote]
            : null;
    }

    public static void MapEndpoints(
        WebApplication app,
        AutomationService automationService,
        TokenManager tokenManager,
        int port,
        bool allowRemote = false)
    {
        _ = MapEndpointsCore(
            app,
            automationService,
            tokenManager,
            port,
            allowRemote,
            runtimeState: null,
            registerDefaultStoppingHook: true);
    }

    internal static RestEndpointHandles MapEndpointsCore(
        WebApplication app,
        AutomationService automationService,
        TokenManager tokenManager,
        int port,
        bool allowRemote = false,
        DaemonRuntimeState? runtimeState = null,
        bool registerDefaultStoppingHook = true)
    {
        var effectiveRuntimeState = runtimeState
            ?? app.Services.GetService<DaemonRuntimeState>()
            ?? new DaemonRuntimeState();

        if (effectiveRuntimeState.State == DaemonLifecycleState.Stopped && registerDefaultStoppingHook)
        {
            effectiveRuntimeState.MarkRunning(port, allowRemote ? "0.0.0.0" : "127.0.0.1", allowRemote);
        }

        var toolHandlers = new ToolHandlers(automationService);
        var wsHub = new WebSocketControlHub(automationService, toolHandlers, allowRemote);
        int activeWsSessions = 0;

        if (registerDefaultStoppingHook)
        {
            app.Lifetime.ApplicationStopping.Register(() =>
            {
                try { _ = SharedFrameStreamService.StopSync(); } catch { }
            });
        }

        // 1. Host Validation & DNS Rebinding Protection Middleware (active only in loopback mode)
        app.Use(async (context, next) =>
        {
            if (!allowRemote)
            {
                string host = context.Request.Host.Host;
                if (!string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        type = "urn:terkirdo:error:forbidden-host",
                        title = "Forbidden Host",
                        status = 403,
                        detail = $"Host '{host}' is not permitted in loopback mode. Launch daemon with --allow-remote to accept external requests."
                    });
                    return;
                }
            }

            await next();
        });

        // 1.25. Draining Middleware (ADR-V23-2): once draining/stopping, reject all non-/health & non-/api/daemon/status
        // requests with HTTP 503 ProblemDetails + Retry-After: 1.
        app.Use(async (context, next) =>
        {
            if (effectiveRuntimeState.IsDraining)
            {
                string path = context.Request.Path.Value ?? string.Empty;
                if (!string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(path, "/api/daemon/status", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Headers["Retry-After"] = "1";
                    await RestContractHelpers.WriteProblemDetailsAsync(
                        context,
                        ProblemDetails.DaemonDraining(
                            "Daemon is draining and shutting down; new requests are rejected.",
                            hint: "Wait for daemon restart or launch a new instance."));
                    return;
                }
            }

            await next();
        });

        // 1.5. WebSocket Pre-Upgrade CSWSH Origin & Query-Token Hygiene Gate (runs BEFORE Auth & AcceptWebSocketAsync)
        app.Use(async (context, next) =>
        {
            string path = context.Request.Path.Value ?? string.Empty;
            if (string.Equals(path, "/ws/control", StringComparison.OrdinalIgnoreCase))
            {
                if (!await WebSocketControlHub.ValidatePreUpgradeSecurityAsync(context, allowRemote))
                {
                    return;
                }
            }

            await next();
        });

        // 2. Authentication Middleware (/api/daemon/* MUST NEVER be on the public whitelist)
        app.Use(async (context, next) =>
        {
            string path = context.Request.Path.Value ?? string.Empty;

            // Public paths: health, swagger, openapi, discover
            if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/discover", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/api/discover", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/openapi.json", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            string? authHeader = context.Request.Headers.Authorization;
            string? customHeader = context.Request.Headers["X-Terkirdo-Token"];

            if (!tokenManager.Validate(authHeader, customHeader))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers["WWW-Authenticate"] = "Bearer";
                await context.Response.WriteAsJsonAsync(new
                {
                    type = "urn:terkirdo:error:unauthorized",
                    title = "Unauthorized",
                    status = 401,
                    detail = "Missing or invalid Bearer authentication token. Provide Authorization: Bearer <token> or X-Terkirdo-Token header."
                });
                return;
            }

            await next();
        });

        // 3. Attach Active Discovery Response Headers
        app.Use(async (context, next) =>
        {
            string requestHost = context.Request.Host.Host;
            string resolvedUrl = (string.Equals(requestHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(requestHost, "[::1]", StringComparison.OrdinalIgnoreCase))
                ? $"http://127.0.0.1:{port}"
                : $"http://{requestHost}:{port}";

            context.Response.Headers["X-Terkirdo-Active-Port"] = port.ToString();
            context.Response.Headers["X-Terkirdo-Active-Url"] = resolvedUrl;
            await next();
        });

        // 3.5. Global RFC 7807 Exception-Boundary & Empty-400 Normalization Middleware (Zero Unhandled Kestrel 500s)
        app.Use(async (context, next) =>
        {
            try
            {
                await next();

                if (!context.Response.HasStarted &&
                    context.Response.StatusCode == StatusCodes.Status400BadRequest &&
                    string.IsNullOrEmpty(context.Response.ContentType))
                {
                    await RestContractHelpers.WriteProblemDetailsAsync(
                        context,
                        ProblemDetails.InvalidArguments(
                            "Malformed request payload or invalid parameter format. Verify JSON syntax and query/route parameter types."));
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.StatusCode = 499;
                }
            }
            catch (Exception ex)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }

                switch (ex)
                {
                    case CoordinateTransformException ctEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ctEx.Problem);
                        break;

                    case TimesliceValidationException tsEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, tsEx.ToProblemDetails(context.Request.Path));
                        break;

                    case EmergencyStoppedException emEx:
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        await context.Response.WriteAsJsonAsync(new TimesliceBatchResult
                        {
                            Ok = false,
                            Status = "emergency_stopped",
                            HandoffState = "released",
                            Error = emEx.Message
                        }, CancellationToken.None);
                        break;

                    case TooManyWaitersException tmwEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.TooManyWaiters(tmwEx.Message));
                        break;

                    case ClipboardLockedException clEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.ClipboardLocked(clEx.Message));
                        break;

                    case TimeoutException toEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.Timeout(toEx.Message));
                        break;

                    case System.ComponentModel.Win32Exception w32Ex when w32Ex.NativeErrorCode == 5:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.PrivilegeViolation(w32Ex.Message));
                        break;

                    case InvalidOperationException ioEx when ioEx.InnerException is System.ComponentModel.Win32Exception innerW32 && innerW32.NativeErrorCode == 5:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.PrivilegeViolation(innerW32.Message));
                        break;

                    case ArgumentException or InvalidOperationException when ex.Message.Contains("appNotFound", StringComparison.OrdinalIgnoreCase):
                    {
                        string target = ExtractQuotedMarkerTarget(ex.Message, "appNotFound") ?? "unknown";
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.AppNotFound(target, ex.Message));
                        break;
                    }

                    case ArgumentException or InvalidOperationException when ex.Message.Contains("displayNotFound", StringComparison.OrdinalIgnoreCase):
                    {
                        string display = ExtractQuotedMarkerTarget(ex.Message, "displayNotFound") ?? "1";
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.DisplayNotFound(display, ex.Message));
                        break;
                    }

                    case BadHttpRequestException badReqEx:
                    {
                        string detail = badReqEx.InnerException?.Message is { Length: > 0 } innerMsg
                            ? $"{badReqEx.Message} ({innerMsg})"
                            : badReqEx.Message;
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.InvalidArguments(detail));
                        break;
                    }

                    case JsonException jsonEx:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.InvalidArguments($"Invalid JSON payload: {jsonEx.Message}"));
                        break;

                    case ArgumentException or NotSupportedException:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.InvalidArguments(ex.Message));
                        break;

                    default:
                        await RestContractHelpers.WriteProblemDetailsAsync(context, ProblemDetails.InternalError(ex.Message));
                        break;
                }
            }
        });

        // 4. Enable RFC 6455 WebSocket Transport
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        });

        // --- Full-Duplex Real-Time WebSocket Control & Binary Frame Stream (Pillar 2 + TKIN v1) ---
        app.Map("/ws/control", async (HttpContext context) =>
        {
            Interlocked.Increment(ref activeWsSessions);
            try
            {
                await wsHub.HandleWebSocketAsync(context);
            }
            finally
            {
                Interlocked.Decrement(ref activeWsSessions);
            }
        });

        // --- Modular Route Registration ---
        OsAndDaemonEndpoints.Map(
            app,
            tokenManager,
            effectiveRuntimeState,
            () => Volatile.Read(ref activeWsSessions),
            port,
            allowRemote);
        AppAndCaptureEndpoints.Map(app, automationService, toolHandlers);
        ActionEndpoints.Map(app, toolHandlers);

        return new RestEndpointHandles(effectiveRuntimeState, wsHub);
    }
}
