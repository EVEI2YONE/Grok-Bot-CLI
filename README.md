# grokbot CLI reference

CLI contract for agents. `grokbot` drives the Grok Bot Windows desktop app through Windows UI Automation and `SendInput`. JSON schemas below use TypeScript-like notation. Every listed field is always present; unavailable values are `null`.

## Preconditions

- Windows, in an interactive, unlocked desktop session. The CLI must run in the same Windows session as the app.
- Exactly one process named `Grok Bot` has a main window titled `Grok Bot`. The app is open and signed in. The CLI does not check the lock state or sign-in state directly.
- Microsoft.NETCore.App 10.0 and Microsoft.WindowsDesktop.App 10.0 runtime (.NET 10 Desktop Runtime).
- The app UI uses the English control names the CLI looks up. Run `doctor` to check them.

## Recommended call sequence

1. `grokbot doctor --json`. Continue only on exit code 0.
2. `grokbot bots --json`. Choose an exact name from the result.
3. Optional: `grokbot create-bot "<name>" --json`, only if no existing name matches case-insensitively.
4. `grokbot ask --bot "<name>" --prompt-file "<path>" --timeout 120 --json`.
5. Optional: `grokbot usage --json`, at any point between other commands.

Wait for each command to exit before starting the next.

## Syntax rules

- Commands and flags are case-sensitive.
- Flags with values take the value as the next separate argument, for example `--bot Local`. `--bot=Local` is rejected. The value must not be empty or whitespace, and must not start with `--`.
- Errors are written to stderr as JSON when any argument is exactly `--json`, including after `--`.
- `--json` writes one line of compact JSON to stdout on success.
- Error output never goes to stdout, except for `doctor` checks that report missing controls (see `doctor`).

## Commands

### help

```text
grokbot
grokbot help
grokbot --help
grokbot -h
grokbot <ask|bots|usage|doctor|create-bot> --help
grokbot <ask|bots|usage|doctor|create-bot> -h
```

Prints the help text to stdout and exits with 0. Always text; no JSON form.

### doctor

```text
grokbot doctor [--json]
```

No other flags. Timeout is fixed at 120 seconds. Checks the current app window once; it does not wait for controls to load.

Text: six lines, in this order:

```text
OK: Grok Bot window
OK: Bot list (<n> bots)
OK: Conversation heading
OK: Conversation transcript
OK: Prompt composer
OK: Send button (may be hidden while the composer is empty)
```

A missing control is printed as `Missing: <control>`. The bot count is omitted when the bot list is missing. The send-button suffix ` (may be hidden while the composer is empty)` is printed whether or not the button is found. The send-button check also passes for any button with class `sand-prompt-send`, including the `Start voice chat` button shown when the composer is empty.

`--json` schema:

```ts
type Doctor = string[]; // the same six lines, same order
```

If any control is missing, `doctor` still writes the full list to stdout and exits with 1. It writes nothing to stderr in that case. If the app window cannot be found, or more than one is found, it writes an error to stderr, writes nothing to stdout, and exits with 1.

### bots

```text
grokbot bots [--json]
```

No other flags. Timeout is fixed at 120 seconds. Waits until the sidebar list is unchanged for 1 second. Trailing status suffixes `, Main Bot`, `, Unread activity` and `, Working` are removed from each name.

Text: one bot name per line, in sidebar order.

`--json` schema:

```ts
type Bots = string[]; // non-empty
```

### ask

```text
grokbot ask [<prompt> ... | --prompt-file <path> | --stdin] [--bot <name>] [--timeout <seconds>] [--json]
grokbot ask [flags] -- <prompt> ...
```

| Input | Default | Rules |
|---|---|---|
| `<prompt> ...` | none | Multiple arguments are joined with one space. Any argument starting with `-` before `--` is an error unless it is a known flag. Everything after `--` is prompt text. |
| `--prompt-file <path>` | none | Reads the whole file as UTF-8. Max once. A relative path is relative to the CLI's working directory. |
| `--stdin` | none | Reads stdin until end of stream as UTF-8. If no prompt and no `--prompt-file` are given and stdin is redirected, stdin is read anyway. |
| `--bot <name>` | `Local` | Max once. Trimmed. Matched case-insensitively against the name from `bots` or the full sidebar label. Exactly one bot must match. |
| `--timeout <seconds>` | `120` | Max once. Finite number, 0.001 to 86400 inclusive; fractions use `.`. |
| `--json` | off | JSON output. |

Only one prompt source is allowed. The prompt must not be empty or whitespace-only and must not contain NUL (`\0`); a NUL character exits with 1 and error type `error`. Invalid UTF-8 from a file or stdin is rejected. A byte order mark selects the encoding it indicates.

Line endings are converted to `\n`. Trailing whitespace is removed; leading whitespace is kept. Newlines are typed as Shift+Enter.

