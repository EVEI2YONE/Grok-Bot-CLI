# grokbuild CLI reference

CLI contract for agents. `grokbuild` sends a prompt to a fresh headless Grok Build agent. It does not use the Grok Build desktop app or existing desktop chats. JSON schemas below use TypeScript-like notation.

## Preconditions

- Windows x64.
- .NET 10 Runtime.
- Node.js 22.13 or later for browser login and browser-backed `ask`.
- The pinned local `@cursor/sdk` 1.7.0 files under `GrokBuild.Cli/sdk/` are copied beside `grokbuild`.
- Either `grokbuild auth login` has saved an SDK login, or `CURSOR_API_KEY` is set in the process environment that launches the CLI.
- Keyed `ask` also needs the official Windows x64 SDK Bridge v1.7.0 at `sdk-bridge/bin/cursor-sdk-bridge.exe` beside `grokbuild`. The 131 MB executable is not stored in this repository. Copy the official archive contents into that directory before a keyed request.
- Keep credentials out of command arguments, prompt files, logs, and shared configuration. The CLI never prints a key.

## Recommended call sequence

1. `grokbuild auth status --json`. Agents must not run `auth login`; that command is interactive and opens a browser.
2. If status is `logged-out` and `CURSOR_API_KEY` is unset, stop and ask a human to run `grokbuild auth login`.
3. `grokbuild ask --prompt-file "<path>" --timeout 120 --json`.

Each `ask` is a fresh isolated local agent. Reusing the CLI session means reusing the saved SDK login or the keyed environment, not conversation history.

## Syntax rules

- Commands and flags are case-sensitive.
- Flags with values take the value as the next separate argument, for example `--timeout 120`. `--timeout=120` is rejected.
- `--json` writes one line of compact JSON to stdout on success.
- Errors are written to stderr.

## Commands

### help

```text
grokbuild
grokbuild help
grokbuild --help
grokbuild -h
```

Prints the help text to stdout and exits with 0.

### auth login

```text
grokbuild auth login [--timeout <seconds>] [--json]
```

Interactive. Opens the SDK browser flow, saves an expiring personal key in the SDK credential store, and never prints the key. Default timeout is 300 seconds. `--timeout` is valid only for `login`.

Text: `Logged in.` or `Logged in as <email>.`

`--json` schema:

```ts
type AuthStatus = {
  status: "logged-in" | "logged-out";
  email?: string;
  apiKeyExpiresAtMs?: number;
};
```

### auth status

```text
grokbuild auth status [--json]
```

Reports whether a saved browser login is present. Does not print the key.

Text: `Logged in.` or `Logged in as <email>.` when signed in; otherwise `Logged out.`

### auth logout

```text
grokbuild auth logout [--json]
```

Forgets the saved browser login on this machine.

### ask

```text
grokbuild ask [<prompt> | --prompt-file <path> | --stdin] [--timeout <seconds>] [--json]
grokbuild ask [flags] -- <prompt>
```

| Input | Default | Rules |
|---|---|---|
| `<prompt>` | none | Exactly one positional prompt. |
| `--prompt-file <path>` | none | Reads the whole file as UTF-8. Max once. |
| `--stdin` | none | Reads stdin until end of stream as UTF-8. If no prompt and no `--prompt-file` are given and stdin is redirected, stdin is read anyway. |
| `--timeout <seconds>` | `120` | Max once. Finite number, 0.001 to 86400 inclusive. |
| `--json` | off | JSON output. |

Only one prompt source is allowed. The prompt must not be empty or whitespace-only.

When `CURSOR_API_KEY` is set, `ask` uses the keyed SDK Bridge transport and does not read the browser login store. Otherwise `ask` uses the saved browser login. `ask` stays noninteractive: a missing, expired, or rejected login fails and tells the caller to run `grokbuild auth login`.

The browser-backed path strips `GROK_BUILD_API_KEY`, `CURSOR_API_KEY`, `CURSOR_API_KEY_FILE`, `CURSOR_SERVICE_ACCOUNT_KEY`, `CURSOR_AUTH_TOKEN`, and `CURSOR_POD_IDENTITY_SOCKET` from the helper environment. The helper confirms the account through `Cursor.me()` and requires exact model id `grok-4.7`. It creates a fresh isolated local agent, requests sandboxing when the local sandbox helper is present, and retries without sandbox if the SDK reports that sandboxing is not supported.

Text: the reply, followed by a newline.

`--json` schema:

```ts
type Ask = {
  text: string;
};
```

## Errors

Without `--json`, stderr is `Error: <message>`. Exit codes are 0 for success, 1 for runtime errors, 2 for invalid usage, and 130 for Ctrl+C.

## Build from source

Requires the .NET 10 SDK.

```powershell
dotnet build .\GrokBuild.Cli\GrokBuild.Cli.csproj -c Release
& .\GrokBuild.Cli\bin\Release\net10.0\grokbuild.exe --help
```

## .NET SDK

Reference `GrokBuild.Sdk/GrokBuild.Sdk.csproj` for the keyed transport. Browser login is implemented by `GrokBuild.Cli`.

```csharp
using GrokBuild.Sdk;

using var cancellation = new CancellationTokenSource();
var client = new GrokBuildClient();
var reply = await client.AskAsync(
    "Explain what a hash table does.",
    TimeSpan.FromSeconds(120),
    cancellation.Token);
Console.WriteLine(reply.Text);
```
