import fs from "node:fs/promises";
import { existsSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const DEFAULT_ASK_TIMEOUT_MS = 120_000;
const DEFAULT_LOGIN_TIMEOUT_MS = 300_000;
const MODEL_ID = "grok-4.7";
const BLOCKED_ENV_KEYS = [
  "GROK_BUILD_API_KEY",
  "CURSOR_API_KEY",
  "CURSOR_API_KEY_FILE",
  "CURSOR_SERVICE_ACCOUNT_KEY",
  "CURSOR_AUTH_TOKEN",
  "CURSOR_POD_IDENTITY_SOCKET",
];

class HelperError extends Error {
  constructor(message, exitCode = 1) {
    super(message);
    this.name = "HelperError";
    this.exitCode = exitCode;
  }
}

function sanitizeEnvironment() {
  for (const key of BLOCKED_ENV_KEYS) {
    delete process.env[key];
  }
}

function silenceStdout() {
  const noop = () => {};
  console.log = noop;
  console.info = noop;
  console.debug = noop;
}

async function readSingleJsonLine() {
  const chunks = [];
  for await (const chunk of process.stdin) {
    chunks.push(typeof chunk === "string" ? Buffer.from(chunk, "utf8") : chunk);
  }
  const raw = Buffer.concat(chunks).toString("utf8").trim();
  if (!raw) {
    throw new HelperError("Missing JSON input on stdin.");
  }
  const firstLine = raw.split(/\r?\n/, 1)[0].trim();
  let parsed;
  try {
    parsed = JSON.parse(firstLine);
  } catch {
    throw new HelperError("Invalid JSON input on stdin.");
  }
  if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) {
    throw new HelperError("Input must be a JSON object.");
  }
  return parsed;
}

function parseTimeoutMs(value, fallbackMs) {
  if (value === undefined || value === null) {
    return fallbackMs;
  }
  if (typeof value !== "number" || !Number.isFinite(value) || value <= 0) {
    throw new HelperError("timeoutMs must be a positive number.");
  }
  return Math.floor(value);
}

async function loadSdk() {
  const sdkRoot = path.join(path.dirname(fileURLToPath(import.meta.url)), "node_modules", "@cursor", "sdk");
  const specifier = pathToFileURL(path.join(sdkRoot, "dist", "esm", "index.js")).href;
  let sdk;
  try {
    sdk = await import(specifier);
  } catch {
    throw new HelperError("Failed to load the local @cursor/sdk 1.7.0 module.");
  }
  if (!sdk?.Cursor?.auth?.login || !sdk.Agent || !sdk.FileCredentialStore || !sdk.JsonlLocalAgentStore) {
    throw new HelperError("Loaded @cursor/sdk module is missing required public exports.");
  }
  return sdk;
}

function createStoredCredentialProvider(store) {
  return async () => {
    const stored = await store.load();
    const token = typeof stored?.apiKey === "string" ? stored.apiKey.trim() : "";
    if (!token) {
      throw new HelperError("Not signed in. Run grokbuild auth login.");
    }
    const expiresAtMs = stored?.apiKeyExpiresAtMs;
    if (typeof expiresAtMs === "number" && Number.isFinite(expiresAtMs)) {
      if (expiresAtMs <= Date.now()) {
        throw new HelperError("Stored sign-in has expired. Run grokbuild auth login.");
      }
      return { token, expiresAt: new Date(expiresAtMs) };
    }
    return { token };
  };
}

function formatSafeAuthStatus(statusObj) {
  if (!statusObj || statusObj.status !== "logged-in") {
    return { status: "logged-out" };
  }
  const output = { status: "logged-in" };
  if (typeof statusObj.email === "string" && statusObj.email.trim()) {
    output.email = statusObj.email.trim();
  }
  if (typeof statusObj.apiKeyExpiresAtMs === "number" && Number.isFinite(statusObj.apiKeyExpiresAtMs)) {
    output.apiKeyExpiresAtMs = statusObj.apiKeyExpiresAtMs;
  }
  return output;
}

function findSandboxBinary() {
  const configured = process.env.CURSOR_SDK_SANDBOX_BINARY?.trim();
  const localAppData = process.env.LOCALAPPDATA?.trim();
  const candidates = [
    configured,
    localAppData
      ? path.join(localAppData, "Programs", "cursor", "resources", "app", "resources", "helpers", "cursorsandbox.exe")
      : "",
  ];
  for (const candidate of candidates) {
    if (candidate && path.isAbsolute(candidate) && existsSync(candidate)) {
      return candidate;
    }
  }
  return null;
}

function isSandboxUnsupported(err) {
  return err?.name === "ConfigurationError"
    && typeof err?.message === "string"
    && err.message.includes("sandboxing is not supported");
}