Behavior:
- Fails if the currently open composer or the target conversation's composer contains a draft, or if the app is generating a reply.
- Switches to the requested bot if it is not already open. It does not switch back afterwards.
- Brings the app to the foreground, restoring the window if minimized, and may click the composer. On exit it tries to restore the previously focused window.
- Sends the prompt as a new message in that bot's existing conversation.
- Polls every 200 ms. Returns when at least one new reply from that bot exists, the collected reply has not changed for 3 seconds, no generation indicator is present, and the composer is empty. This is a heuristic.
- If it fails before sending, it tries to clear composer text that is a prefix of the prompt. If it cannot, the error message ends with `A partial draft from the bridge may remain in the Grok Bot composer.`. Any other composer text is left unchanged without that warning.

Text: every new message from that bot after the sent prompt, in order, joined by two `\n` characters, followed by a newline.

`--json` schema:

```ts
type Ask = {
  bot: string;  // bot name as returned by bots
  text: string; // same combined reply as text output
};
```

### create-bot

```text
grokbot create-bot <name> [--shape <shape>] [--color <color>] [--json]
```

| Input | Default | Rules |
|---|---|---|
| `<name>` | required | Exactly one argument; quote names with spaces. Must not start with `-`. `--` is not supported. Trimmed. Must not be empty or contain NUL, `\n` or `\r`. |
| `--shape <shape>` | app default | Max once. Case-insensitive. One of: `blob`, `cloud`, `square`, `sparkle`, `clover`, `heart`, `flower`, `teardrop`, `tablet`, `wedge`, `house`, `star`, `hex`, `snowflake`. |
| `--color <color>` | app default | Max once. Case-insensitive. One of: `Black`, `Brown`, `Red`, `Orange`, `Yellow`, `Lemon`, `Green`, `Cyan`, `Blue`, `Violet`, `Magenta`, `Gray`. |
| `--json` | off | JSON output. |

No `--timeout`; timeout is fixed at 120 seconds. Fails with exit code 1, without opening the dialog, if an existing bot name equals the trimmed name case-insensitively. An unknown shape or color exits with 1 and error type `error`, not 2. On success, the new bot is in the bot list. On failure after opening the dialog, the CLI tries to close it with `Cancel`, or `Close dialog`.

Text: the trimmed bot name.

`--json` schema:

```ts
type CreateBot = {
  name: string; // trimmed name that was created
};
```

### usage

```text
grokbot usage [--json] [--timeout <seconds>]
```

`--timeout <seconds>`: default `120`; max once; finite number from 0.001 to 86400 inclusive. No other flags; `--bot` is rejected.

Reads the account usage panel and waits until the parsed values are unchanged for 1 second. Afterwards it tries to close a settings dialog it opened, or restore the previous settings tab if settings were already open.

Text: twelve lines, in this order. Missing values are `Unavailable`. Numbers use invariant culture.

```text
Plan: <string>
Weekly usage: <number>%
Weekly limit: <string>
On-demand monthly limit: <string>
Usage period: <string>
Reset date: <string>
Resets in: <string>
Exact reset time: <ISO 8601 round-trip timestamp>
Input tokens: <integer>
Output tokens: <integer>
Cached input tokens: <integer>
Cache-write input tokens: <integer>
```

`--json` schema:

```ts
type Usage = {
  plan: string | null;
  weeklyUsagePercent: number | null; // percent, e.g. 42 means 42%
  weeklyLimit: string | null;
  onDemandMonthlyLimit: string | null;
  resetDate: string | null;
  resetsIn: string | null;
  usagePeriod: string | null;
  resetAt: string | null;            // ISO 8601 date-time with offset; only if resetDate parses as a zoned time
  tokens: null | {
    inputTokens: number | null;       // integer
    outputTokens: number | null;      // integer
    cachedInputTokens: number | null; // integer
    cacheWriteInputTokens: number | null; // integer
  };
};
```

`tokens` is `null` when all four token counts are unavailable. At least one of `weeklyUsagePercent`, `plan`, `resetsIn` or the reset text must be present; otherwise the command times out.

## Errors

With `--json` present anywhere in the arguments, stderr is one JSON line:

```ts
type Error = {
  error: {
    type: "usage" | "cancelled" | "timeout" | "error";
    message: string;
  };
};
```

| `type` | Exit code | Meaning |
|---|---|---|
| `usage` | 2 | Invalid command, flag or argument combination; empty prompt; invalid UTF-8. |
| `cancelled` | 130 | Ctrl+C. `message` is `Cancelled.` |
| `timeout` | 1 | A `TimeoutException` reached the CLI. |
| `error` | 1 | Any other failure, including app or UI failures and invalid values rejected by the library. |

