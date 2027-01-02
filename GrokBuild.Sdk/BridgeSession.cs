using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace GrokBuild.Sdk;

internal sealed class BridgeSession : IAsyncDisposable
{
    private const string ReadyPrefix = "cursor-sdk-bridge ready ";
    private const string Protocol = "sdk.v1";
    private const string Release = "1.7.0";
    private const string BridgeVersion = "1.0.0";
    private const string EntryPoint = "bin/cursor-sdk-bridge.exe";
    private const string ControlService = "SdkBridgeControlService";
    private static readonly TimeSpan StartupLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(3);

    private DirectoryInfo? root;
    private Process? process;
    private BridgeConnection? connection;

    internal string Workspace { get; private set; } = null!;
    internal string? AgentId { get; set; }
    internal string? RunId { get; set; }
    internal BridgeConnection Connection => connection!;

    internal async Task StartAsync(string apiKey, CancellationToken token)
    {
        string distribution = Path.Combine(AppContext.BaseDirectory, "sdk-bridge");
        string exe = Path.Combine(distribution, EntryPoint);
        string manifestPath = Path.Combine(distribution, "manifest.json");
        if (!File.Exists(exe) || !File.Exists(manifestPath))
        {
            throw new InvalidOperationException(
                "Install the official Grok Build SDK Bridge v1.7.0 win32-x64 archive in the sdk-bridge directory.");
        }

        using (var manifest = JsonDocument.Parse(
            await File.ReadAllBytesAsync(manifestPath, token).ConfigureAwait(false)))
        {
            JsonElement metadata = manifest.RootElement;
            if (BridgeConnection.Text(metadata, "sdkVersion") != Release
                || BridgeConnection.Text(metadata, "bridgeVersion") != BridgeVersion
                || BridgeConnection.Text(metadata, "protocol") != Protocol
                || BridgeConnection.Text(metadata, "entrypoint") != EntryPoint
                || BridgeConnection.Text(metadata, "os") != "win32"
                || BridgeConnection.Text(metadata, "arch") != "x64"
                || BridgeConnection.Text(metadata, "distribution") != "standalone")
            {
                throw new InvalidOperationException("The SDK Bridge manifest does not match release v1.7.0 win32-x64.");
            }
        }

        token.ThrowIfCancellationRequested();
        root = Directory.CreateTempSubdirectory("grok-build-sdk-");
        Workspace = root.CreateSubdirectory("workspace").FullName;
        string state = root.CreateSubdirectory("state").FullName;
        string home = root.CreateSubdirectory("home").FullName;
        string temp = root.CreateSubdirectory("temp").FullName;
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Workspace,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        foreach (string argument in new[] { "--host", "127.0.0.1", "--port", "0", "--workspace", Workspace,
            "--state-root", state })
        {
            start.ArgumentList.Add(argument);
        }

        // Retain basic Windows runtime configuration without inheriting user SDK, credential, or proxy settings.
        start.Environment.Clear();
        foreach (string name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "ComSpec",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "PATHEXT" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } setting)
            {
                start.Environment[name] = setting;
            }
        }

        start.Environment["CURSOR_API_KEY"] = apiKey;
        start.Environment["CURSOR_SDK_CLIENT_LANGUAGE"] = "csharp";
        start.Environment["HOME"] = home;
        start.Environment["USERPROFILE"] = home;
        start.Environment["APPDATA"] = root.CreateSubdirectory("roaming").FullName;
        start.Environment["LOCALAPPDATA"] = root.CreateSubdirectory("local").FullName;
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        start.Environment["TMPDIR"] = temp;
        if (Environment.GetFolderPath(Environment.SpecialFolder.System) is { Length: > 0 } systemDirectory)
        {
            start.Environment["PATH"] = systemDirectory;
        }

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(StartupLimit);
        process = Process.Start(start) ?? throw new InvalidOperationException("The SDK Bridge could not start.");
        _ = DiscardAsync(process.StandardOutput.BaseStream);

        try
        {
            connection = await ReadReadyAsync(process, temp, startup.Token).ConfigureAwait(false);
            using var pong = await connection.UnaryAsync(ControlService, "Ping", new { }, startup.Token)
                .ConfigureAwait(false);
            using var version = await connection.UnaryAsync(ControlService, "GetVersion", new { }, startup.Token)
                .ConfigureAwait(false);
            if (BridgeConnection.Text(pong.RootElement, "message") != "pong"
                || BridgeConnection.Text(version.RootElement, "bridgeVersion") != BridgeVersion
                || BridgeConnection.Text(version.RootElement, "protocolVersion") != Protocol)
            {
                throw new InvalidOperationException("The SDK Bridge did not confirm the expected sdk.v1 version.");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The local Grok Build SDK Bridge did not become ready in 30 seconds.");
        }
    }

    private static async Task<BridgeConnection> ReadReadyAsync(Process child, string temp, CancellationToken token)
    {
        string? line;
        while ((line = await child.StandardError.ReadLineAsync(token).ConfigureAwait(false)) is not null)
        {
            if (!line.StartsWith(ReadyPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            _ = DiscardAsync(child.StandardError.BaseStream);
            using var ready = JsonDocument.Parse(line.AsMemory(ReadyPrefix.Length));
            JsonElement data = ready.RootElement;
            if (!NumberIs(data, "schemaVersion", 1) || !NumberIs(data, "pid", child.Id)
                || BridgeConnection.Text(data, "transport") != "tcp"
                || BridgeConnection.Text(data, "protocol") != "connect"
                || BridgeConnection.Text(data, "serverVersion") != BridgeVersion
                || BridgeConnection.Text(data, "host") != "127.0.0.1"
                || !data.TryGetProperty("port", out var portField) || portField.ValueKind != JsonValueKind.Number
                || !portField.TryGetInt32(out int port) || port is < 1 or > 65535
                || BridgeConnection.Text(data, "authTokenFile") is not { } tokenFile
                || !Path.IsPathFullyQualified(tokenFile))
            {
                throw InvalidHandshake();
            }

            var endpoint = new Uri($"http://127.0.0.1:{port}/");
            if (BridgeConnection.Text(data, "url") is { } url
                && (!Uri.TryCreate(url, UriKind.Absolute, out Uri? advertised) || advertised.AbsoluteUri != endpoint.AbsoluteUri))
            {
                throw InvalidHandshake();
            }

            string path = Path.GetFullPath(tokenFile);
            string parent = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path) != "auth-token"
                || new FileInfo(path).Length > 1024)
            {
                throw InvalidHandshake();
            }

            string bearer = (await File.ReadAllTextAsync(path, token).ConfigureAwait(false)).Trim();
            if (bearer.Length == 0 || !bearer.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            {
                throw InvalidHandshake();
            }
            return new BridgeConnection(endpoint, bearer);
        }

        throw new InvalidOperationException("The SDK Bridge exited before completing its startup handshake.");
    }

    private static bool NumberIs(JsonElement value, string field, int expected) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out JsonElement property)
        && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out int number)
        && number == expected;

    private static InvalidOperationException InvalidHandshake() =>
        new("The SDK Bridge returned an invalid startup handshake.");

    private static async Task DiscardAsync(Stream pipe)
    {
        try
        {
            await pipe.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // The process can close either redirected pipe during teardown.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (process is { HasExited: false } child)
            {
                using var graceful = new CancellationTokenSource(CleanupLimit);
                if (connection is not null)
                {
                    if (RunId is not null)
                    {
                        await TryCleanupCallAsync("SdkAgentService", "CancelRun",
                            new { runId = RunId, agentId = AgentId }, graceful.Token).ConfigureAwait(false);
                    }
                    if (AgentId is not null)
                    {
                        await TryCleanupCallAsync("SdkAgentService", "CloseAgent",
                            new { agentId = AgentId }, graceful.Token).ConfigureAwait(false);
                    }
                    await TryCleanupCallAsync(ControlService, "Shutdown", new { graceSeconds = 0 }, graceful.Token)
                        .ConfigureAwait(false);

                    try
                    {
                        await child.WaitForExitAsync(graceful.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Fall back to terminating the process tree below.
                    }
                }

                if (!child.HasExited)
                {
                    try
                    {
                        child.Kill(entireProcessTree: true);
                    }
                    catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && child.HasExited)
                    {
                        // The bridge exited between the check and Kill.
                    }
                    using var forced = new CancellationTokenSource(CleanupLimit);
                    try
                    {
                        await child.WaitForExitAsync(forced.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new TimeoutException("The local SDK Bridge did not exit after termination.");
                    }
                }
            }
        }
        finally
        {
            connection?.Dispose();
            process?.Dispose();
            root?.Delete(recursive: true);
        }
    }

    private async Task TryCleanupCallAsync(string service, string method, object body, CancellationToken token)
    {
        try
        {
            using var ignored = await Connection.UnaryAsync(service, method, body, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException
            or InvalidOperationException or JsonException)
        {
            // A failed cleanup RPC must not prevent closing the process.
        }
    }
}
