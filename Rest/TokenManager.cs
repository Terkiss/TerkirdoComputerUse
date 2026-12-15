using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerkirdoComputer.Core;
using TerkirdoComputer.Windows;

namespace TerkirdoComputer.Rest;

public sealed class DaemonLaunchConfig
{
    public int Port { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public bool AllowRemote { get; set; }
}

public sealed class DaemonMetadata
{
    public string Service { get; set; } = "TerkirdoComputer";
    public string Version { get; set; } = BuildInfo.Version;
    public int ActivePort { get; set; }
    public string ActiveUrl { get; set; } = string.Empty;
    public int DiscoveryPort { get; set; } = RestServer.DiscoveryPort;
    public string Token { get; set; } = string.Empty;
    public int Pid { get; set; }
    public long ProcessStartTimeFileTimeUtc { get; set; }
    public string ExecutablePath { get; set; } = string.Empty;
    public string InstanceId { get; set; } = string.Empty;
    public DaemonLaunchConfig Launch { get; set; } = new();
    public DateTime UpdatedAt { get; set; }
}

public sealed class TokenManager
{
    private const int ErrorInsufficientBuffer = 122;

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly bool _persistMetadata;

    public string Token { get; }
    public string HomeDirectory { get; }
    public string TokenFilePath { get; }
    public string PortFilePath { get; }
    public string UrlFilePath { get; }
    public string JsonFilePath { get; }
    public int ActivePort { get; private set; }
    public bool PersistMetadata => _persistMetadata;

    public TokenManager(
        string? overrideToken = null,
        int port = 5005,
        bool persistMetadata = true,
        bool persistMetadataImmediately = true)
    {
        _persistMetadata = persistMetadata;
        HomeDirectory = ResolveHomeDirectory();

        TokenFilePath = Path.Combine(HomeDirectory, "serve.token");
        PortFilePath = Path.Combine(HomeDirectory, "serve.port");
        UrlFilePath = Path.Combine(HomeDirectory, "serve.url");
        JsonFilePath = Path.Combine(HomeDirectory, "serve.json");
        ActivePort = port;

        Token = ResolveToken(overrideToken);

        if (_persistMetadata && persistMetadataImmediately)
        {
            SaveMetadata(port);
        }
    }

    public static TokenManager PrepareTokenOnly(string? overrideToken = null, int port = 5005)
    {
        return new TokenManager(
            overrideToken: overrideToken,
            port: port,
            persistMetadata: true,
            persistMetadataImmediately: false);
    }

    public static string ResolveHomeDirectory()
    {
        string? envHome = Environment.GetEnvironmentVariable("TERKIRDO_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return Path.GetFullPath(envHome.Trim());
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".terkirdo");
    }

    public void SaveMetadata(int port)
    {
        ActivePort = port;
        if (!_persistMetadata)
        {
            return;
        }

        PersistMetadataCore(port, host: "127.0.0.1", allowRemote: false, instanceId: string.Empty);
    }

    public void PersistPostBindMetadata(int port, string host, bool allowRemote, string instanceId)
    {
        ActivePort = port;
        if (!_persistMetadata)
        {
            return;
        }

        string normalizedHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        PersistMetadataCore(port, normalizedHost, allowRemote, instanceId ?? string.Empty);
    }

    public bool ReadServeMetadata(out DaemonMetadata? metadata)
    {
        return TryReadServeMetadata(out metadata, HomeDirectory);
    }

