using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Hermes.Context;

namespace Hermes.Storage;

/// <summary>A text transcript for human review and sharing. No model replay state is carried over.</summary>
internal sealed class SaveDocument
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly string Css = """
        body{max-width:48rem;margin:3rem auto;padding:0 1.5rem;font:1rem/1.6 system-ui,sans-serif}
        h1{line-height:1.2}h2{font-size:1.1rem;border-top:1px solid #aaa;padding-top:1.2rem;margin-top:1.8rem}
        pre{font:inherit;white-space:pre-wrap;overflow-wrap:anywhere}small{font-size:.875rem}
        """.ReplaceLineEndings("\n");
    private static readonly string StyleHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Css)));
    private readonly StringBuilder _output = new();
    internal string Content => _output.ToString();
    internal int ByteCount { get; private set; }
    internal string Omissions { get; }

    internal SaveDocument(SaveSnapshot snapshot, string format, bool redact, IReadOnlyList<string> knownSecrets,
        CancellationToken token)
    {
        string[] secrets = knownSecrets.Where(s => !string.IsNullOrEmpty(s)).SelectMany(Spellings)
            .Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length).ToArray();
        Omissions = "Committed user and assistant messages only. Omitted " + Count(snapshot.AttachmentCount, "attachment") +
            " and " + Count(snapshot.ToolCount, "tool call") + ". No tool results, attachment names, expanded file context, " +
            "private reasoning, system instructions, hidden or interrupted rows, drafts or queued inputs. " +
            "Recognized inline thinking blocks are omitted from assistant text. Configured credentials are masked. " +
            (redact ? "Additional credential scanning enabled. " : "") + "Private information may remain.";
        switch (format)
        {
            case "json":
                Add("{\n  \"source\": \"hermes-transcript\",\n  \"omissions\": " + JsonSerializer.Serialize(Omissions) +
                    ",\n  \"message_count\": " + snapshot.Messages.Count.ToString(CultureInfo.InvariantCulture) + ",\n  \"messages\": [\n");
                break;
            case "md":
                Add("# Hermes conversation\n\n" + Omissions + "\n");
                break;
            case "html":
                Add($"""
                    <!doctype html>
                    <html lang="en"><head><meta charset="utf-8">
                    <meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; form-action 'none'; style-src 'sha256-{StyleHash}'">
                    <meta name="viewport" content="width=device-width, initial-scale=1">
                    <title>Hermes conversation</title><style>{Css}</style></head>
                    <body><main><h1>Hermes conversation</h1><p>{WebUtility.HtmlEncode(Omissions)}</p>
                    """ + "\n");
                break;
            default:
                throw new ArgumentException("Choose md, html or json.");
        }

        bool first = true;
        foreach (var message in snapshot.Messages)
        {
            token.ThrowIfCancellationRequested();
            string text = Clean(message.Text, secrets, redact);
            string who = message.Role == "user" ? "User" : "Assistant";
            string notes = message.Attachments > 0 ? "[" + Count(message.Attachments, "attachment") + " omitted]" : "";
            if (message.ToolCalls > 0)
                notes += (notes.Length > 0 ? " " : "") + "[" + Count(message.ToolCalls, "tool call") + " omitted]";
            if (format == "json")
            {
                if (!first) Add(",\n");
                Add("    " + JsonSerializer.Serialize(new
                {
                    role = message.Role,
                    content = text,
                    timestamp = message.Timestamp,
                    omitted_attachments = message.Attachments,
                    omitted_tool_calls = message.ToolCalls
                }));
            }
            else if (format == "html")
            {
                Add($"<section><h2>{who}</h2><pre>{WebUtility.HtmlEncode(text)}</pre>");
                if (notes.Length != 0) Add("<small>" + notes + "</small>");
                Add("</section>\n");
            }
            else
            {
                Add("\n## " + who + "\n\n");
                if (notes.Length != 0) Add(notes + "\n\n");
                // Indent every physical line as literal code. Pasted HTML, images, link
                // definitions and even arbitrarily long fence delimiters stay inert.
                if (text.Length != 0) Add("    " + text.ReplaceLineEndings("\n    ") + "\n");
            }
            first = false;
        }
        if (format == "json") Add("\n  ]\n}\n");
        if (format == "html") Add("</main></body></html>\n");
    }

    private static string Count(int number, string noun) =>
        number.ToString(CultureInfo.InvariantCulture) + " " + noun + (number == 1 ? "" : "s");

    private void Add(string chunk)
    {
        ByteCount += Encoding.UTF8.GetByteCount(chunk);
        if (ByteCount > MaxBytes) throw TooLarge();
        _output.Append(chunk);
    }

    private static IEnumerable<string> Spellings(string secret)
    {
        yield return secret;
        yield return JsonEncodedText.Encode(secret).ToString();
        yield return JsonEncodedText.Encode(secret, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        yield return Uri.EscapeDataString(secret);
        yield return WebUtility.HtmlEncode(secret);
    }

    private static string Clean(string text, string[] secrets, bool redact)
    {
        foreach (string value in secrets)
            text = text.Replace(value, value.Length >= 3 ? "***" : "*", StringComparison.Ordinal);
        if (redact) text = SecretRedactor.Redact(text);

        // A terminal or browser must never interpret control sequences in quoted data.
        var visible = new StringBuilder(text.Length);
        Span<char> buffer = stackalloc char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is not ('\n' or '\r' or '\t') && Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                visible.Append(rune.IsBmp ? "\\u" : "\\U").Append(rune.Value.ToString(rune.IsBmp ? "X4" : "X8", CultureInfo.InvariantCulture));
            else visible.Append(buffer[..rune.EncodeToUtf16(buffer)]);
            if (visible.Length > MaxBytes) throw TooLarge();
        }
        return visible.ToString().ReplaceLineEndings("\n");
    }

    private static InvalidDataException TooLarge() => new("This transcript exceeds the 8 MiB rendered file limit.");
}
