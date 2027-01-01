using System.Globalization;
using System.Text;
using System.Text.Json;
using GrokBot.Desktop;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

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

    if (args is ["ask" or "bots" or "usage" or "doctor", "--help" or "-h"])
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
    Console.Error.WriteLine($"grokbot: {error.Message}");
    Console.Error.WriteLine("Run grokbot --help for usage.");
    return 2;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("grokbot: Cancelled.");
    return 130;
}
catch (Exception error)
{
    Console.Error.WriteLine($"grokbot: {error.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= onCancel;
}

static AskOptions ParseAsk(string[] arguments)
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
            case "--bot":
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
        return await File.ReadAllTextAsync(options.PromptFile, Encoding.UTF8, cancellationToken);
    }

    if (options.Stdin || Console.IsInputRedirected)
    {
        return await Task.Run(Console.In.ReadToEnd, cancellationToken).WaitAsync(cancellationToken);
    }

    throw new UsageException("Provide prompt text, --prompt-file, or input on stdin.");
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
      grokbot --help

    ask sends the prompt to the selected conversation in Grok Bot and prints the reply.
    With no prompt argument or --prompt-file, ask reads redirected stdin.
    The default bot is Local. Use -- before prompt text that starts with a dash.
    The default timeout is 120 seconds.

    bots lists the conversations available through the Grok Bot desktop app.
    usage reads the account usage displayed in the app.
    doctor checks that the app exposes the controls the bridge relies on.
    --json prints a reply object for ask, an array of names for bots, or a usage object for usage.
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