async function createAskAgent(sdk, credentialProvider, modelId, tempCwd, localStore, sandboxEnabled) {
  const sandboxBinary = sandboxEnabled ? findSandboxBinary() : null;
  return sdk.Agent.create({
    apiKey: credentialProvider,
    model: { id: modelId },
    tools: [],
    disallowedTools: ["task", "mcp", "shell"],
    mcpServers: {},
    agents: {},
    local: {
      cwd: tempCwd,
      store: localStore,
      settingSources: [],
      loadParentRules: false,
      sandboxOptions: sandboxBinary
        ? { enabled: true, binaryPath: sandboxBinary }
        : { enabled: false },
    },
  });
}

async function closeAgent(agent) {
  try {
    if (agent && typeof agent[Symbol.asyncDispose] === "function") {
      await agent[Symbol.asyncDispose]();
    } else {
      agent?.close?.();
    }
  } catch {
    // Cleanup errors must not hide the request result.
  }
}

function mapErrorToSafeMessage(err) {
  if (err instanceof HelperError) {
    return { message: err.message, exitCode: err.exitCode || 1 };
  }
  const name = typeof err?.name === "string" ? err.name : "";
  switch (name) {
    case "AuthenticationError":
      return { message: "Authentication failed. Run grokbuild auth login and try again.", exitCode: 1 };
    case "RateLimitError":
      return { message: "Request was rate-limited. Please retry later.", exitCode: 1 };
    case "NetworkError":
      return { message: "Network error while contacting the Grok Build service.", exitCode: 1 };
    case "ConfigurationError":
      return {
        message: typeof err?.message === "string" && err.message.trim()
          ? err.message.trim()
          : "Invalid SDK or agent configuration.",
        exitCode: 1,
      };
    case "FeatureUnavailableError":
      return { message: "Requested feature or model is unavailable for this account.", exitCode: 1 };
    case "AgentBusyError":
      return { message: "Agent is busy. Please retry.", exitCode: 1 };
    case "RunLimitReachedError":
      return { message: "Run limit reached.", exitCode: 1 };
    default:
      return { message: "Operation failed.", exitCode: 1 };
  }
}

async function requireLoggedIn(sdk, store) {
  const status = await sdk.Cursor.auth.status({ store });
  if (!status || status.status !== "logged-in") {
    throw new HelperError("Not signed in. Run grokbuild auth login.");
  }
  return status;
}

async function confirmAccountAndModel(sdk, credentialProvider) {
  await sdk.Cursor.me({ apiKey: credentialProvider });
  const models = await sdk.Cursor.models.list({ apiKey: credentialProvider });
  const selected = Array.isArray(models)
    ? models.find((model) => typeof model?.id === "string" && model.id === MODEL_ID)
    : undefined;
  if (!selected) {
    throw new HelperError("The signed-in account cannot access grok-4.7.");
  }
  return selected.id;
}

async function handleLogin(sdk, input, signalController) {
  const timeoutMs = parseTimeoutMs(input.timeoutMs, DEFAULT_LOGIN_TIMEOUT_MS);
  const store = new sdk.FileCredentialStore();
  let timedOut = false;
  const timer = setTimeout(() => {
    timedOut = true;
    signalController.abort();
  }, timeoutMs);

  try {
    const result = await sdk.Cursor.auth.login({
      store,
      openBrowser: true,
      onLoginUrl: (url) => {
        if (typeof url === "string" && url.trim()) {
          process.stderr.write(`Open this URL to sign in: ${url.trim()}\n`);
        }
      },
      signal: signalController.signal,
    });
    const credentialProvider = createStoredCredentialProvider(store);
    await confirmAccountAndModel(sdk, credentialProvider);
    const output = { status: "logged-in" };
    if (typeof result?.email === "string" && result.email.trim()) {
      output.email = result.email.trim();
    }
    if (typeof result?.apiKeyExpiresAtMs === "number" && Number.isFinite(result.apiKeyExpiresAtMs)) {
      output.apiKeyExpiresAtMs = result.apiKeyExpiresAtMs;
    }
    return output;
  } catch (err) {
    if (timedOut) {
      throw new HelperError("Login timed out.");
    }
    if (signalController.signal.aborted) {
      throw new HelperError("Login cancelled.");
    }
    throw err;
  } finally {
    clearTimeout(timer);
  }
}

async function handleStatus(sdk) {
  const store = new sdk.FileCredentialStore();
  const status = await sdk.Cursor.auth.status({ store });
  return formatSafeAuthStatus(status);
}

async function handleLogout(sdk) {
  const store = new sdk.FileCredentialStore();
  await sdk.Cursor.auth.logout({ store });
  return { status: "logged-out" };
}

