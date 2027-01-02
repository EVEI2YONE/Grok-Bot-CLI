using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GrokBuild.Sdk;

namespace GrokBuild.Cli;

internal static class BrowserSdk
{
    private static readonly string[] BlockedEnvironment =
    [
        "GROK_BUILD_API_KEY",
        "CURSOR_API_KEY",
        "CURSOR_API_KEY_FILE",
        "CURSOR_SERVICE_ACCOUNT_KEY",
        "CURSOR_AUTH_TOKEN",
        "CURSOR_POD_IDENTITY_SOCKET",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    internal static bool HasKeyedTransport() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CURSOR_API_KEY"));

    internal static Task<AuthStatus> LoginAsync(TimeSpan? timeout, CancellationToken cancellationToken) =>
        InvokeAsync<AuthStatus>("login", prompt: null, timeout ?? TimeSpan.FromMinutes(5), cancellationToken);

    internal static Task<AuthStatus> StatusAsync(CancellationToken cancellationToken) =>
        InvokeAsync<AuthStatus>("status", prompt: null, TimeSpan.FromSeconds(30), cancellationToken);

    internal static Task<AuthStatus> LogoutAsync(CancellationToken cancellationToken) =>
        InvokeAsync<AuthStatus>("logout", prompt: null, TimeSpan.FromSeconds(30), cancellationToken);

    internal static async Task<GrokBuildReply> AskAsync(
        string prompt, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        var reply = await InvokeAsync<AskReply>(
            "ask", prompt, timeout ?? TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reply.Text))
        {
            throw new InvalidOperationException("The Grok Build run returned no assistant text.");
        }

        return new GrokBuildReply(reply.Text);
    }

    private static async Task<T> InvokeAsync<T>(
        string command, string? prompt, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string helper = FindHelper();
        string node = FindNode();

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(node)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            },
            EnableRaisingEvents = true,
        };
        process.StartInfo.ArgumentList.Add(helper);

        foreach (string key in BlockedEnvironment)
        {
            process.StartInfo.Environment.Remove(key);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException("The Grok Build SDK helper could not start.");
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                stdout.AppendLine(eventArgs.Data);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is null)
            {
                return;
            }

            stderr.AppendLine(eventArgs.Data);
            if (eventArgs.Data.StartsWith("Open this URL to sign in:", StringComparison.Ordinal))
            {
                Console.Error.WriteLine(eventArgs.Data);
            }
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var payload = new Dictionary<string, object?>
        {
            ["command"] = command,
            ["timeoutMs"] = Math.Max(1, (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue)),
        };
        if (prompt is not null)
        {
            payload["prompt"] = prompt;
        }

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload, JsonOptions))
            .ConfigureAwait(false);
        process.StandardInput.Close();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException(command == "login"
                ? "Login timed out."
                : "The Grok Build SDK request timed out.");
        }

        string errorText = LastNonEmptyLine(stderr.ToString());
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText)
                ? "The Grok Build SDK helper failed."
                : errorText);
        }

        string json = FirstJsonLine(stdout.ToString());
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("The Grok Build SDK helper returned no result.");
        }

        try
        {
            T? parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
            return parsed ?? throw new InvalidOperationException("The Grok Build SDK helper returned no result.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The Grok Build SDK helper returned an invalid result.");
        }
    }

    private static string FindHelper()
    {
        foreach (string candidate in HelperCandidates())
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException(
            "The Grok Build browser SDK helper is missing. Rebuild the CLI so sdk/browser-sdk.mjs is copied beside grokbuild.");
    }

    private static IEnumerable<string> HelperCandidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "sdk", "browser-sdk.mjs");
        yield return Path.Combine(AppContext.BaseDirectory, "browser-sdk.mjs");

        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            yield return Path.Combine(directory.FullName, "GrokBuild.Cli", "sdk", "browser-sdk.mjs");
            yield return Path.Combine(directory.FullName, "sdk", "browser-sdk.mjs");
            directory = directory.Parent;
        }
    }

    private static string FindNode()
    {
        string? fromPath = FindOnPath("node.exe") ?? FindOnPath("node");
        if (fromPath is not null)
        {
            return fromPath;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string candidate = Path.Combine(programFiles, "nodejs", "node.exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        throw new InvalidOperationException("Node.js 22.13 or later is required for grokbuild auth login.");
    }

    private static string? FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(directory.Trim('"'), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string FirstJsonLine(string text)
    {
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('{'))
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    private static string LastNonEmptyLine(string text)
    {
        string[] lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length > 0 && !trimmed.StartsWith("Open this URL to sign in:", StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    internal sealed record AuthStatus(string Status, string? Email, long? ApiKeyExpiresAtMs);

    private sealed record AskReply(string Text);
}
