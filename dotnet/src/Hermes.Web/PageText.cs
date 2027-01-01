using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Hermes.Documents;

namespace Hermes.Web;

public static class PageText
{
    private const int MaxCharacters = 300_000;
    private static readonly Regex Tags = new("<[^<>]*>", RegexOptions.NonBacktracking);
    private static readonly Regex Space = new(@"\s+", RegexOptions.NonBacktracking);
    private static readonly Regex InlineImage = new(@"data:image/[a-zA-Z0-9.+-]+;base64,[A-Za-z0-9/+_=-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string RemoveTags(string text) => Space.Replace(Tags.Replace(text, ""), " ").Trim();

    /// <summary>Extract an inert reading view without navigating, resolving links or loading resources.</summary>
    public static async Task<string> PreviewHtmlAsync(string source, CancellationToken token = default)
    {
        if (source.Length > MaxCharacters) throw new InvalidDataException("This HTML fragment is too large to preview.");
        var page = await ParseAsync(Encoding.UTF8.GetBytes(source), new MediaTypeHeaderValue("text/html"), _ => null, token)
            .ConfigureAwait(false);
        return page.Body;
    }

    internal static async Task<(string Title, string Body)> ParseAsync(byte[] bytes, MediaTypeHeaderValue? type,
        Func<string, Uri?> link, CancellationToken token, Func<Uri, string>? markLink = null)
    {
        token.ThrowIfCancellationRequested();
        var mime = type?.MediaType?.ToLowerInvariant();
        if (mime == "application/pdf" || mime == null && bytes.AsSpan().StartsWith("%PDF-"u8))
            return PdfText.Read(bytes, token);

        if (mime is not (null or "text/html" or "application/xhtml+xml" or "text/plain" or "text/markdown" or "application/json"))
            throw new InvalidDataException();
        var encoding = type?.CharSet?.Trim('"').ToLowerInvariant() switch
        {
            "latin1" or "iso-8859-1" => Encoding.Latin1,
            "utf-16" or "utf-16le" => Encoding.Unicode,
            "utf-16be" => Encoding.BigEndianUnicode,
            _ => Encoding.UTF8
        };
        var source = encoding.GetString(bytes).TrimStart('\ufeff');
        if (source.Contains('\0'))
            throw new InvalidDataException();
        if (mime is not ("text/html" or "application/xhtml+xml") && !(mime == null && source.TrimStart().StartsWith('<')))
        {
            var body = InlineImage.Replace(source, "[Image omitted]").Trim();
            if (body.Length > MaxCharacters)
                throw new InvalidDataException();
            return ("", body);
        }

        // A standalone parser has no browsing context, resource loader or script engine.
        var parser = new HtmlParser(new HtmlParserOptions { MaximumDepth = 128, SkipComments = true, SkipScriptText = true });
        using var document = await parser.ParseDocumentAsync(source, token).ConfigureAwait(false);
        var root = markLink != null ? document.Body : document.QuerySelector("main") ?? document.QuerySelector("article") ?? document.Body;
        var baseHref = markLink == null ? null : document.QuerySelector("base[href]")?.GetAttribute("href");
        var baseUri = baseHref is { Length: > 0 and <= 2048 } ? link(baseHref) : null;
        var output = new StringBuilder();
        var linkCount = 0;
        Uri? Resolve(string raw)
        {
            if (raw.Contains('\\') || raw.Any(char.IsControl))
                return null;
            if (string.IsNullOrEmpty(baseHref) || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return link(raw);
            return baseUri != null && Uri.TryCreate(baseUri, raw, out var address) ? link(address.AbsoluteUri) : null;
        }

        void Line()
        {
            if (output.Length > 0 && output[^1] != '\n')
                output.Append('\n');
        }

        void Visit(INode node, bool preserve)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length > MaxCharacters)
                throw new InvalidDataException();
            if (node is IText text)
            {
                var value = preserve ? text.Data : Space.Replace(text.Data, " ");
                if (value.Length > 0 && (output.Length == 0 || output[^1] == '\n') && !preserve)
                    value = value.TrimStart();
                output.Append(value);
                return;
            }
            if (node is not IElement element)
                return;
            var tag = element.LocalName;
            if (tag is "script" or "style" or "noscript" or "iframe" or "form" or "template" or "svg" or "canvas"
                or "object" or "embed" or "input" or "button" or "video" or "audio" or "textarea" or "select" or "datalist" ||
                markLink == null && tag is "nav" or "footer" or "aside" ||
                element.HasAttribute("hidden") || element.HasAttribute("inert") || element.GetAttribute("aria-hidden") == "true")
                return;

            var heading = tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
            var block = heading || tag is "section" or "p" or "div" or "pre" or "blockquote" or "li" or "tr" or "br" or "hr"
                or "nav" or "aside" or "main" or "header" or "footer" or "article";
            if (block)
                Line();
            if (heading)
                output.Append('#', tag[1] - '0').Append(' ');
            if (tag == "li")
                output.Append("- ");
            if (tag == "img")
                output.Append("[IMAGE: ").Append(element.GetAttribute("alt") ?? "image").Append(']');
            foreach (var child in element.ChildNodes)
                Visit(child, preserve || tag == "pre");
            if (tag is "td" or "th")
                output.Append('\t');

            var eligible = markLink == null ? tag is "a" or "img" :
                tag == "a" && !element.HasAttribute("download") && !element.HasAttribute("onclick") &&
                !element.HasAttribute("ping") && !element.HasAttribute("formaction") && element.GetAttribute("role") != "button";
            if (eligible && linkCount < 250 &&
                element.GetAttribute(tag == "a" ? "href" : "src")?.Trim() is { Length: > 0 and <= 2048 } raw &&
                !raw.StartsWith('#') && Resolve(raw) is { } target)
            {
                if (markLink == null)
                    output.Append(" (").Append(target.AbsoluteUri).Append(')');
                else
                    output.Append(' ').Append(markLink(target)).Append(' ');
                linkCount++;
            }
            if (block)
                Line();
        }

        if (root != null)
            Visit(root, false);
        if (output.Length > MaxCharacters)
            throw new InvalidDataException();
        return (document.Title ?? "", InlineImage.Replace(output.ToString(), "[Image omitted]").Trim());
    }

    internal static bool IsChallenge(string title, string body)
    {
        if (body.Length > 2_000)
            return false;
        if (title.Trim().ToLowerInvariant() is "just a moment..." or "just a moment…" or "attention required! | cloudflare"
            or "access to this page has been denied" or "pardon our interruption" or "pardon our interruption...")
            return true;
        if (body.Length > 600)
            return false;
        var indicators = new[]
        {
            "performing security verification", "verifying you are human", "verify you are human",
            "checking your browser before accessing", "enable javascript and cookies to continue",
            "needs to review the security of your connection", "sorry, you have been blocked"
        };
        return indicators.Count(phrase => body.Contains(phrase, StringComparison.OrdinalIgnoreCase)) >= 2;
    }
}
