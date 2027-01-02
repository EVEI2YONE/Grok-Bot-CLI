using System.Globalization;
using System.Text;
using System.Text.Json;
using GrokBuild.Sdk;

namespace GrokBuild.Cli;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private const string UsageText = """
        Usage:
          grokbuild ask [prompt | --prompt-file <path> | --stdin] [--json] [--timeout <seconds>]
          grokbuild auth login [--timeout <seconds>] [--json]
          grokbuild auth status [--json]
          grokbuild auth logout [--json]
          grokbuild --help

        Commands:
          ask                     Send a prompt to the headless Grok Build runtime.
          auth login              Sign in through the browser and save an SDK key.
          auth status             Show whether a saved browser login is present.
          auth logout             Forget the saved browser login on this machine.
          help                    Show this help message.

        Options (ask):
          --prompt-file <path>    Read the UTF-8 prompt from a file.
          --stdin                 Read the UTF-8 prompt from standard input.
                                  (Used automatically when stdin is redirected and no prompt is given.)
          --json                  Print the reply as a single JSON object: {"text":"..."}.
          --timeout <seconds>     Wait up to <seconds> for a reply (0.001 to 86400).
          -h, --help              Show this help message.

        ask uses CURSOR_API_KEY when that variable is set. Otherwise it uses the
        saved browser login from grokbuild auth login. ask stays noninteractive.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        if (args.Length == 0)
        {
            Console.Error.WriteLine("Error: missing command.");
            Console.Error.WriteLine(UsageText);
            return 2;
        }

        var command = args[0];
        if (IsHelpFlag(command) || command.Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(UsageText);
            return 0;
        }

        if (command.Equals("auth", StringComparison.OrdinalIgnoreCase))
        {
            return await RunAuthAsync(args.AsSpan(1).ToArray());
        }

        if (!command.Equals("ask", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Error: unknown command '{command}'.");
            Console.Error.WriteLine(UsageText);
            return 2;
        }

        return await RunAskAsync(args.AsSpan(1).ToArray());
    }

    private static async Task<int> RunAuthAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Error: missing auth command. Use login, status, or logout.");
            Console.Error.WriteLine(UsageText);
            return 2;
        }

        if (IsHelpFlag(args[0]) || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(UsageText);
            return 0;
        }

        var action = args[0];
        if (!action.Equals("login", StringComparison.OrdinalIgnoreCase)
            && !action.Equals("status", StringComparison.OrdinalIgnoreCase)
            && !action.Equals("logout", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Error: unknown auth command '{action}'.");
            Console.Error.WriteLine(UsageText);
            return 2;
        }

        var jsonOutput = false;
        TimeSpan? timeout = null;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (IsHelpFlag(arg))
            {
                Console.WriteLine(UsageText);
                return 0;
            }

            if (arg == "--json")
            {
                jsonOutput = true;
                continue;
            }

            if (arg == "--timeout")
            {
                if (!action.Equals("login", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("Error: --timeout is only valid for auth login.");
                    return 2;
                }

                if (timeout.HasValue)
                {
                    Console.Error.WriteLine("Error: --timeout may only be specified once.");
                    return 2;
                }

                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("Error: --timeout requires a value in seconds.");
                    return 2;
                }

                var rawTimeout = args[++i];
                if (!double.TryParse(rawTimeout, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    || !double.IsFinite(seconds)
                    || seconds < 0.001 || seconds > 86400)
                {
                    Console.Error.WriteLine("Error: --timeout requires a duration between 0.001 and 86400 seconds.");
                    return 2;
                }

                timeout = TimeSpan.FromSeconds(seconds);
                continue;
            }

            Console.Error.WriteLine($"Error: unknown option '{arg}'.");
            return 2;
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var status = action.ToLowerInvariant() switch
            {
                "login" => await BrowserSdk.LoginAsync(timeout, cts.Token),
                "logout" => await BrowserSdk.LogoutAsync(cts.Token),
                _ => await BrowserSdk.StatusAsync(cts.Token),
            };

            if (jsonOutput)
            {
                Console.WriteLine(JsonSerializer.Serialize(status, JsonOptions));
            }
            else if (status.Status == "logged-in")
            {
                Console.WriteLine(string.IsNullOrWhiteSpace(status.Email)
                    ? "Logged in."
                    : $"Logged in as {status.Email}.");
            }
            else
            {
                Console.WriteLine("Logged out.");
            }

            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("Error: cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunAskAsync(string[] args)
    {
        string? positionalPrompt = null;
        string? promptFile = null;
        var useStdin = false;
        var jsonOutput = false;
        TimeSpan? timeout = null;
        var endOfOptions = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];

            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && IsHelpFlag(arg))
            {
                Console.WriteLine(UsageText);
                return 0;
            }

            if (!endOfOptions && arg == "--json")
            {
                jsonOutput = true;
                continue;
            }

            if (!endOfOptions && arg == "--stdin")
            {
                useStdin = true;
                continue;
            }

            if (!endOfOptions && arg == "--prompt-file")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("Error: --prompt-file requires a file path.");
                    return 2;
                }

                if (promptFile is not null)
                {
                    Console.Error.WriteLine("Error: --prompt-file may only be specified once.");
                    return 2;
                }

                promptFile = args[++i];
                continue;
            }

            if (!endOfOptions && arg == "--timeout")
            {
                if (timeout.HasValue)
                {
                    Console.Error.WriteLine("Error: --timeout may only be specified once.");
                    return 2;
                }

                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("Error: --timeout requires a value in seconds.");
                    return 2;
                }

                var rawTimeout = args[++i];
                if (!double.TryParse(rawTimeout, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                    || !double.IsFinite(seconds)
                    || seconds < 0.001 || seconds > 86400)
                {
                    Console.Error.WriteLine("Error: --timeout requires a duration between 0.001 and 86400 seconds.");
                    return 2;
                }

                timeout = TimeSpan.FromSeconds(seconds);
                continue;
            }

            if (!endOfOptions && arg.StartsWith('-'))
            {
                Console.Error.WriteLine($"Error: unknown option '{arg}'.");
                return 2;
            }

            if (positionalPrompt is not null)
            {
                Console.Error.WriteLine("Error: multiple positional prompts were provided.");
                return 2;
            }

            positionalPrompt = arg;
        }

        var explicitSources = (positionalPrompt is not null ? 1 : 0)
            + (promptFile is not null ? 1 : 0)
            + (useStdin ? 1 : 0);

        if (explicitSources > 1)
        {
            Console.Error.WriteLine("Error: specify only one of a positional prompt, --prompt-file, or --stdin.");
            return 2;
        }

        if (explicitSources == 0)
        {
            if (Console.IsInputRedirected)
            {
                useStdin = true;
            }
            else
            {
                Console.Error.WriteLine("Error: no prompt provided. Pass a prompt, --prompt-file <path>, --stdin, or pipe input.");
                return 2;
            }
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            string prompt;
            if (promptFile is not null)
            {
                prompt = await File.ReadAllTextAsync(promptFile, Encoding.UTF8, cts.Token);
            }
            else if (useStdin)
            {
                prompt = await Task.Run(Console.In.ReadToEnd, cts.Token).WaitAsync(cts.Token);
            }
            else
            {
                prompt = positionalPrompt!;
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                Console.Error.WriteLine("Error: prompt is empty.");
                return 2;
            }

            var reply = BrowserSdk.HasKeyedTransport()
                ? await new GrokBuildClient().AskAsync(prompt, timeout, cts.Token)
                : await BrowserSdk.AskAsync(prompt, timeout, cts.Token);

            if (jsonOutput)
            {
                Console.WriteLine(JsonSerializer.Serialize(new JsonReply(reply.Text), JsonOptions));
            }
            else
            {
                Console.WriteLine(reply.Text);
            }

            return 0;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("Error: cancelled.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static bool IsHelpFlag(string arg) =>
        arg is "-h" or "--help" or "/?";

    private sealed record JsonReply(string Text);
}
