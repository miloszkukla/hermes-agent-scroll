using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web;

public sealed partial class WebTools
{
    private sealed record SearchArgs(string? Query = null, int Limit = 5);
    private sealed record Hit(string Url, string Title, string Description, int Position);
    private readonly Dictionary<(string Query, int Limit), (DateTimeOffset Expires, Hit[] Hits)> _queries = [];

    private async Task<ToolResult> SearchAsync(string arguments, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<SearchArgs>(arguments, WebConfiguration.Input);
        if (request == null || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 2_048)
            return Error("web_search needs a non-empty query up to 2,048 characters.");
        var query = request.Query.Trim();
        if (WebAddress.CarriesCredentials(query, _secrets))
            return Error("Search queries cannot contain credentials or control characters.");

        var limit = Math.Clamp(request.Limit, 1, 100);
        var provider = _search!;
        var action = $"Search with {provider.Backend} at {provider.Endpoint.GetLeftPart(UriPartial.Authority)}";
        if (!await ApprovedAsync(Search.Name, action, $"{query}\n\nReturn up to {limit} results.", token).ConfigureAwait(false))
            return Declined();

        // Nearby result counts share one vendor request within the current turn. Every call still needs approval.
        var bucket = limit switch { <= 10 => 10, <= 20 => 20, <= 50 => 50, _ => 100 };
        var key = (string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant(), bucket);
        await _searchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Hit[] hits;
            if (_queries.TryGetValue(key, out var saved) && saved.Expires > DateTimeOffset.UtcNow)
            {
                hits = saved.Hits;
            }
            else
            {
                using var deadline = Deadline(token);
                try
                {
                    hits = await FetchHitsAsync(provider, query, bucket, deadline.Token).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    return Error("The selected search backend did not return valid results.");
                }
                token.ThrowIfCancellationRequested();
                if (hits.Length == 0)
                    return Error("No matching public pages were retrieved. Do not infer results from an empty search.");
                if (_config.CacheEnabled)
                {
                    if (_queries.Count >= 64)
                        _queries.Remove(_queries.Keys.First());
                    _queries[key] = (DateTimeOffset.UtcNow.AddMinutes(_config.CacheTtlMinutes), hits);
                }
            }

            var count = Math.Min(hits.Length, limit);
            var result = Json(new { success = true, data = new { web = hits[..count] } });
            while (result.Length > 100_000 && count > 1)
            {
                count = count * 3 / 4;
                result = Json(new { success = true, data = new { web = hits[..count] }, truncated = true });
            }
            return new ToolResult(result);
        }
        finally
        {
            _searchGate.Release();
        }
    }

    private async Task<Hit[]> FetchHitsAsync(SearchProvider provider, string query, int limit, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, provider.Endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var encoded = Uri.EscapeDataString(query);
        switch (provider.Backend)
        {
            case "brave-free":
                request.RequestUri = new Uri(provider.Endpoint, $"?q={encoded}&count={Math.Min(20, limit)}");
                request.Headers.Add("X-Subscription-Token", provider.Key);
                break;
            case "searxng":
                request.RequestUri = new Uri(provider.Endpoint, $"?q={encoded}&format=json&pageno=1");
                break;
            case "tavily":
                request.Method = HttpMethod.Post;
                request.Headers.Add("X-Client-Name", "hermes-agent");
                if (provider.Key == null)
                    request.Headers.Add("X-Tavily-Access-Mode", "keyless");
                else
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", provider.Key);
                request.Content = JsonContent.Create(new
                {
                    query,
                    max_results = Math.Min(20, limit),
                    include_raw_content = false,
                    include_images = false
                });
                break;
        }

        if (_reader != null)
            await EnsureReaderAsync(token).ConfigureAwait(false);
        using var response = await _http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadAsync(response.Content, 1_048_576, token).ConfigureAwait(false);
        using var data = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = data.RootElement;
        if (provider.Backend == "brave-free" && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("web", out var web))
            root = web;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array)
            throw new JsonException();

        static double Score(JsonElement item) => item.TryGetProperty("score", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var score) ? score : 0;
        var entries = results.EnumerateArray().Where(hit => hit.ValueKind == JsonValueKind.Object).Take(500);
        if (provider.Backend == "searxng")
            entries = entries.OrderByDescending(Score);

        var hits = new List<Hit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            string Field(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : "";
            string Plain(string text) => Clean(WebUtility.HtmlDecode(PageText.RemoveTags(text)));
            var target = WebAddress.Page(Field("url"), _config, _secrets);
            if (target == null || !seen.Add(target.AbsoluteUri))
                continue;
            var title = Clip(Plain(Field("title")), 500);
            var description = Clip(Plain(Field(provider.Backend == "brave-free" ? "description" : "content")), 800);
            hits.Add(new(target.AbsoluteUri, title, description, hits.Count + 1));
            if (hits.Count >= limit)
                break;
        }
        return hits.ToArray();
    }
}
