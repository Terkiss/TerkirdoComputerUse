using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TerkirdoComputer.Core;

namespace TerkirdoComputer.Rest;

public enum DaemonLifecycleState
{
    Stopped,
    Running,
    Draining,
    Stopping
}

public sealed class DaemonRuntimeState
{
    private int _state = (int)DaemonLifecycleState.Stopped;
    private int _port;
    private string _host = "127.0.0.1";
    private int _allowRemote;

    public string InstanceId { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public DaemonLifecycleState State => (DaemonLifecycleState)Volatile.Read(ref _state);
    public bool IsDraining
    {
        get
        {
            var current = State;
            return current is DaemonLifecycleState.Draining or DaemonLifecycleState.Stopping;
        }
    }

    public int Port => Volatile.Read(ref _port);
    public string Host => Volatile.Read(ref _host);
    public bool AllowRemote => Volatile.Read(ref _allowRemote) != 0;
    public string Version => BuildInfo.Version;
    public int Pid { get; }
    public long ProcessStartTimeFileTimeUtc { get; }
    public string ExecutablePath { get; }

    public DaemonRuntimeState(string? instanceId = null)
    {
        InstanceId = string.IsNullOrWhiteSpace(instanceId)
            ? Guid.NewGuid().ToString("N")
            : instanceId.Trim();
        StartedAtUtc = DateTimeOffset.UtcNow;
        Pid = Environment.ProcessId;

        if (TokenManager.TryGetProcessIdentity(Pid, out long creationTime, out string exePath))
        {
            ProcessStartTimeFileTimeUtc = creationTime;
            ExecutablePath = exePath;
        }
        else
        {
            ProcessStartTimeFileTimeUtc = 0;
            ExecutablePath = TokenManager.NormalizeFullPath(Environment.ProcessPath);
        }
    }

    public void MarkRunning(int port, string host, bool allowRemote)
    {
        Volatile.Write(ref _port, port);
        Volatile.Write(ref _host, string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim());
        Volatile.Write(ref _allowRemote, allowRemote ? 1 : 0);
        Interlocked.Exchange(ref _state, (int)DaemonLifecycleState.Running);
    }

    public bool MarkDraining()
    {
        return Interlocked.CompareExchange(
            ref _state,
            (int)DaemonLifecycleState.Draining,
            (int)DaemonLifecycleState.Running) == (int)DaemonLifecycleState.Running;
    }

    public void MarkStopping()
    {
        Interlocked.Exchange(ref _state, (int)DaemonLifecycleState.Stopping);
    }

    public void MarkStopped()
    {
        Interlocked.Exchange(ref _state, (int)DaemonLifecycleState.Stopped);
    }

    public object BuildStatusPayload(int? activeWsSessions = null, int? heldInputs = null)
    {
        var currentState = State;
        return new
        {
            ok = true,
            service = "TerkirdoComputer",
            version = Version,
            state = currentState.ToString().ToLowerInvariant(),
            running = currentState == DaemonLifecycleState.Running,
            draining = IsDraining,
            pid = Pid,
            processStartTimeFileTimeUtc = ProcessStartTimeFileTimeUtc,
            executablePath = ExecutablePath,
            instanceId = InstanceId,
            port = Port,
            host = Host,
            allowRemote = AllowRemote,
            startedAtUtc = StartedAtUtc,
            uptimeSeconds = Math.Round((DateTimeOffset.UtcNow - StartedAtUtc).TotalSeconds, 3),
            activeWsSessions = activeWsSessions ?? 0,
            heldInputs = heldInputs ?? 0
        };
    }
}

public static class DaemonExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int NotRunning = 3;
    public const int AuthOrIdentityMismatch = 4;
}