async function handleAsk(sdk, input, signalController) {
  if (typeof input.prompt !== "string" || !input.prompt.trim()) {
    throw new HelperError("ask requires a non-empty prompt.");
  }
  const timeoutMs = parseTimeoutMs(input.timeoutMs, DEFAULT_ASK_TIMEOUT_MS);
  const store = new sdk.FileCredentialStore();
  await requireLoggedIn(sdk, store);
  const credentialProvider = createStoredCredentialProvider(store);
  const modelId = await confirmAccountAndModel(sdk, credentialProvider);

  const tempRoot = await fs.mkdtemp(path.join(os.tmpdir(), "grokbuild-sdk-"));
  const tempCwd = path.join(tempRoot, "cwd");
  const tempStoreDir = path.join(tempRoot, "store");
  await fs.mkdir(tempCwd, { recursive: true });
  await fs.mkdir(tempStoreDir, { recursive: true });

  const localStore = new sdk.JsonlLocalAgentStore(tempStoreDir);
  let agent;
  let activeRun;
  let timedOut = false;
  let cancelled = false;
  let timer;

  const cancelActiveRun = () => {
    if (activeRun && typeof activeRun.cancel === "function") {
      activeRun.cancel().catch(() => {});
    }
  };

  const onAbort = () => {
    cancelled = true;
    cancelActiveRun();
  };
  signalController.signal.addEventListener("abort", onAbort, { once: true });

  try {
    let sandboxEnabled = Boolean(findSandboxBinary());
    agent = await createAskAgent(sdk, credentialProvider, modelId, tempCwd, localStore, sandboxEnabled);

    if (agent?.model?.id && agent.model.id !== MODEL_ID) {
      throw new HelperError("The SDK did not select grok-4.7.");
    }
    if (signalController.signal.aborted) {
      throw new HelperError("Request cancelled.");
    }

    try {
      activeRun = await agent.send(input.prompt);
    } catch (err) {
      if (!sandboxEnabled || !isSandboxUnsupported(err)) {
        throw err;
      }
      await closeAgent(agent);
      agent = null;
      sandboxEnabled = false;
      agent = await createAskAgent(sdk, credentialProvider, modelId, tempCwd, localStore, false);
      activeRun = await agent.send(input.prompt);
    }
    if (activeRun?.model?.id && activeRun.model.id !== MODEL_ID) {
      throw new HelperError("The SDK did not select grok-4.7.");
    }

    const waitPromise = activeRun.wait();
    const timeoutPromise = new Promise((_, reject) => {
      timer = setTimeout(() => {
        timedOut = true;
        cancelActiveRun();
        reject(new HelperError("The Grok Build SDK request timed out."));
      }, timeoutMs);
    });

    const runResult = await Promise.race([waitPromise, timeoutPromise]);
    if (timedOut) {
      throw new HelperError("The Grok Build SDK request timed out.");
    }
    if (cancelled || signalController.signal.aborted) {
      throw new HelperError("Request cancelled.");
    }
    if (runResult?.model?.id && runResult.model.id !== MODEL_ID) {
      throw new HelperError("The SDK did not select grok-4.7.");
    }
    if (!runResult || runResult.status !== "finished" || typeof runResult.result !== "string" || !runResult.result.trim()) {
      throw new HelperError("The Grok Build run did not complete successfully.");
    }
    return { text: runResult.result };
  } finally {
    if (timer) {
      clearTimeout(timer);
    }
    signalController.signal.removeEventListener("abort", onAbort);
    await closeAgent(agent);
    try {
      if (typeof sdk.Agent.disposeLocalStores === "function") {
        await sdk.Agent.disposeLocalStores();
      }
    } catch {
      // Cleanup errors must not hide the request result.
    }
    try {
      await fs.rm(tempRoot, { recursive: true, force: true });
    } catch {
      // Cleanup errors must not hide the request result.
    }
  }
}

async function main() {
  silenceStdout();
  sanitizeEnvironment();

  const signalController = new AbortController();
  const handleSignal = () => {
    signalController.abort();
  };
  process.on("SIGINT", handleSignal);
  process.on("SIGTERM", handleSignal);

  try {
    const input = await readSingleJsonLine();
    const sdk = await loadSdk();

    let output;
    switch (input.command) {
      case "login":
        output = await handleLogin(sdk, input, signalController);
        break;
      case "status":
        output = await handleStatus(sdk);
        break;
      case "logout":
        output = await handleLogout(sdk);
        break;
      case "ask":
        output = await handleAsk(sdk, input, signalController);
        break;
      default:
        throw new HelperError("Unsupported command. Expected login, status, logout, or ask.");
    }

    process.stdout.write(`${JSON.stringify(output)}\n`);
  } catch (err) {
    const { message, exitCode } = mapErrorToSafeMessage(err);
    process.stderr.write(`${message}\n`);
    process.exitCode = exitCode;
  } finally {
    process.off("SIGINT", handleSignal);
    process.off("SIGTERM", handleSignal);
  }
}

await main();
