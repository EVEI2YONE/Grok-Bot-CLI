using System.Globalization;
using System.Text;
using System.Text.Json;
using GrokBot.Desktop;

Encoding? previousInputEncoding = null;
Encoding? previousOutputEncoding = null;
try
{
    previousInputEncoding = Console.InputEncoding;
    previousOutputEncoding = Console.OutputEncoding;
    Console.InputEncoding = Encoding.UTF8;
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (IOException)
{
    // Keep the default encodings when the console does not allow changing them.
}

using var cancellation = new CancellationTokenSource();
ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
Console.CancelKeyPress += onCancel;

try
{
    if (args.Length == 0 || args is ["help" or "--help" or "-h"])
    {
        PrintHelp();
        return 0;
    }

    if (args is ["ask" or "bots" or "usage" or "doctor" or "create-bot" or "build", "--help" or "-h"])
    {
        PrintHelp();
        return 0;
    }

    var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    switch (args[0])
    {
        case "ask":
            var request = ParseAsk(args[1..]);
            var prompt = await ReadPromptAsync(request, cancellation.Token);
            if (string.IsNullOrWhiteSpace(prompt))
            {
                throw new UsageException("The prompt is empty.");
            }

            var reply = await new GrokBotClient().AskAsync(prompt, request.Bot, request.Timeout, cancellation.Token);
            Console.WriteLine(request.Json ? JsonSerializer.Serialize(reply, jsonOptions) : reply.Text);
            break;

        case "build":
            if (args is ["build", "ask" or "login" or "status" or "logout", "--help" or "-h"])
            {
                PrintHelp();
                break;
            }

            if (args.Length < 2)
                throw new UsageException("Specify build ask, login, status, or logout.");

            if (args[1] == "ask")
            {
                var buildRequest = ParseAsk(args[2..], allowBot: false);
                var buildPrompt = await ReadPromptAsync(buildRequest, cancellation.Token);
                if (string.IsNullOrWhiteSpace(buildPrompt))
                    throw new UsageException("The prompt is empty.");
                if (buildPrompt.Contains('\0'))
                    throw new ArgumentException("The prompt must not contain NUL characters.");

                var text = await BrowserBuildSdk.AskAsync(buildPrompt, buildRequest.Timeout, cancellation.Token);
                Console.WriteLine(buildRequest.Json ? JsonSerializer.Serialize(new { text }, jsonOptions) : text);
                break;
            }

            if (args.Length != 2 || args[1] is not ("login" or "status" or "logout"))
                throw new UsageException("Usage: grokbot build <login|status|logout|ask>");

            var status = await BrowserBuildSdk.AuthAsync(args[1], cancellation.Token);
            Console.WriteLine(status);
            break;

        case "bots":
            if (args.Length > 1 && args is not ["bots", "--json"])
            {
                throw new UsageException("Usage: grokbot bots [--json]");
            }

            var bots = await new GrokBotClient().ListBotsAsync(cancellation.Token);
            if (args.Length == 2)
            {
                Console.WriteLine(JsonSerializer.Serialize(bots, jsonOptions));
            }
            else
            {
                foreach (var bot in bots)
                {
                    Console.WriteLine(bot);
                }
            }
            break;

        case "doctor":
            if (args.Length > 1 && args is not ["doctor", "--json"])
            {
                throw new UsageException("Usage: grokbot doctor [--json]");
            }

            var checks = await new GrokBotClient().CheckAsync(cancellation.Token);
            if (args.Length == 2)
            {
                Console.WriteLine(JsonSerializer.Serialize(checks, jsonOptions));
            }
            else
            {
                foreach (var check in checks)
                {
                    Console.WriteLine(check);
                }
            }

            return checks.Any(check => check.StartsWith("Missing", StringComparison.Ordinal)) ? 1 : 0;

        case "create-bot":
            var create = ParseCreateBot(args[1..]);
            var created = await new GrokBotClient().CreateBotAsync(
                create.Name, create.Shape, create.Color, cancellationToken: cancellation.Token);
            Console.WriteLine(create.Json ? JsonSerializer.Serialize(new { name = created }, jsonOptions) : created);
            break;

        case "usage":
            var (includeJson, timeout) = ParseUsage(args[1..]);
            var usage = await new GrokBotClient().GetUsageAsync(timeout, cancellation.Token);
            if (includeJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(usage, jsonOptions));
            }
            else
            {
                PrintUsage(usage);
            }
            break;

        default:
            throw new UsageException($"Unknown command: {args[0]}");
    }

    return 0;
}
catch (UsageException error)
{
    WriteError(args, "usage", error.Message);
    if (!args.Contains("--json"))
        Console.Error.WriteLine("Run grokbot --help for usage.");
    return 2;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    WriteError(args, "cancelled", "Cancelled.");
    return 130;
}
catch (TimeoutException error)
{
    WriteError(args, "timeout", error.Message);
    return 1;
}
catch (Exception error)
{
    WriteError(args, "error", error.Message);
    return 1;
}
finally
{
    Console.CancelKeyPress -= onCancel;
    try
    {
        if (previousInputEncoding is not null)
            Console.InputEncoding = previousInputEncoding;
        if (previousOutputEncoding is not null)
            Console.OutputEncoding = previousOutputEncoding;
    }
    catch (IOException)
    {
    }
}