public sealed class DaemonCommandResult
{
    public int ExitCode { get; set; }
    public bool Ok { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public bool Running { get; set; }
    public string State { get; set; } = "stopped";
    public int? Pid { get; set; }
    public int? PreviousPid { get; set; }
    public int? Port { get; set; }
    public string? Host { get; set; }
    public bool? AllowRemote { get; set; }
    public string? InstanceId { get; set; }
    public string? Version { get; set; }
    public bool Forced { get; set; }
    public string? ErrorCode { get; set; }
    public JsonElement? Status { get; set; }
}

public sealed class DaemonControlService
{
    private const int PollIntervalMs = 25;

    private static readonly HttpClient SharedLoopbackHttpClient = CreateLoopbackHttpClient();

    private readonly HttpClient _httpClient;
    private readonly string? _homeDirectory;

    public DaemonControlService(HttpClient? httpClient = null, string? homeDirectory = null)
    {
        _httpClient = httpClient ?? SharedLoopbackHttpClient;
        _homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? null
            : Path.GetFullPath(homeDirectory.Trim());
    }

    public static bool IsPortAvailable(int port)
    {
        if (port is <= 0 or > 65535)
        {
            return false;
        }

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            try
            {
                listener?.Stop();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    public async Task<DaemonCommandResult> GetStatusAsync(
        int? portOverride = null,
        int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        int effectiveTimeoutMs = Math.Max(100, timeoutMs);
        TokenManager.TryReadServeMetadata(out var metadata, _homeDirectory);

        int? activePort = ResolveTargetPort(portOverride, metadata);
        if (!activePort.HasValue)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.NotRunning,
                Ok = false,
                Action = "status",
                Message = "Daemon is not running (no active port or serve metadata found).",
                Running = false,
                State = "stopped",
                ErrorCode = "DAEMON_NOT_RUNNING"
            };
        }

        int port = activePort.Value;
        string? token = ResolveToken(metadata);

        // Anti-SSRF: ALWAYS target 127.0.0.1 loopback regardless of serve.url / metadata.ActiveUrl.
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildLoopbackUri(port, "/api/daemon/status"));
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeoutMs);

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token);
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                JsonElement? parsedStatus = TryParseJsonElement(body);
                string state = TryGetString(parsedStatus, "state") ?? "running";
                bool running = TryGetBool(parsedStatus, "running") ?? !string.Equals(state, "stopped", StringComparison.OrdinalIgnoreCase);

                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.Ok,
                    Ok = true,
                    Action = "status",
                    Message = $"Daemon is {state} on 127.0.0.1:{port}.",
                    Running = running,
                    State = state,
                    Pid = TryGetInt(parsedStatus, "pid") ?? (metadata?.Pid > 0 ? metadata.Pid : null),
                    Port = TryGetInt(parsedStatus, "port") ?? port,
                    Host = TryGetString(parsedStatus, "host") ?? metadata?.Launch?.Host,
                    AllowRemote = TryGetBool(parsedStatus, "allowRemote") ?? metadata?.Launch?.AllowRemote,
                    InstanceId = TryGetString(parsedStatus, "instanceId") ?? metadata?.InstanceId,
                    Version = TryGetString(parsedStatus, "version") ?? metadata?.Version ?? BuildInfo.Version,
                    Status = parsedStatus
                };
            }

            if (IsAuthOrIdentityStatus(response.StatusCode))
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "status",
                    Message = $"Authentication or daemon identity mismatch on 127.0.0.1:{port} (HTTP {(int)response.StatusCode}).",
                    Running = true,
                    State = "unknown",
                    Port = port,
                    ErrorCode = "AUTH_OR_IDENTITY_MISMATCH"
                };
            }

            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "status",
                Message = $"Daemon status endpoint returned HTTP {(int)response.StatusCode}.",
                Running = false,
                State = "unknown",
                Port = port,
                ErrorCode = $"HTTP_{(int)response.StatusCode}"
            };
        }
        catch (HttpRequestException)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.NotRunning,
                Ok = false,
                Action = "status",
                Message = $"Daemon is not running on 127.0.0.1:{port}.",
                Running = false,
                State = "stopped",
                Port = port,
                ErrorCode = "DAEMON_NOT_RUNNING"
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "status",
                Message = $"Timed out after {effectiveTimeoutMs}ms querying daemon status on 127.0.0.1:{port}.",
                Running = false,
                State = "unknown",
                Port = port,
                ErrorCode = "TIMEOUT"
            };
        }
    }

    public async Task<DaemonCommandResult> StopAsync(
        int? portOverride = null,
        int timeoutMs = 5000,
        bool force = false,
        CancellationToken ct = default)
    {
        int effectiveTimeoutMs = Math.Max(100, timeoutMs);
        TokenManager.TryReadServeMetadata(out var metadata, _homeDirectory);

        int? activePort = ResolveTargetPort(portOverride, metadata);
        if (!activePort.HasValue)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.NotRunning,
                Ok = false,
                Action = "stop",
                Message = "Daemon is not running (no active port or serve metadata found).",
                Running = false,
                State = "stopped",
                ErrorCode = "DAEMON_NOT_RUNNING"
            };
        }

        int port = activePort.Value;
        string? token = ResolveToken(metadata);
        int? knownPid = metadata is not null && metadata.Pid > 0 ? metadata.Pid : null;
        string? knownInstanceId = !string.IsNullOrWhiteSpace(metadata?.InstanceId) ? metadata.InstanceId : null;

        bool unreachable = false;
        string? failureReason = null;

        try
        {
            // Anti-SSRF: ALWAYS target 127.0.0.1 loopback regardless of serve.url / metadata.ActiveUrl.
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildLoopbackUri(port, "/api/daemon/stop"));
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            string payloadJson = JsonSerializer.Serialize(new { instanceId = metadata?.InstanceId ?? string.Empty });
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(effectiveTimeoutMs);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, requestCts.Token);
            string body = await response.Content.ReadAsStringAsync(requestCts.Token);

            if (IsAuthOrIdentityStatus(response.StatusCode))
            {
                // Never force-kill on auth/identity mismatch.
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "stop",
                    Message = $"Daemon rejected stop request (HTTP {(int)response.StatusCode}). Refusing to force-kill.",
                    Running = true,
                    State = "unknown",
                    Pid = knownPid,
                    Port = port,
                    InstanceId = knownInstanceId,
                    ErrorCode = "AUTH_OR_IDENTITY_MISMATCH"
                };
            }

            if (response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK)
            {
                JsonElement? parsed = TryParseJsonElement(body);
                knownPid ??= TryGetInt(parsed, "pid");
                knownInstanceId ??= TryGetString(parsed, "instanceId");

                bool stopped = await WaitForExitAndPortFreeAsync(knownPid, port, effectiveTimeoutMs, ct);
                if (stopped)
                {
                    TryCleanupMetadataIfOwner(knownInstanceId);
                    return new DaemonCommandResult
                    {
                        ExitCode = DaemonExitCodes.Ok,
                        Ok = true,
                        Action = "stop",
                        Message = $"Daemon on 127.0.0.1:{port} stopped gracefully.",
                        Running = false,
                        State = "stopped",
                        Pid = knownPid,
                        PreviousPid = knownPid,
                        Port = port,
                        Host = metadata?.Launch?.Host,
                        AllowRemote = metadata?.Launch?.AllowRemote,
                        InstanceId = knownInstanceId,
                        Version = metadata?.Version ?? BuildInfo.Version,
                        Forced = false
                    };
                }

                failureReason = $"Timed out after {effectiveTimeoutMs}ms waiting for daemon on 127.0.0.1:{port} to stop.";
            }
            else
            {
                failureReason = $"Daemon stop endpoint returned HTTP {(int)response.StatusCode}.";
            }
        }
        catch (HttpRequestException)
        {
            unreachable = true;
            failureReason = $"Daemon on 127.0.0.1:{port} is unreachable.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            failureReason = $"Graceful stop request timed out after {effectiveTimeoutMs}ms.";
        }

        if (force)
        {
            return await ForceKillVerifiedDaemonAsync(metadata, port, effectiveTimeoutMs, unreachable, ct);
        }

        if (unreachable)
        {
            if (!IsVerifiedLiveProcess(metadata))
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.NotRunning,
                    Ok = false,
                    Action = "stop",
                    Message = $"Daemon on 127.0.0.1:{port} is not running.",
                    Running = false,
                    State = "stopped",
                    Port = port,
                    ErrorCode = "DAEMON_NOT_RUNNING"
                };
            }

            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "stop",
                Message = $"Daemon (PID {knownPid}) is unreachable on 127.0.0.1:{port}; retry with --force.",
                Running = true,
                State = "unresponsive",
                Pid = knownPid,
                Port = port,
                InstanceId = knownInstanceId,
                ErrorCode = "DAEMON_UNRESPONSIVE"
            };
        }

        return new DaemonCommandResult
        {
            ExitCode = DaemonExitCodes.Error,
            Ok = false,
            Action = "stop",
            Message = failureReason ?? $"Failed to stop daemon on 127.0.0.1:{port}.",
            Running = true,
            State = "unknown",
            Pid = knownPid,
            Port = port,
            InstanceId = knownInstanceId,
            ErrorCode = "STOP_FAILED"
        };
    }

    public async Task<DaemonCommandResult> RestartAsync(
        int? portOverride = null,
        int timeoutMs = 5000,
        bool force = false,
        CancellationToken ct = default)
    {
        int effectiveTimeoutMs = Math.Max(100, timeoutMs);
        TokenManager.TryReadServeMetadata(out var metadata, _homeDirectory);

        int targetPort = portOverride is > 0 and <= 65535
            ? portOverride.Value
            : metadata?.Launch?.Port is > 0 and <= 65535
                ? metadata.Launch.Port
                : metadata?.ActivePort is > 0 and <= 65535
                    ? metadata.ActivePort
                    : TokenManager.TryReadServePort(out int filePort, _homeDirectory)
                        ? filePort
                        : RestServer.DiscoveryPort;

        string targetHost = !string.IsNullOrWhiteSpace(metadata?.Launch?.Host)
            ? metadata.Launch.Host.Trim()
            : "127.0.0.1";
        bool targetAllowRemote = metadata?.Launch?.AllowRemote ?? false;
        string? preservedToken = ResolveToken(metadata);
        int? oldPid = metadata is not null && metadata.Pid > 0 ? metadata.Pid : null;

        bool wasOccupiedOrRunning = !IsPortAvailable(targetPort) || IsVerifiedLiveProcess(metadata);
        if (wasOccupiedOrRunning)
        {
            var stopResult = await StopAsync(targetPort, effectiveTimeoutMs, force, ct);
            if (stopResult.ExitCode == DaemonExitCodes.AuthOrIdentityMismatch)
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "restart",
                    Message = stopResult.Message,
                    Running = stopResult.Running,
                    State = stopResult.State,
                    Pid = stopResult.Pid,
                    PreviousPid = oldPid,
                    Port = targetPort,
                    Host = targetHost,
                    AllowRemote = targetAllowRemote,
                    ErrorCode = stopResult.ErrorCode ?? "AUTH_OR_IDENTITY_MISMATCH"
                };
            }

            if (stopResult.ExitCode != DaemonExitCodes.Ok && stopResult.ExitCode != DaemonExitCodes.NotRunning)
            {
                return new DaemonCommandResult
                {
                    ExitCode = stopResult.ExitCode,
                    Ok = false,
                    Action = "restart",
                    Message = $"Restart aborted because existing daemon could not be stopped: {stopResult.Message}",
                    Running = stopResult.Running,
                    State = stopResult.State,
                    Pid = stopResult.Pid,
                    PreviousPid = oldPid,
                    Port = targetPort,
                    Host = targetHost,
                    AllowRemote = targetAllowRemote,
                    ErrorCode = stopResult.ErrorCode ?? "STOP_BEFORE_RESTART_FAILED"
                };
            }
        }

        if (!await WaitForPortAvailableAsync(targetPort, effectiveTimeoutMs, ct))
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "restart",
                Message = $"Port {targetPort} did not become available within {effectiveTimeoutMs}ms.",
                Running = false,
                State = "unknown",
                PreviousPid = oldPid,
                Port = targetPort,
                Host = targetHost,
                AllowRemote = targetAllowRemote,
                ErrorCode = "PORT_NOT_RELEASED"
            };
        }

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "restart",
                Message = "Could not determine current executable path to restart daemon.",
                Running = false,
                State = "stopped",
                PreviousPid = oldPid,
                Port = targetPort,
                Host = targetHost,
                AllowRemote = targetAllowRemote,
                ErrorCode = "EXECUTABLE_PATH_UNAVAILABLE"
            };
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // ZERO shell interpolation, ZERO token in argv.
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(targetPort.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(targetHost);
        if (targetAllowRemote)
        {
            psi.ArgumentList.Add("--allow-remote");
        }

        if (!string.IsNullOrWhiteSpace(preservedToken))
        {
            psi.Environment["TERKIRDO_TOKEN"] = preservedToken;
        }

        string? homeToPropagate = !string.IsNullOrWhiteSpace(_homeDirectory)
            ? _homeDirectory
            : Environment.GetEnvironmentVariable("TERKIRDO_HOME");
        if (!string.IsNullOrWhiteSpace(homeToPropagate))
        {
            psi.Environment["TERKIRDO_HOME"] = homeToPropagate.Trim();
        }

        Process? spawned;
        try
        {
            spawned = Process.Start(psi);
        }
        catch (Exception ex)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "restart",
                Message = $"Failed to spawn daemon process: {ex.Message}",
                Running = false,
                State = "stopped",
                PreviousPid = oldPid,
                Port = targetPort,
                Host = targetHost,
                AllowRemote = targetAllowRemote,
                ErrorCode = "SPAWN_FAILED"
            };
        }

        if (spawned is null)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "restart",
                Message = "Process.Start returned null when spawning daemon process.",
                Running = false,
                State = "stopped",
                PreviousPid = oldPid,
                Port = targetPort,
                Host = targetHost,
                AllowRemote = targetAllowRemote,
                ErrorCode = "SPAWN_FAILED"
            };
        }

        using (spawned)
        {
            int newPid = spawned.Id;
            var healthDeadline = Stopwatch.StartNew();

            while (healthDeadline.ElapsedMilliseconds < effectiveTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();

                if (spawned.HasExited)
                {
                    return new DaemonCommandResult
                    {
                        ExitCode = DaemonExitCodes.Error,
                        Ok = false,
                        Action = "restart",
                        Message = $"Restarted daemon process (PID {newPid}) exited early with exit code {spawned.ExitCode}.",
                        Running = false,
                        State = "stopped",
                        Pid = newPid,
                        PreviousPid = oldPid,
                        Port = targetPort,
                        Host = targetHost,
                        AllowRemote = targetAllowRemote,
                        ErrorCode = "DAEMON_EXITED_EARLY"
                    };
                }

                if (await ProbeHealthOkAsync(targetPort, ct))
                {
                    TokenManager.TryReadServeMetadata(out var freshMetadata, _homeDirectory);
                    return new DaemonCommandResult
                    {
                        ExitCode = DaemonExitCodes.Ok,
                        Ok = true,
                        Action = "restart",
                        Message = $"Daemon restarted on {targetHost}:{targetPort} (PID {newPid}).",
                        Running = true,
                        State = "running",
                        Pid = newPid,
                        PreviousPid = oldPid,
                        Port = targetPort,
                        Host = targetHost,
                        AllowRemote = targetAllowRemote,
                        InstanceId = freshMetadata?.InstanceId,
                        Version = freshMetadata?.Version ?? BuildInfo.Version,
                        Forced = force
                    };
                }

                await Task.Delay(PollIntervalMs, ct);
            }

            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "restart",
                Message = $"Restarted daemon (PID {newPid}) did not become healthy on 127.0.0.1:{targetPort} within {effectiveTimeoutMs}ms.",
                Running = !spawned.HasExited,
                State = spawned.HasExited ? "stopped" : "starting",
                Pid = newPid,
                PreviousPid = oldPid,
                Port = targetPort,
                Host = targetHost,
                AllowRemote = targetAllowRemote,
                ErrorCode = "HEALTH_CHECK_TIMEOUT"
            };
        }
    }

    private async Task<DaemonCommandResult> ForceKillVerifiedDaemonAsync(
        DaemonMetadata? metadata,
        int port,
        int timeoutMs,
        bool unreachable,
        CancellationToken ct)
    {
        if (metadata is null ||
            metadata.Pid <= 0 ||
            string.IsNullOrWhiteSpace(metadata.ExecutablePath) ||
            metadata.ProcessStartTimeFileTimeUtc <= 0)
        {
            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                Ok = false,
                Action = "stop",
                Message = "Refused to force-kill: serve.json is missing required 3-factor process identity fields (pid, executablePath, processStartTimeFileTimeUtc).",
                Running = !IsPortAvailable(port),
                State = "unknown",
                Pid = metadata?.Pid > 0 ? metadata.Pid : null,
                Port = port,
                InstanceId = metadata?.InstanceId,
                ErrorCode = "IDENTITY_METADATA_INCOMPLETE"
            };
        }

        Process proc;
        try
        {
            proc = Process.GetProcessById(metadata.Pid);
        }
        catch (ArgumentException)
        {
            if (IsPortAvailable(port))
            {
                TryCleanupMetadataIfOwner(metadata.InstanceId);
                return new DaemonCommandResult
                {
                    ExitCode = unreachable ? DaemonExitCodes.NotRunning : DaemonExitCodes.Ok,
                    Ok = !unreachable,
                    Action = "stop",
                    Message = unreachable
                        ? $"Daemon (PID {metadata.Pid}) is already not running."
                        : $"Daemon (PID {metadata.Pid}) exited and port {port} is free.",
                    Running = false,
                    State = "stopped",
                    Pid = metadata.Pid,
                    PreviousPid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    ErrorCode = unreachable ? "DAEMON_NOT_RUNNING" : null
                };
            }

            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                Ok = false,
                Action = "stop",
                Message = $"Refused to force-kill: PID {metadata.Pid} has exited, but port {port} is still occupied by another process.",
                Running = true,
                State = "unknown",
                Pid = metadata.Pid,
                Port = port,
                InstanceId = metadata.InstanceId,
                ErrorCode = "PORT_OWNED_BY_DIFFERENT_PROCESS"
            };
        }

        using (proc)
        {
            // Factor 1: !proc.HasExited
            bool hasExited;
            try
            {
                hasExited = proc.HasExited;
            }
            catch
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "stop",
                    Message = $"Refused to force-kill PID {metadata.Pid}: could not verify process liveness.",
                    Running = !IsPortAvailable(port),
                    State = "unknown",
                    Pid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    ErrorCode = "IDENTITY_VERIFICATION_FAILED"
                };
            }

            if (hasExited)
            {
                if (IsPortAvailable(port))
                {
                    TryCleanupMetadataIfOwner(metadata.InstanceId);
                    return new DaemonCommandResult
                    {
                        ExitCode = unreachable ? DaemonExitCodes.NotRunning : DaemonExitCodes.Ok,
                        Ok = !unreachable,
                        Action = "stop",
                        Message = unreachable
                            ? $"Daemon (PID {metadata.Pid}) is already not running."
                            : $"Daemon (PID {metadata.Pid}) exited and port {port} is free.",
                        Running = false,
                        State = "stopped",
                        Pid = metadata.Pid,
                        PreviousPid = metadata.Pid,
                        Port = port,
                        InstanceId = metadata.InstanceId,
                        ErrorCode = unreachable ? "DAEMON_NOT_RUNNING" : null
                    };
                }

                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "stop",
                    Message = $"Refused to force-kill: PID {metadata.Pid} has exited, but port {port} is still occupied by another process.",
                    Running = true,
                    State = "unknown",
                    Pid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    ErrorCode = "PORT_OWNED_BY_DIFFERENT_PROCESS"
                };
            }

            // Factor 2 & Factor 3: QueryFullProcessImageName + GetProcessTimes 64-bit FILETIME
            if (!TokenManager.TryGetProcessIdentity(metadata.Pid, out long actualCreationTime, out string actualExePath))
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "stop",
                    Message = $"Refused to force-kill PID {metadata.Pid}: unable to query process image name and creation time.",
                    Running = true,
                    State = "unknown",
                    Pid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    ErrorCode = "IDENTITY_VERIFICATION_FAILED"
                };
            }

            string expectedExePath = TokenManager.NormalizeFullPath(metadata.ExecutablePath);
            string normalizedActualExePath = TokenManager.NormalizeFullPath(actualExePath);

            bool imageMatches = string.Equals(normalizedActualExePath, expectedExePath, StringComparison.OrdinalIgnoreCase);
            bool startTimeMatches = actualCreationTime == metadata.ProcessStartTimeFileTimeUtc;

            if (!imageMatches || !startTimeMatches)
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.AuthOrIdentityMismatch,
                    Ok = false,
                    Action = "stop",
                    Message = $"Refused to force-kill PID {metadata.Pid}: 3-factor CWE-367 process identity mismatch (possible PID reuse).",
                    Running = !IsPortAvailable(port),
                    State = "unknown",
                    Pid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    ErrorCode = "IDENTITY_MISMATCH"
                };
            }

            // All 3 factors verified -> terminate process directly.
            try
            {
                proc.Kill(entireProcessTree: false);
            }
            catch (Exception ex) when (!IsProcessExited(metadata.Pid))
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.Error,
                    Ok = false,
                    Action = "stop",
                    Message = $"Failed to force-kill verified daemon PID {metadata.Pid}: {ex.Message}",
                    Running = true,
                    State = "unknown",
                    Pid = metadata.Pid,
                    Port = port,
                    InstanceId = metadata.InstanceId,
                    Forced = true,
                    ErrorCode = "FORCE_KILL_FAILED"
                };
            }

            bool exitedAndFree = await WaitForExitAndPortFreeAsync(metadata.Pid, port, timeoutMs, ct);
            TryCleanupMetadataIfOwner(metadata.InstanceId);

            if (exitedAndFree)
            {
                return new DaemonCommandResult
                {
                    ExitCode = DaemonExitCodes.Ok,
                    Ok = true,
                    Action = "stop",
                    Message = $"Daemon (PID {metadata.Pid}) force-stopped after 3-factor identity verification.",
                    Running = false,
                    State = "stopped",
                    Pid = metadata.Pid,
                    PreviousPid = metadata.Pid,
                    Port = port,
                    Host = metadata.Launch?.Host,
                    AllowRemote = metadata.Launch?.AllowRemote,
                    InstanceId = metadata.InstanceId,
                    Version = metadata.Version,
                    Forced = true
                };
            }

            return new DaemonCommandResult
            {
                ExitCode = DaemonExitCodes.Error,
                Ok = false,
                Action = "stop",
                Message = $"Force-kill signal sent to PID {metadata.Pid}, but process exit or port {port} release timed out after {timeoutMs}ms.",
                Running = !IsProcessExited(metadata.Pid),
                State = "stopping",
                Pid = metadata.Pid,
                PreviousPid = metadata.Pid,
                Port = port,
                InstanceId = metadata.InstanceId,
                Forced = true,
                ErrorCode = "FORCE_STOP_TIMEOUT"
            };
        }
    }

    private int? ResolveTargetPort(int? portOverride, DaemonMetadata? metadata)
    {
        if (portOverride is > 0 and <= 65535)
        {
            return portOverride.Value;
        }

        if (metadata is not null && metadata.ActivePort is > 0 and <= 65535)
        {
            return metadata.ActivePort;
        }

        if (metadata?.Launch is not null && metadata.Launch.Port is > 0 and <= 65535)
        {
            return metadata.Launch.Port;
        }

        if (TokenManager.TryReadServePort(out int filePort, _homeDirectory))
        {
            return filePort;
        }

        return null;
    }

    private string? ResolveToken(DaemonMetadata? metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata?.Token))
        {
            return metadata.Token.Trim();
        }

        if (TokenManager.TryReadServeToken(out string? fileToken, _homeDirectory) && !string.IsNullOrWhiteSpace(fileToken))
        {
            return fileToken;
        }

        string? envToken = Environment.GetEnvironmentVariable("TERKIRDO_TOKEN");
        return !string.IsNullOrWhiteSpace(envToken) ? envToken.Trim() : null;
    }

    private bool IsVerifiedLiveProcess(DaemonMetadata? metadata)
    {
        if (metadata is null ||
            metadata.Pid <= 0 ||
            string.IsNullOrWhiteSpace(metadata.ExecutablePath) ||
            metadata.ProcessStartTimeFileTimeUtc <= 0)
        {
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(metadata.Pid);
            if (proc.HasExited)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        if (!TokenManager.TryGetProcessIdentity(metadata.Pid, out long actualCreationTime, out string actualExePath))
        {
            return false;
        }

        return actualCreationTime == metadata.ProcessStartTimeFileTimeUtc &&
               string.Equals(
                   TokenManager.NormalizeFullPath(actualExePath),
                   TokenManager.NormalizeFullPath(metadata.ExecutablePath),
                   StringComparison.OrdinalIgnoreCase);
    }

    private void TryCleanupMetadataIfOwner(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        if (!TokenManager.TryReadServeMetadata(out var current, _homeDirectory) || current is null)
        {
            return;
        }

        if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
        {
            return;
        }

        string dir = !string.IsNullOrWhiteSpace(_homeDirectory)
            ? _homeDirectory
            : TokenManager.ResolveHomeDirectory();

        TryDeleteFile(Path.Combine(dir, "serve.json"));
        TryDeleteFile(Path.Combine(dir, "serve.port"));
        TryDeleteFile(Path.Combine(dir, "serve.url"));
    }

    private async Task<bool> ProbeHealthOkAsync(int port, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BuildLoopbackUri(port, "/health"));
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(500);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> WaitForExitAndPortFreeAsync(int? pid, int port, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            bool processExited = !pid.HasValue || IsProcessExited(pid.Value);
            if (processExited && IsPortAvailable(port))
            {
                return true;
            }

            await Task.Delay(PollIntervalMs, ct);
        }

        return (!pid.HasValue || IsProcessExited(pid.Value)) && IsPortAvailable(port);
    }

    private static async Task<bool> WaitForPortAvailableAsync(int port, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            if (IsPortAvailable(port))
            {
                return true;
            }

            await Task.Delay(PollIntervalMs, ct);
        }

        return IsPortAvailable(port);
    }

    private static bool IsProcessExited(int pid)
    {
        if (pid <= 0)
        {
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAuthOrIdentityStatus(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict;
    }

    private static Uri BuildLoopbackUri(int port, string relativePath)
    {
        return new Uri($"http://127.0.0.1:{port}{relativePath}", UriKind.Absolute);
    }

    private static HttpClient CreateLoopbackHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static JsonElement? TryParseJsonElement(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetString(JsonElement? root, string propertyName)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static int? TryGetInt(JsonElement? root, string propertyName)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.Number &&
                prop.Value.TryGetInt32(out int value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool? TryGetBool(JsonElement? root, string propertyName)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.Value.GetBoolean();
            }
        }

        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
