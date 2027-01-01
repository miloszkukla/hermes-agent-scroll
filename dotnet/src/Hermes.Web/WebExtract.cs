using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Hermes.Core;

namespace Hermes.Web;

public sealed partial class WebTools
{
    private sealed record ExtractArgs(JsonElement[]? Urls = null, int? CharLimit = null, int Offset = 0);
    private sealed record Page(string Url, string Title, string Content, string? Error = null)
    {
        public static Page Failure(string url, string error) => new(url, "", "", error);
    }

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Page Page)> _pages = new();

    private async Task<ToolResult> ExtractAsync(string arguments, CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<ExtractArgs>(arguments, WebConfiguration.Input);
        if (request?.Urls is not { Length: >= 1 and <= 5 } items)
            return Error("web_extract takes a list of one to five public HTTPS URLs.");
        var limit = request.CharLimit ?? _config.ExtractCharLimit;
        if (limit is < 2_000 or > 90_000 || request.Offset < 0 || request.Offset > 0 && items.Length != 1)
            return Error("Use a char_limit of 2,000 to 90,000 and a nonnegative offset with a single URL.");

        var targets = new Uri?[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            // Models sometimes forward a complete search entry in place of its URL.
            var value = items[i];
            if (value.ValueKind == JsonValueKind.Object)
                value = value.TryGetProperty("url", out var url) ? url :
                    value.TryGetProperty("href", out var href) ? href : default;
            if (value.ValueKind != JsonValueKind.String)
                continue;
            var raw = value.GetString()!.Trim();
            if (WebAddress.CarriesCredentials(raw, _secrets))
                return Error("Blocked the entire request because a URL appears to contain credentials or control characters.");
            targets[i] = WebAddress.Page(raw, _config, _secrets);
        }

        var valid = targets.OfType<Uri>().ToArray();
        if (valid.Length > 0 && !await ApprovedAsync(Extract.Name, "Read public pages", string.Join('\n',
                valid.Select(target => target.AbsoluteUri)), token).ConfigureAwait(false))
            return Declined();

        var results = new List<JsonElement>();
        var succeeded = false;
        for (var i = 0; i < targets.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var target = targets[i];
            var page = target == null
                ? Page.Failure("", $"URL {i + 1} is invalid, non-public or disallowed by the profile.")
                : await GetPageAsync(target, token).ConfigureAwait(false);
            if (page.Error == null && request.Offset >= page.Content.Length)
                page = Page.Failure(page.Url, "The offset is beyond the end of the page.");
            succeeded |= page.Error == null;
            results.Add(Window(page, request.Offset, limit, 99_000 / items.Length));
        }
        token.ThrowIfCancellationRequested();
        return new ToolResult(Json(new { results }), !succeeded);
    }

    // Budget on serialized characters too, since escaping quotes and line breaks can enlarge JSON considerably.
    private static JsonElement Window(Page page, int offset, int limit, int maximum)
    {
        if (page.Error != null)
            return JsonSerializer.SerializeToElement(page, Output);
        var start = offset;
        if (start > 0 && char.IsLowSurrogate(page.Content[start]))
            start++;
        while (true)
        {
            var text = page.Content[start..];
            var truncated = text.Length > limit;
            int? next = null;
            if (truncated)
            {
                const string marker = "\n[Middle omitted. Read again with next_offset.]\n";
                var head = Clip(text, (limit - marker.Length) * 7 / 10);
                var tail = text.Length - (limit - marker.Length - head.Length);
                if (char.IsLowSurrogate(text[tail]))
                    tail++;
                text = head + marker + text[tail..];
                next = start + head.Length;
            }
            var result = JsonSerializer.SerializeToElement(new
            {
                page.Url, page.Title, content = text, error = (string?)null, truncated, next_offset = next
            }, Output);
            if (result.GetRawText().Length <= maximum)
                return result;
            if (limit == 1_000)
                return JsonSerializer.SerializeToElement(Page.Failure("", "Page metadata exceeds the result budget."), Output);
            limit = Math.Max(1_000, limit * 3 / 4);
        }
    }

    private async Task<Page> GetPageAsync(Uri original, CancellationToken token)
    {
        var id = original.AbsoluteUri;
        if (_pages.TryGetValue(id, out var saved) && saved.Expires > DateTimeOffset.UtcNow)
            return saved.Page;
        try
        {
            using var timeout = Deadline(token);
            var page = await FetchPageAsync(original, Extract.Name, timeout.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (page.Error == null && _config.CacheEnabled && page.Url == id)
            {
                if (_pages.Count >= 16 && _pages.OrderBy(entry => entry.Value.Expires).FirstOrDefault().Key is { } oldest)
                    _pages.TryRemove(oldest, out _);
                _pages[id] = (DateTimeOffset.UtcNow.AddMinutes(_config.CacheTtlMinutes), page);
            }
            return page;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Page.Failure(id, "Page request timed out.");
        }
        catch (HttpRequestException ex)
        {
            return Page.Failure(id, NetworkError(ex));
        }
        catch (InvalidDataException)
        {
            return Page.Failure(id, "The document is too large, malformed or unsupported.");
        }
        catch (IOException)
        {
            return Page.Failure(id, "Page transfer was interrupted.");
        }
    }

    private async Task<Page> FetchPageAsync(Uri original, string tool, CancellationToken token, Func<Uri, string>? markLink = null)
    {
        var attached = _reader != null && markLink != null;
        Uri? Address(string url) => attached ? BrowserAddress(url) : WebAddress.Page(url, _config, _secrets);
        var target = original;
        for (var hop = 0; hop <= 4; hop++)
        {
            if (_reader != null)
                await EnsureReaderAsync(token).ConfigureAwait(false);
            using var response = await _http!.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (hop == 4 || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(target, location, out var resolved) ||
                    Address(resolved.AbsoluteUri) is not { } next)
                    return Page.Failure(original.AbsoluteUri, "The redirect was invalid, unsafe or exceeded four hops.");
                if (next.IdnHost != target.IdnHost && !await ApprovedAsync(tool, "Follow a redirect to another host",
                        target.AbsoluteUri + "\n→ " + next.AbsoluteUri, token).ConfigureAwait(false))
                    return Page.Failure(original.AbsoluteUri, "The user declined the redirect. Do not retry.");
                target = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            var type = response.Content.Headers.ContentType;
            var maximum = type?.MediaType == "application/pdf" ? 4_194_304 : 2_097_152;
            var bytes = await ReadAsync(response.Content, maximum, token).ConfigureAwait(false);
            Uri? Link(string raw) => Uri.TryCreate(target, raw, out var resolved)
                ? Address(resolved.AbsoluteUri) : null;

            var (title, body) = await PageText.ParseAsync(bytes, type, Link, token, markLink).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(body))
                return Page.Failure(target.AbsoluteUri, "No readable page content was retrieved. Do not infer the contents.");
            if (PageText.IsChallenge(title, body))
                return Page.Failure(target.AbsoluteUri, "This site requires human verification. No page content was retrieved.");
            if (attached)
                return new Page(target.AbsoluteUri, Clip(CleanReaderText(title), 500), CleanReaderText(body));
            return new Page(target.AbsoluteUri, Clip(Clean(title), 500), Clean(body));
        }
        throw new InvalidDataException();
    }
}
