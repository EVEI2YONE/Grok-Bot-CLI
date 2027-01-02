using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GrokBuild.Sdk;

internal sealed class BridgeConnection(Uri endpoint, string bearer) : IDisposable
{
    internal const int MaxMessageBytes = 16 * 1024 * 1024;

    private readonly HttpClient client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    })
    {
        BaseAddress = endpoint,
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal async Task<JsonDocument> UnaryAsync(string service, string method, object body,
        CancellationToken token)
    {
        using var request = Request(service, method, JsonSerializer.SerializeToUtf8Bytes(body),
            "application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        EnsureSuccess(response, method);
        await response.Content.LoadIntoBufferAsync(MaxMessageBytes, token).ConfigureAwait(false);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }

    internal async Task<string> SendAsync(string agentId, string prompt, object model, Action<string> rememberRun,
        CancellationToken token)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            agentId,
            message = new { text = prompt },
            options = new { model }
        });
        byte[] frame = new byte[payload.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), payload.Length);
        payload.CopyTo(frame, 5);

        using var request = Request("SdkAgentService", "Send", frame, "application/connect+json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        EnsureSuccess(response, "Send");
        if (response.Content.Headers.ContentType?.MediaType != "application/connect+json")
        {
            throw InvalidStream();
        }

        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] header = new byte[5];
        string? runId = null;
        string? text = null;
        bool done = false;

        while (true)
        {
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
            if (length is < 0 or > MaxMessageBytes || header[0] is not (0 or 2))
            {
                throw InvalidStream();
            }

            byte[] message = new byte[length];
            await stream.ReadExactlyAsync(message, token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(message);
            JsonElement envelope = json.RootElement;
            if (envelope.ValueKind != JsonValueKind.Object)
            {
                throw InvalidStream();
            }

            if (header[0] == 2)
            {
                if (envelope.TryGetProperty("error", out JsonElement error))
                {
                    throw Text(error, "code") is "unauthenticated" or "permission_denied"
                        ? AuthenticationError()
                        : new InvalidOperationException("The SDK Bridge failed to stream the Grok Build run.");
                }

                return done && text is not null ? text : throw InvalidStream();
            }

            if (done)
            {
                throw InvalidStream();
            }

            if (envelope.TryGetProperty("sdkMessage", out JsonElement sdkMessage)
                && sdkMessage.TryGetProperty("message", out JsonElement details)
                && (Text(details, "run_id") ?? Text(details, "runId")) is { Length: > 0 } streamedId)
            {
                if (runId is not null && streamedId != runId)
                {
                    throw InvalidStream();
                }
                runId = streamedId;
                rememberRun(runId);
            }

            if (envelope.TryGetProperty("result", out JsonElement result))
            {
                string? terminalRunId = Text(result, "runId");
                if (text is not null || Text(result, "agentId") != agentId || string.IsNullOrEmpty(terminalRunId)
                    || (runId is not null && runId != terminalRunId))
                {
                    throw InvalidStream();
                }
                runId = terminalRunId;
                rememberRun(runId);
                if (!IsFinished(result)
                    || !result.TryGetProperty("result", out JsonElement final) || !IsFinished(final))
                {
                    throw new InvalidOperationException("The Grok Build run did not complete successfully.");
                }

                text = Text(final, "result");
                if (string.IsNullOrWhiteSpace(text))
                {
                    throw new InvalidOperationException("The Grok Build run returned no assistant text.");
                }
            }

            if (envelope.TryGetProperty("done", out JsonElement end))
            {
                if (text is null || Text(end, "agentId") != agentId || Text(end, "runId") != runId)
                {
                    throw InvalidStream();
                }
                done = true;
            }
        }
    }

    private HttpRequestMessage Request(string service, string method, byte[] body, string contentType)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"sdk.v1.{service}/{method}")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Add("Connect-Protocol-Version", "1");
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string method)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw AuthenticationError();
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Grok Build SDK Bridge {method} failed with HTTP status {(int)response.StatusCode}.");
        }
    }

    private static InvalidOperationException AuthenticationError() =>
        new("Grok Build SDK authorization failed. Verify that CURSOR_API_KEY is valid and has SDK access.");

    private static InvalidOperationException InvalidStream() =>
        new("The Grok Build SDK Bridge returned an incomplete or invalid run stream.");

    private static bool IsFinished(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("status", out JsonElement status)
        && (status.ValueKind == JsonValueKind.String && status.GetString() == "RUN_LIFECYCLE_STATUS_FINISHED"
            || status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out int numeric) && numeric == 3);

    internal static string? Text(JsonElement value, string field) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(field, out JsonElement property)
            && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    public void Dispose() => client.Dispose();
}
