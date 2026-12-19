using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using DictationApp.Core.Settings;

namespace DictationApp.Core.Cleanup;

internal sealed record CleanupReply(string Content, string? Stop, int Input, int Output, int Read, int Write);

/// <summary>OpenAI Responses on a fixed origin. The configurable Anthropic endpoint never receives this key.</summary>
internal sealed class LunaClient(IHttpClientFactory clients, bool stream = true)
{
    private const string Origin = "https://api.openai.com/v1/";

    public async Task WarmUpAsync(string key, CancellationToken ct)
    {
        using var client = clients.CreateClient(LlmPostProcessor.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, Origin + "models/" + AppSettings.DefaultLlmModel);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
    }

    public async Task<CleanupReply> CompleteAsync(string key, string instructions, string input, int limit, CancellationToken ct)
    {
        using var client = clients.CreateClient(LlmPostProcessor.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, Origin + "responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Content = JsonContent.Create(new
        {
            model = AppSettings.DefaultLlmModel,
            service_tier = "fast",
            reasoning = new { effort = "none" },
            store = false,
            stream,
            instructions,
            input,
            max_output_tokens = limit,
        });
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (stream)
        {
            return await ReadStreamAsync(body, ct).ConfigureAwait(false);
        }

        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        return ParseReply(doc.RootElement);
    }

    private static async Task<CleanupReply> ReadStreamAsync(Stream body, CancellationToken ct)
    {
        var events = SseParser.Create(body, static (_, data) => JsonSerializer.Deserialize<JsonElement>(data));
        await foreach (var item in events.EnumerateAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var type = item.Data.GetProperty("type").GetString();
            if (string.IsNullOrEmpty(type) || (item.EventType != "message" && item.EventType != type))
            {
                throw new JsonException("Unexpected response event");
            }

            // Even output_text.done can precede a failed response. Only the final response has the full output and usage.
            switch (type)
            {
                case "response.completed":
                    return ParseReply(item.Data.GetProperty("response"));
                case "response.failed":
                case "response.incomplete":
                case "response.cancelled":
                case "response.refusal.delta":
                case "response.refusal.done":
                case "error":
                    throw new JsonException("Unfinished response");
            }
        }

        throw new JsonException("Missing response.completed");
    }

    private static CleanupReply ParseReply(JsonElement root)
    {
        if (root.GetProperty("status").GetString() != "completed")
        {
            throw new JsonException("Unfinished response");
        }

        var text = new System.Text.StringBuilder();
        foreach (var item in root.GetProperty("output").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "message")
            {
                continue;
            }

            if (item.GetProperty("role").GetString() != "assistant" ||
                item.GetProperty("status").GetString() != "completed")
            {
                throw new JsonException("Unexpected response message");
            }

            foreach (var block in item.GetProperty("content").EnumerateArray())
            {
                if (block.GetProperty("type").GetString() != "output_text" ||
                    block.GetProperty("text").GetString() is not { } part)
                {
                    throw new JsonException("Refused or unsupported response");
                }

                text.Append(part);
            }
        }

        if (string.IsNullOrWhiteSpace(text.ToString()))
        {
            throw new JsonException("No output");
        }

        // Responses counts cache hits in input_tokens. Our history stores uncached and cached separately.
        var usage = root.GetProperty("usage");
        var total = usage.GetProperty("input_tokens").GetInt32();
        var cached = usage.TryGetProperty("input_tokens_details", out var details) &&
            details.TryGetProperty("cached_tokens", out var count) ? count.GetInt32() : 0;
        return new CleanupReply(text.ToString(), "end_turn", total - cached, usage.GetProperty("output_tokens").GetInt32(), cached, 0);
    }
}