static void WriteError(string[] args, string type, string message)
{
    Console.Error.WriteLine(args.Contains("--json")
        ? JsonSerializer.Serialize(new { error = new { type, message } },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
        : $"grokbot: {message}");
}

static AskOptions ParseAsk(string[] arguments, bool allowBot = true)
{
    string? promptFile = null;
    string? bot = null;
    TimeSpan? timeout = null;
    var stdin = false;
    var json = false;
    var promptParts = new List<string>();

    for (var index = 0; index < arguments.Length; index++)
    {
        var argument = arguments[index];
        switch (argument)
        {
            case "--":
                promptParts.AddRange(arguments[(index + 1)..]);
                index = arguments.Length;
                break;
            case "--bot" when allowBot:
                if (bot is not null)
                {
                    throw new UsageException("Specify --bot once.");
                }
                bot = ReadValue(arguments, ref index, argument);
                break;
            case "--prompt-file":
                if (promptFile is not null)
                {
                    throw new UsageException("Specify --prompt-file once.");
                }
                promptFile = ReadValue(arguments, ref index, argument);
                break;
            case "--timeout":
                timeout = ReadTimeout(arguments, ref index, timeout);
                break;
            case "--stdin":
                stdin = true;
                break;
            case "--json":
                json = true;
                break;
            default:
                if (argument.StartsWith('-'))
                {
                    throw new UsageException($"Unknown option: {argument}");
                }
                promptParts.Add(argument);
                break;
        }
    }

    var hasPrompt = promptParts.Count > 0;
    if ((hasPrompt && promptFile is not null) || (stdin && (hasPrompt || promptFile is not null)))
    {
        throw new UsageException("Choose one prompt source: command-line text, --prompt-file, or --stdin.");
    }

    return new AskOptions(
        hasPrompt ? string.Join(' ', promptParts) : null,
        promptFile,
        stdin,
        bot ?? "Local",
        timeout,
        json);
}

static (string Name, string? Shape, string? Color, bool Json) ParseCreateBot(string[] arguments)
{
    const string usage = "Usage: grokbot create-bot <name> [--shape <shape>] [--color <color>] [--json]";
    string? name = null;
    string? shape = null;
    string? color = null;
    var json = false;
    for (var index = 0; index < arguments.Length; index++)
    {
        switch (arguments[index])
        {
            case "--shape" when shape is null:
                shape = ReadValue(arguments, ref index, "--shape");
                break;
            case "--color" when color is null:
                color = ReadValue(arguments, ref index, "--color");
                break;
            case "--json":
                json = true;
                break;
            default:
                if (name is not null || arguments[index].StartsWith('-'))
                {
                    throw new UsageException(usage);
                }
                name = arguments[index];
                break;
        }
    }

    if (string.IsNullOrWhiteSpace(name))
    {
        throw new UsageException(usage);
    }

    return (name, shape, color, json);
}

static (bool Json, TimeSpan? Timeout) ParseUsage(string[] arguments)
{
    var json = false;
    TimeSpan? timeout = null;
    for (var index = 0; index < arguments.Length; index++)
    {
        switch (arguments[index])
        {
            case "--json":
                json = true;
                break;
            case "--timeout":
                timeout = ReadTimeout(arguments, ref index, timeout);
                break;
            default:
                throw new UsageException($"Unknown option for usage: {arguments[index]}");
        }
    }

    return (json, timeout);
}

static TimeSpan ReadTimeout(string[] arguments, ref int index, TimeSpan? timeout)
{
    if (timeout.HasValue)
    {
        throw new UsageException("Specify --timeout once.");
    }

    var value = ReadValue(arguments, ref index, "--timeout");
    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        || !double.IsFinite(seconds) || seconds < 0.001 || seconds > 86400)
    {
        throw new UsageException("--timeout requires a duration between 0.001 and 86400 seconds.");
    }

    return TimeSpan.FromSeconds(seconds);
}