Without `--json`, stderr is `grokbot: <message>`. For usage errors, a second line `Run grokbot --help for usage.` follows.

The error object has no field saying whether a message was sent. Only the message text can indicate it:
- `Timed out after submission. Check the Grok Bot conversation before retrying.`
- `Timed out waiting for the Grok Bot desktop app.`: timed out before the send or create action.
- `Grok Bot reported an error after submission: <text>. Check the conversation before retrying.`
- `The Grok Bot composer already contains a draft. Clear it before using the bridge.`
- `Wait for Grok Bot to finish its current reply.`

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Success. |
| 1 | Runtime error, timeout, or `doctor` found a missing control. |
| 2 | Invalid usage. |
| 130 | Cancelled with Ctrl+C. |

## Timeouts

- Default: 120 seconds for every command. Only `ask` and `usage` accept `--timeout`.
- The clock starts when the desktop operation starts. Reading a prompt file or stdin happens before that and is not covered; close stdin after writing the prompt.
- Covers waiting for the mutex, finding the app, switching conversations, sending, and waiting for the reply.
- Checking is cooperative. A blocking UI Automation call can run past the deadline and hold the mutex meanwhile.
- A timeout or Ctrl+C stops only the CLI. It does not stop generation in the app or undo a sent message or created bot.
- If a timeout happens before sending and the CLI cannot clear its partial draft, the error is reported as type `error` instead of `timeout`.

## Rules for agents

1. Run one `grokbot` command at a time. All commands except help take the session-wide mutex `Local\GrokBot.Desktop.Conversation`. A concurrent command waits, and that wait counts against its timeout.
2. After `ask` times out, is cancelled, or exits non-zero for any reason other than exit code 2, do not retry until you have checked the target bot's conversation in the app for the prompt. The CLI has no command that reads a conversation. Inspect the conversation in the app UI, and only retry if the prompt is absent.
3. After `create-bot` fails, times out or is cancelled, run `grokbot bots --json` and check for the name before retrying.
4. Do not interact with the app, keyboard or mouse while a command is running. Do not hold Shift, Ctrl, Alt or Windows keys; typing fails if one is down.
5. Use `--prompt-file` or `--stdin` for multiline or non-ASCII prompts, encoded as UTF-8. For stdin in Windows PowerShell, make sure the pipe writes UTF-8.
6. For a prompt that starts with `-`, put all flags first and then `--`: `grokbot ask --bot Local --json -- "-text"`.
7. Existing drafts are never overwritten. If `ask` fails because of a draft, or reports that a partial draft may remain, ask a human to send or clear the draft in the app. Do not clear a draft automatically.
8. `create-bot` fails on a duplicate name, compared case-insensitively. Run `bots` first and pick a different name or use the existing bot.

## Known limitations

- Text prompts and text replies only. No attachments, and no command to read conversation history.
- Depends on English accessible names and internal CSS classes. An app update or a different UI language can break selectors.
- Reply completion is heuristic. A pause of 3 seconds without a recognized generation indicator can return an incomplete reply.
- App errors are detected only in new messages of up to 300 characters after the prompt, matching phrases such as `something went wrong`, `an error occurred`, `failed to respond`, `response failed` or `try again later`. A normal reply containing one of these phrases also fails the command.
- Messages are tracked by UI Automation runtime IDs. If the app recreates transcript elements, old messages can appear as new.
- If any bot is marked `Working` in the sidebar, `ask` fails before sending with `Wait for Grok Bot to finish its current reply.`
- `usage` looks for menus only inside the main window. The account menu is closed during cleanup only if its button supports the ExpandCollapse pattern. Cleanup failures are silent.
- The app is identified only by process name and window title.

## Build from source

Requires the .NET 10 SDK.

```powershell
dotnet build .\GrokBot.Cli\GrokBot.Cli.csproj -c Release
& .\GrokBot.Cli\bin\Release\net10.0-windows\grokbot.exe --help
```

## .NET client

Target `net10.0-windows` and add a project reference:

```powershell
dotnet add .\MyApp\MyApp.csproj reference .\GrokBot.Desktop\GrokBot.Desktop.csproj
```

Namespace `GrokBot.Desktop`. Methods of `GrokBotClient`:

```csharp
Task<IReadOnlyList<string>> ListBotsAsync(CancellationToken cancellationToken = default);
Task<GrokBotReply> AskAsync(string prompt, string bot = "Local", TimeSpan? timeout = null, CancellationToken cancellationToken = default);
Task<IReadOnlyList<string>> CheckAsync(CancellationToken cancellationToken = default);
Task<string> CreateBotAsync(string name, string? shape = null, string? color = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
Task<GrokBotUsage> GetUsageAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);
```

Errors: `GrokBotException` (extends `InvalidOperationException`), `TimeoutException`, `ArgumentException`, `OperationCanceledException`.
