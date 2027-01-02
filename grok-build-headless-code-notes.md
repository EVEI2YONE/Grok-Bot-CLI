# Grok Build code notes for a headless CLI

Use the public `@cursor/sdk` v1.7.0 for browser-first sign-in and subsequent requests. The user can sign in once without launching Grok Build Desktop or supplying a key manually. The SDK creates and saves an expiring personal API key. The local packages expose no supported flow that persists a Grok Build account session independently of Desktop and uses no API key.

## Installed Windows app

The inspected build is **3.37.16** (`resources/app/package.json:3`). `resources/app/product.json:627` names it Grok Build. Paths below are relative to the installation.

| Point of interest | What the code establishes |
| --- | --- |
| `resources/app/bin/grok-build.cmd` and `resources/app/out/cli.js:31` | The launcher runs `Cursor.exe` in Electron’s Node mode with `out/cli.js`. The message path uses `Fo()` for the local socket and `K0()` for `sendMessage`. |
| `resources/app/out/vs/workbench/workbench.anysphere-ui.js:21` | `kSf.run` resolves a desktop thread and submits via `submitMessage` or `composerChatService.submitChatMaybeAbortCurrent`. The local acknowledgement describes submission or queueing. A completed model reply arrives through the downstream stream. |
| `resources/app/out/main.js:127`, `:339`, and `:701` | Deployment configuration gates `xaiIdentityMainService.js`. Its private `XaiIdentitySession.runLogin` opens the browser, validates the loopback callback, and exchanges the OAuth code using PKCE. `runRefresh` and `forceRefresh` own renewal. Main uses Electron `safeStorage` and exposes state and actions over internal `xaiIdentity` IPC. |
| `resources/app/out/vs/workbench/workbench.glass.main.js:21593` and `:21596` | A separately gated browser handoff completes through `fetchPendingBrowserLoginSession` and renews through `refreshSharedXaiBrowserSession`. The installed files show both branches. The active deployment gate was unverified. |
| `resources/app/out/vs/workbench/workbench.desktop.main.js:834` and `resources/app/extensions/cursor-agent-host/dist/agent-host-daemon/dist/bin/daemon.cjs:29348` | The UI consumes `getAgentStreamResponse`. The daemon has a Connect `AgentService.Run` path and constructs its URL at `:28959`. Its configured agent host defaults to `agentn.api5.cursor.sh` at `:29063–29069`, with a general-backend fallback typically configured as `api2.cursor.sh`. The bundle also declares `agent.api5.cursor.sh`, whose use on this path is unverified. Managed-local `RunInference` appears at `:30154`. These are desktop implementation points. |

The root `d3dcompiler_47.dll`, `ffmpeg.dll`, `libEGL.dll`, `libGLESv2.dll`, `vk_swiftshader.dll`, and `vulkan-1.dll` support graphics or media. The packaged `@anysphere/auth-win32` native `.node` supports hardware keys and local pipes. Neither provides a public account-sign-in API.

## Supported SDK and bridge

- The local `@cursor/sdk` v1.7.0 `README.md:25` documents browser login. `dist/esm/stubs.d.ts:161` declares `Cursor.auth.login()`, `Cursor.auth.status()`, `Cursor.me()`, and `Cursor.models.list()`. Login uses the browser session once to mint a personal key and discards the session. The SDK credential store persists the key. The default lifetime is 90 days and team policy can deny issuance.
- The standalone `cursor-sdk-bridge.exe` release v1.7.0 exposes `sdk.v1`. The wrapper checks the loopback Connect readiness handshake and `GetVersion` in `GrokBuild.Sdk/BridgeSession.cs:125` and `:110`. The local protos define `Me`, `ListModels`, `CreateAgent`, streamed `Send`, `CancelRun`, and `CloseAgent`. `SetCredentialCallback` and `GetCredential` ask a caller-supplied provider for a credential. The bridge has no browser-login RPC. The existing keyed transport remains available through `CURSOR_API_KEY`.

## Wrapper implementation plan

1. Add an explicit `grokbuild auth login` command backed by the pinned TypeScript SDK. With the default SDK store, use the same credential resolver and backend for later `ask` invocations. Remove inherited `CURSOR_API_KEY`, `CURSOR_API_KEY_FILE`, and `CURSOR_SERVICE_ACCOUNT_KEY` from the browser-profile SDK process so they cannot override the saved login. For a custom store or profile, explicitly pass a credential resolver backed by that same store to subsequent SDK requests. The `login({ store })` option controls persistence only. Keep `ask` noninteractive and direct users with a missing, expired, or rejected login back to the explicit login command. Use the SDK’s own browser flow and store, and keep credential values out of arguments, output, and logs.
2. Preserve the existing `ask` parsing and formatting in `grok-build-sdk-bridge/GrokBuild.Cli/Program.cs:63` and `:214`. Use a small adapter for official SDK calls while keeping the current keyed `GrokBuildClient` transport available. `ask` should produce plain reply text or exactly one `{"text":"…"}` object for `--json`. Send diagnostics and progress to stderr.
3. Before an authenticated acceptance run, confirm the intended account through `Cursor.me()` and exact `grok-4.7` availability through `Cursor.models.list()` with the same profile. Check Premium status separately in the account view if needed. Model access alone does not establish the subscription tier. Create a fresh isolated local agent, confirm the model selection, and wait for the completed reply. Retain the wrapper’s isolated work directory, sandbox request, cancellation, and deadline behavior.
4. Test login cancellation, missing or expired credentials, 401 responses, wrong-account or missing-model handling, timeouts, and incomplete streams. Test plain and JSON output and verify with Desktop closed that `ask` starts no Desktop process, uses no existing chats, and cleans up children and temporary state.

This review used local code and protocol definitions. No application, live login, or authenticated model request was run.