static string ReadValue(string[] arguments, ref int index, string option)
{
    if (++index == arguments.Length || string.IsNullOrWhiteSpace(arguments[index])
        || arguments[index].StartsWith("--", StringComparison.Ordinal))
    {
        throw new UsageException($"{option} requires a value.");
    }

    return arguments[index];
}

static async Task<string> ReadPromptAsync(AskOptions options, CancellationToken cancellationToken)
{
    if (options.Prompt is not null)
    {
        return options.Prompt;
    }

    if (options.PromptFile is not null)
    {
        using var reader = new StreamReader(
            options.PromptFile, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        return await ReadUtf8Async(reader, cancellationToken);
    }

    if (options.Stdin || Console.IsInputRedirected)
    {
        using var reader = new StreamReader(
            Console.OpenStandardInput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        return await ReadUtf8Async(reader, cancellationToken);
    }

    throw new UsageException("Provide prompt text, --prompt-file, or input on stdin.");
}

static async Task<string> ReadUtf8Async(StreamReader reader, CancellationToken cancellationToken)
{
    try
    {
        return await reader.ReadToEndAsync(cancellationToken);
    }
    catch (DecoderFallbackException)
    {
        throw new UsageException("The prompt is not valid UTF-8.");
    }
}

static void PrintUsage(GrokBotUsage usage)
{
    const string unavailable = "Unavailable";
    var weeklyPercent = usage.WeeklyUsagePercent?.ToString(CultureInfo.InvariantCulture);
    Console.WriteLine($"Plan: {usage.Plan ?? unavailable}");
    Console.WriteLine($"Weekly usage: {(weeklyPercent is null ? unavailable : weeklyPercent + "%")}");
    Console.WriteLine($"Weekly limit: {usage.WeeklyLimit ?? unavailable}");
    Console.WriteLine($"On-demand monthly limit: {usage.OnDemandMonthlyLimit ?? unavailable}");
    Console.WriteLine($"Usage period: {usage.UsagePeriod ?? unavailable}");
    Console.WriteLine($"Reset date: {usage.ResetDate ?? unavailable}");
    Console.WriteLine($"Resets in: {usage.ResetsIn ?? unavailable}");
    Console.WriteLine($"Exact reset time: {usage.ResetAt?.ToString("O", CultureInfo.InvariantCulture) ?? unavailable}");
    var tokens = usage.Tokens;
    Console.WriteLine($"Input tokens: {tokens?.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? unavailable}");
    Console.WriteLine($"Output tokens: {tokens?.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? unavailable}");
    Console.WriteLine($"Cached input tokens: {tokens?.CachedInputTokens?.ToString(CultureInfo.InvariantCulture) ?? unavailable}");
    Console.WriteLine($"Cache-write input tokens: {tokens?.CacheWriteInputTokens?.ToString(CultureInfo.InvariantCulture) ?? unavailable}");
}

static void PrintHelp() => Console.WriteLine("""
    Usage:
      grokbot ask [<prompt> | --prompt-file <path> | --stdin] [--bot <name>] [--timeout <seconds>] [--json]
      grokbot bots [--json]
      grokbot usage [--json] [--timeout <seconds>]
      grokbot doctor [--json]
      grokbot create-bot <name> [--shape <shape>] [--color <color>] [--json]
      grokbot build <login|status|logout>
      grokbot build ask [<prompt> | --prompt-file <path> | --stdin] [--timeout <seconds>] [--json]
      grokbot --help

    ask sends the prompt to the selected conversation in Grok Bot and prints the reply.
    With no prompt argument or --prompt-file, ask reads redirected stdin.
    The default bot is Local. Use -- before prompt text that starts with a dash.
    The default timeout is 120 seconds.

    bots lists the conversations available through the Grok Bot desktop app.
    usage reads the account usage displayed in the app.
    doctor checks that the app exposes the controls the bridge relies on.
    create-bot creates a new bot, optionally with a character shape and color.
    --json prints a reply object for ask, an array of names for bots, or a usage object for usage.
    build runs Grok Build headlessly through the Cursor SDK and its browser sign-in.
    Ctrl+C cancels the local operation.
    """);

internal sealed record AskOptions(
    string? Prompt,
    string? PromptFile,
    bool Stdin,
    string Bot,
    TimeSpan? Timeout,
    bool Json);

internal sealed class UsageException(string message) : Exception(message);
