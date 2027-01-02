using System.ComponentModel;
using System.Text.Json;

namespace GrokBuild.Sdk;

public sealed record GrokBuildReply(string Text);

public sealed class GrokBuildClient
{
    private const string ModelId = "grok-4.7";
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    public async Task<GrokBuildReply> AskAsync(
        string prompt, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        TimeSpan limit = timeout ?? DefaultTimeout;
        if (limit <= TimeSpan.Zero || limit.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string? apiKey = Environment.GetEnvironmentVariable("CURSOR_API_KEY")?.Trim();
        if (string.IsNullOrEmpty(apiKey))
        {
            throw new InvalidOperationException(
                "Set CURSOR_API_KEY to a Grok Build SDK user or service account API key.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        CancellationToken token = deadline.Token;
        try
        {
            await using var bridge = new BridgeSession();
            await bridge.StartAsync(apiKey, token).ConfigureAwait(false);

            using var models = await bridge.Connection.UnaryAsync("SdkCursorService", "ListModels",
                new { options = new { apiKey } }, token).ConfigureAwait(false);
            if (!models.RootElement.TryGetProperty("items", out JsonElement items)
                || items.ValueKind != JsonValueKind.Array
                || !items.EnumerateArray().Any(model => BridgeConnection.Text(model, "id") == ModelId))
            {
                throw new InvalidOperationException(
                    "The Grok Build SDK model catalog for this API key does not include grok-4.7.");
            }

            var model = new { id = ModelId };
            using var created = await bridge.Connection.UnaryAsync("SdkAgentService", "CreateAgent",
                new
                {
                    options = new
                    {
                        apiKey,
                        model,
                        local = new
                        {
                            cwd = new[] { bridge.Workspace },
                            settingSources = Array.Empty<string>(),
                            sandboxOptions = new { enabled = true },
                            loadParentRules = false
                        },
                        tools = new { names = Array.Empty<string>() }
                    }
                }, token).ConfigureAwait(false);
            bridge.AgentId = BridgeConnection.Text(created.RootElement, "agentId");
            if (string.IsNullOrWhiteSpace(bridge.AgentId))
            {
                throw new InvalidOperationException("The SDK Bridge did not return a local agent ID.");
            }

            if (!created.RootElement.TryGetProperty("model", out JsonElement selected)
                || BridgeConnection.Text(selected, "id") != ModelId)
            {
                throw new InvalidOperationException("The SDK Bridge did not select grok-4.7.");
            }

            string reply = await bridge.Connection.SendAsync(bridge.AgentId, prompt, model,
                id => bridge.RunId = id, token).ConfigureAwait(false);
            bridge.RunId = null;
            return new GrokBuildReply(reply);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The Grok Build SDK request timed out.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException
            or JsonException or Win32Exception or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Communication with the local Grok Build SDK Bridge failed.");
        }
    }
}
