using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace Hermes.LocalModels;

internal sealed partial class LocalServer
{
    private async Task VerifyAsync(CancellationToken token)
    {
        using var client = Client();
        bool rejected = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "models");
                request.Headers.Authorization = new("Bearer", rejected ? _key : "invalid-test-credential");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    if (!rejected)
                    {
                        if (response.StatusCode != HttpStatusCode.Unauthorized)
                            throw new StartupFailure("The local server did not reject an invalid credential.");
                        rejected = true;
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new StartupFailure("The local server rejected model discovery with its private credential.");
                    using var models = await ReadProbeAsync(response, token).ConfigureAwait(false);
                    if (!models.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                        !data.EnumerateArray().Any(item => item.TryGetProperty("id", out var id) && id.GetString() == Model))
                        throw new StartupFailure("The local server did not advertise the approved model.");
                    break;
                }
            }
            catch (HttpRequestException ex) when (!rejected && ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                // Initial bind is asynchronous. Once authenticated discovery starts, fail closed.
            }
            await Task.Delay(150, token).ConfigureAwait(false);
        }

        // A healthy listener can still be unable to run this model. Use no user content and
        // send exactly one bounded generation. No particular word or language is required.
        using var touch = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
        touch.Headers.Authorization = new("Bearer", _key);
        touch.Content = JsonContent.Create(new
        {
            model = Model,
            messages = new[] { new { role = "user", content = "Reply with the single word OK." } },
            max_tokens = 64,
            temperature = 0,
            stream = false
        });
        using var reply = await client.SendAsync(touch, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (reply.StatusCode == HttpStatusCode.OK)
        {
            using var json = await ReadProbeAsync(reply, token).ConfigureAwait(false);
            if (!json.RootElement.TryGetProperty("error", out _) &&
                json.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 && choices[0].TryGetProperty("message", out var message) &&
                message.TryGetProperty("role", out var role) && role.GetString() == "assistant" &&
                message.TryGetProperty("content", out var text) && !string.IsNullOrWhiteSpace(text.GetString()))
                return;
        }
        throw new StartupFailure("The local model did not return a usable response to the startup check.");
    }

    private static async Task<JsonDocument> ReadProbeAsync(HttpResponseMessage response, CancellationToken token)
    {
        await response.Content.LoadIntoBufferAsync(128 * 1024, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        return JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 20, AllowDuplicateProperties = false });
    }
}