    public static bool TryReadServeMetadata(out DaemonMetadata? metadata, string? homeDirectory = null)
    {
        metadata = null;

        try
        {
            string dir = !string.IsNullOrWhiteSpace(homeDirectory)
                ? Path.GetFullPath(homeDirectory.Trim())
                : ResolveHomeDirectory();
            string jsonPath = Path.Combine(dir, "serve.json");
            if (!File.Exists(jsonPath))
            {
                return false;
            }

            string json = File.ReadAllText(jsonPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            metadata = JsonSerializer.Deserialize<DaemonMetadata>(json, MetadataJsonOptions);
            return metadata is not null;
        }
        catch
        {
            metadata = null;
            return false;
        }
    }

    public static bool TryReadServeToken(out string? token, string? homeDirectory = null)
    {
        token = null;

        try
        {
            string dir = !string.IsNullOrWhiteSpace(homeDirectory)
                ? Path.GetFullPath(homeDirectory.Trim())
                : ResolveHomeDirectory();
            string tokenPath = Path.Combine(dir, "serve.token");
            if (!File.Exists(tokenPath))
            {
                return false;
            }

            string raw = File.ReadAllText(tokenPath, Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            token = raw;
            return true;
        }
        catch
        {
            token = null;
            return false;
        }
    }

    public static bool TryReadServePort(out int port, string? homeDirectory = null)
    {
        port = 0;

        try
        {
            string dir = !string.IsNullOrWhiteSpace(homeDirectory)
                ? Path.GetFullPath(homeDirectory.Trim())
                : ResolveHomeDirectory();
            string portPath = Path.Combine(dir, "serve.port");
            if (!File.Exists(portPath))
            {
                return false;
            }

            string raw = File.ReadAllText(portPath, Encoding.UTF8).Trim();
            return int.TryParse(raw, out port) && port is > 0 and <= 65535;
        }
        catch
        {
            port = 0;
            return false;
        }
    }

    public bool CleanupMetadataIfOwner(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return false;
        }

        if (!ReadServeMetadata(out var current) || current is null)
        {
            return false;
        }

        if (!string.Equals(current.InstanceId, instanceId, StringComparison.Ordinal))
        {
            return false;
        }

        TryDeleteFile(JsonFilePath);
        TryDeleteFile(PortFilePath);
        TryDeleteFile(UrlFilePath);
        return true;
    }

    public static bool TryAcquirePortMutex(int port, out Mutex? mutex)
    {
        mutex = null;
        string mutexName = $"Local\\TerkirdoComputer_Daemon_{port}";
        Mutex? candidate = null;

        try
        {
            candidate = new Mutex(initiallyOwned: false, name: mutexName);
            bool acquired;
            try
            {
                acquired = candidate.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                // Abandoned mutex is now owned by the current thread.
                acquired = true;
            }

            if (acquired)
            {
                mutex = candidate;
                return true;
            }

            candidate.Dispose();
            return false;
        }
        catch
        {
            candidate?.Dispose();
            mutex = null;
            return false;
        }
    }

    public static bool TryGetProcessIdentity(int pid, out long creationTimeFileTimeUtc, out string executablePath)
    {
        creationTimeFileTimeUtc = 0;
        executablePath = string.Empty;

        if (pid <= 0)
        {
            return false;
        }

        IntPtr handle = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(handle, out long creationTime, out _, out _, out _))
            {
                return false;
            }

            int capacity = 1024;
            while (capacity <= 32768)
            {
                var buffer = new StringBuilder(capacity);
                uint size = (uint)buffer.Capacity;
                if (NativeMethods.QueryFullProcessImageName(handle, 0, buffer, ref size))
                {
                    if (size == 0)
                    {
                        return false;
                    }

                    creationTimeFileTimeUtc = creationTime;
                    executablePath = NormalizeFullPath(buffer.ToString());
                    return !string.IsNullOrWhiteSpace(executablePath);
                }

                if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                {
                    return false;
                }

                capacity *= 2;
            }

            return false;
        }
        finally
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    public static string NormalizeFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed;
        }
    }

    public bool Validate(string? authorizationHeader, string? customTokenHeader = null)
    {
        if (!string.IsNullOrWhiteSpace(customTokenHeader))
        {
            if (CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(customTokenHeader.Trim()),
                Encoding.UTF8.GetBytes(Token)))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(authorizationHeader))
        {
            string trimmed = authorizationHeader.Trim();
            if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = trimmed["Bearer ".Length..].Trim();
                if (CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(candidate),
                    Encoding.UTF8.GetBytes(Token)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ResolveToken(string? overrideToken)
    {
        if (!string.IsNullOrWhiteSpace(overrideToken))
        {
            return overrideToken.Trim();
        }

        string? envToken = Environment.GetEnvironmentVariable("TERKIRDO_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken.Trim();
        }

        // Generate cryptographically secure 256-bit random hex token (64 hex characters)
        byte[] bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private void PersistMetadataCore(int port, string host, bool allowRemote, string instanceId)
    {
        try
        {
            string? dir = Path.GetDirectoryName(TokenFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            int pid = Environment.ProcessId;
            TryGetProcessIdentity(pid, out long creationTimeFileTimeUtc, out string executablePath);
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                executablePath = NormalizeFullPath(Environment.ProcessPath);
            }

            var meta = new DaemonMetadata
            {
                Service = "TerkirdoComputer",
                Version = BuildInfo.Version,
                ActivePort = port,
                ActiveUrl = $"http://127.0.0.1:{port}",
                DiscoveryPort = RestServer.DiscoveryPort,
                Token = Token,
                Pid = pid,
                ProcessStartTimeFileTimeUtc = creationTimeFileTimeUtc,
                ExecutablePath = executablePath,
                InstanceId = instanceId,
                Launch = new DaemonLaunchConfig
                {
                    Port = port,
                    Host = host,
                    AllowRemote = allowRemote
                },
                UpdatedAt = DateTime.UtcNow
            };

            WriteFileAtomic(TokenFilePath, Token);
            WriteFileAtomic(PortFilePath, port.ToString());
            WriteFileAtomic(UrlFilePath, meta.ActiveUrl);

            string json = JsonSerializer.Serialize(meta, MetadataJsonOptions);
            WriteFileAtomic(JsonFilePath, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[TerkirdoComputer Rest] Warning: Could not write serve metadata files: {ex.Message}");
        }
    }

    private static void WriteFileAtomic(string targetPath, string content)
    {
        string tmpPath = targetPath + ".tmp";
        try
        {
            File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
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
