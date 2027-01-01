# Grok Bot desktop bridge

Use the `grokbot` command or the .NET client to list bot conversations, send text prompts, and read account usage through the signed-in Grok Bot Windows app. Replies come from the conversation displayed in the app. Messages sent through the bridge become part of that conversation.

## Requirements

- Windows and an interactive, unlocked desktop session.
- Grok Bot open and signed in under the same Windows user as the command or SDK caller. Open the target conversation at least once in the app before using it through the bridge.
- The .NET 10 Desktop Runtime to run a framework-dependent build, or the .NET 10 SDK to build from source.

## Run the packaged CLI

From this directory in PowerShell:

```powershell
$grokbot = '.\release\grokbot.exe'
& $grokbot bots
& $grokbot ask 'Summarize the last thing we discussed.'
& $grokbot ask 'What should I do next?' --bot 'Local' --timeout 120
& $grokbot ask --bot 'Local' --prompt-file '.\prompt.txt' --json
Get-Content -Raw '.\prompt.txt' | & $grokbot ask --json
& $grokbot bots --json
& $grokbot create-bot 'Research Bot' --shape star --color violet
& $grokbot usage
& $grokbot usage --json --timeout 30
```

`ask` defaults to the `Local` bot. Use `bots` to get the names available in the app and pass the desired name with `--bot`. Supply the prompt as an argument, from a UTF-8 file, or via redirected stdin. Use `--stdin` to explicitly read standard input to end of stream. For a prompt that begins with a dash, place `--` immediately before the prompt and put all options first. `--timeout` takes seconds and defaults to 120. The deadline includes waiting for another bridge operation, selecting the conversation, and waiting for the reply.

On success, stdout contains the reply text or, for `bots`, one name per line. With `--json`, `ask` returns an object with string fields `bot` and `text` and `bots` returns an array of strings. Errors go to stderr. Exit codes are 0 for success, 2 for invalid usage, 1 for runtime errors including timeouts, and 130 for Ctrl+C cancellation. Cancelling or timing out after sending can leave the message and its eventual reply in the conversation. Check the conversation before retrying.

### Creating a bot

```
grokbot create-bot <name> [--shape <shape>] [--color <color>] [--json]
```

`create-bot` opens the app's New Bot dialog, enters the name, optionally picks a character shape and color, and creates the bot. It refuses if a bot with that name already exists. Shapes are blob, cloud, square, sparkle, clover, heart, flower, teardrop, tablet, wedge, house, star, hex and snowflake. Colors are Black, Brown, Red, Orange, Yellow, Lemon, Green, Cyan, Blue, Violet, Magenta and Gray. If creation fails, the command closes the dialog. On success it prints the new bot's name, or with `--json` an object with a `name` field.

### Account usage

`usage` reads the signed-in account's usage page and takes no `--bot` argument. The installed app shows the plan, weekly usage percentage, on-demand monthly limit (which can be `None`), usage period, reset date, and time remaining. The app does not expose an absolute weekly limit, an exact reset timestamp, or input, output, or cache token counts on that page. The command reports missing values as `Unavailable` in text or `null` in JSON.

The JSON object includes `plan`, `weeklyUsagePercent`, `weeklyLimit`, `onDemandMonthlyLimit`, `resetDate`, `resetsIn`, `usagePeriod`, `resetAt`, and `tokens`. When available, the `tokens` object contains `inputTokens`, `outputTokens`, `cachedInputTokens`, and `cacheWriteInputTokens`.

## Build the CLI from source

```powershell
dotnet build .\GrokBot.Cli\GrokBot.Cli.csproj -c Release
& .\GrokBot.Cli\bin\Release\net10.0-windows\grokbot.exe --help
```

## .NET client

Target `net10.0-windows`. Replace the project path below with the path to your project and run the command from the bridge directory to add a project reference to the library.

```powershell
dotnet add .\MyApp\MyApp.csproj reference .\GrokBot.Desktop\GrokBot.Desktop.csproj
```

```csharp
using GrokBot.Desktop;

using var cancellation = new CancellationTokenSource();
var client = new GrokBotClient();

IReadOnlyList<string> bots = await client.ListBotsAsync(cancellation.Token);
GrokBotReply reply = await client.AskAsync(
    "Summarize the last thing we discussed.",
    bot: "Local",
    timeout: TimeSpan.FromSeconds(120),
    cancellationToken: cancellation.Token);

Console.WriteLine(reply.Text);

GrokBotUsage usage = await client.GetUsageAsync(
    timeout: TimeSpan.FromSeconds(30),
    cancellationToken: cancellation.Token);
Console.WriteLine(usage.WeeklyUsagePercent is double percent
    ? $"Weekly usage: {percent}%"
    : "Weekly usage unavailable");
```

## Desktop behavior

The bridge works through Windows UI Automation. It selects the existing conversation for the requested bot and reads the reply from that same conversation. It checks for an existing draft before entering the prompt. Send or save that draft yourself if it blocks the request.

Bridge operations are serialized. Keep the app open in an interactive desktop session. If Windows prevents the bridge from bringing Grok Bot to the foreground, bring it forward manually before running the command. Avoid interacting with the app until the operation completes. The bridge handles text prompts and text replies and depends on the controls exposed by the app, which can change after an update.
