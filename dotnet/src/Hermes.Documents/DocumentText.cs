using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Hermes.Documents;

/// <summary>Extract only text. No external converters, file extraction, formulas, scripts or external XML resources.</summary>
public static partial class DocumentText
{
    private const int MaxCharacters = 2_000_000;
    private const int MaxXmlBytes = 8 * 1024 * 1024;

    /// <summary>Extract a supported document from supplied bytes. Returns null for other extensions and never opens a path.</summary>
    public static string? Read(string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.AsSpan().StartsWith("%PDF-"u8)) return PdfText.Extract(bytes, token);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".ipynb" or ".docx" or ".xlsx" or ".pptx" or ".odt" or ".ods" or ".odp"))
            return null;
        if (bytes.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("This document exceeds the 8 MiB input limit.");
        try
        {
            var output = new StringBuilder();
            if (ext == ".ipynb")
                ReadNotebook(path, bytes, output, token);
            else
                ReadOffice(ext, bytes, output, token);
            var text = output.ToString().TrimEnd('\r', '\n');
            return string.IsNullOrWhiteSpace(text) ? throw new InvalidDataException("The document has no readable text.") : text;
        }
        catch (Exception ex) when (ex is XmlException or JsonException or EndOfStreamException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("This document is malformed or contains unsupported markup.", ex);
        }
    }

    private static void Append(StringBuilder builder, string value)
    {
        if (builder.Length + value.Length > MaxCharacters)
            throw new InvalidDataException("The extracted text exceeds two million characters. Choose a smaller document.");
        builder.Append(value);
    }

    [GeneratedRegex(@"^(?:ppt/slides/slide)([0-9]{1,6})\.xml$", RegexOptions.CultureInvariant)]
    private static partial Regex SlidePath();

    private static void ReadOffice(string ext, byte[] bytes, StringBuilder output, CancellationToken token)
    {
        using var source = new MemoryStream(bytes, writable: false);
        using var package = new ZipArchive(source, ZipArchiveMode.Read);
        if (package.Entries.Count > 4096)
            throw new InvalidDataException("This document contains too many parts.");
        var loaded = 0L;
        XDocument Load(string path)
        {
            token.ThrowIfCancellationRequested();
            var entry = package.GetEntry(path) ?? throw new InvalidDataException("A required document part is missing.");
            loaded += entry.Length;
            if (entry.Length > MaxXmlBytes || loaded > MaxXmlBytes * 2)
                throw new InvalidDataException("The uncompressed document is too large.");
            using var stream = entry.Open();
            var buffer = new byte[checked((int)entry.Length)];
            stream.ReadExactly(buffer);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("The document contains inconsistent entry sizes.");
            using var input = new MemoryStream(buffer, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmlBytes,
                IgnoreProcessingInstructions = true
            };
            var nodes = 0;
            using (var preflight = XmlReader.Create(input, settings))
                while (preflight.Read())
                {
                    if ((++nodes & 1023) == 0)
                        token.ThrowIfCancellationRequested();
                    if (preflight.Depth > 128 || nodes > 500_000)
                        throw new InvalidDataException("Document markup is too large or deeply nested.");
                }
            input.Position = 0;
            using var xml = XmlReader.Create(input, settings);
            return XDocument.Load(xml, LoadOptions.PreserveWhitespace);
        }

        if (ext == ".docx")
            Paragraphs(Load("word/document.xml"), output);
        else if (ext == ".xlsx")
        {
            var strings = package.GetEntry("xl/sharedStrings.xml") == null ? [] :
                Named(Load("xl/sharedStrings.xml"), "si").Select(CellString).ToArray();
            var relations = Named(Load("xl/_rels/workbook.xml.rels"), "Relationship")
                .Where(r => (string?)r.Attribute("TargetMode") != "External" && r.Attribute("Id") != null)
                .ToDictionary(r => r.Attribute("Id")!.Value, r => (string?)r.Attribute("Target") ?? "");
            foreach (var sheet in Named(Load("xl/workbook.xml"), "sheet"))
            {
                var id = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
                if ((string?)sheet.Attribute("state") is "hidden" or "veryHidden" || id == null ||
                    !relations.TryGetValue(id, out var target))
                    continue;
                var part = target.TrimStart('/');
                if (part.StartsWith("worksheets/", StringComparison.Ordinal))
                    part = "xl/" + part;
                if (!part.StartsWith("xl/worksheets/", StringComparison.Ordinal) || part.Contains("..", StringComparison.Ordinal))
                    continue;
                Append(output, $"# ── Sheet: {(string?)sheet.Attribute("name") ?? "Sheet"} ──\n");
                var start = output.Length;
                Worksheet(Load(part), strings, output, token);
                Append(output, start == output.Length ? "(empty)\n\n" : "\n");
            }
        }
        else if (ext == ".pptx")
        {
            var slides = package.Entries.Select(e => SlidePath().Match(e.FullName)).Where(m => m.Success)
                .OrderBy(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            foreach (var slide in slides)
            {
                var doc = Load(slide.Value);
                if ((string?)doc.Root?.Attribute("show") is "0" or "false")
                    continue;
                Append(output, $"# ── Slide {slide.Groups[1].Value} ──\n");
                Paragraphs(doc, output);
            }
        }
        else
        {
            var content = Load("content.xml");
            foreach (var paragraph in content.Descendants().Where(n => n.Name.LocalName is "p" or "h"))
                Append(output, paragraph.Value + "\n");
        }
    }

    private static IEnumerable<XElement> Named(XContainer parent, string name) =>
        parent.Descendants().Where(n => n.Name.LocalName == name);

    private static void Paragraphs(XDocument document, StringBuilder output)
    {
        foreach (var paragraph in Named(document, "p"))
        {
            foreach (var item in paragraph.Descendants())
            {
                if (item.Name.LocalName is not ("t" or "br" or "cr" or "tab") || item.Ancestors().Any(n => n.Name.LocalName == "rt"))
                    continue;
                Append(output, item.Name.LocalName switch { "tab" => "\t", "t" => item.Value, _ => "\n" });
            }
            Append(output, "\n");
        }
    }

    private static string CellString(XElement item) => string.Concat(item.Elements()
        .Where(e => e.Name.LocalName is "t" or "r")
        .Select(e => e.Name.LocalName == "t" ? e.Value : Child(e, "t")?.Value));

    private static XElement? Child(XElement item, string name) => item.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static void Worksheet(XDocument sheet, string[] shared, StringBuilder output, CancellationToken token)
    {
        foreach (var row in Named(sheet, "row"))
        {
            token.ThrowIfCancellationRequested();
            var next = 0;
            var prior = -1;
            foreach (var cell in row.Elements().Where(c => c.Name.LocalName == "c"))
            {
                var column = next++;
                if ((string?)cell.Attribute("r") is { } address)
                {
                    var value = 0;
                    foreach (var ch in address.TakeWhile(char.IsAsciiLetter))
                    {
                        value = value * 26 + char.ToUpperInvariant(ch) - 'A' + 1;
                        if (value > 16_384)
                            throw new InvalidDataException("A cell is outside the worksheet.");
                    }
                    if (value > 0) column = value - 1;
                    next = column + 1;
                }
                var raw = Child(cell, "v")?.Value ?? "";
                var text = (string?)cell.Attribute("t") switch
                {
                    "s" => int.TryParse(raw, out var i) && i >= 0 && i < shared.Length ? shared[i] : "",
                    "inlineStr" => Child(cell, "is") is { } inline ? CellString(inline) : "",
                    "b" => raw is "1" or "true" or "TRUE" ? "TRUE" : "FALSE",
                    "e" => raw.Length == 0 ? "#ERROR" : raw,
                    _ => raw
                };
                if (text.Length == 0)
                    continue;
                if (column <= prior || column >= 16_384)
                    throw new InvalidDataException("Invalid cell order or worksheet width.");
                Append(output, new string('\t', prior == -1 ? column : column - prior));
                Append(output, text);
                prior = column;
            }
            Append(output, "\n");
        }
    }

    private static void ReadNotebook(string path, byte[] bytes, StringBuilder output, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(PlainText.Decode(bytes));
        var root = doc.RootElement;
        var cells = Field(root, "cells").ValueKind == JsonValueKind.Array ? Array(root, "cells") :
            Array(root, "worksheets").SelectMany(sheet => Array(sheet, "cells"));
        int markdown = 0, code = 0;
        foreach (var cell in cells)
        {
            token.ThrowIfCancellationRequested();
            var type = Text(Field(cell, "cell_type"));
            var label = type switch
            {
                "code" => $"Code cell {++code}",
                "markdown" => $"Markdown cell {++markdown}",
                "raw" => "Raw cell",
                _ => null
            };
            if (label == null)
                continue;
            var value = Field(cell, "source");
            var source = Text(value.ValueKind == JsonValueKind.Undefined ? Field(cell, "input") : value);
            Append(output, $"# ── {label} ──\n{source.TrimEnd('\n')}\n\n");
            if (type != "code")
                continue;
            var log = string.Join('\n', Array(cell, "outputs").Select(NotebookOutput).Where(s => s.Length > 0));
            if (log.Length == 0)
                continue;
            if (log.Length > 20_000)
                log = log[..20_000] + $"\n… [{log.Length - 20_000:N0} output chars truncated in {Path.GetFileName(path)}, cell {code}]";
            Append(output, $"# ── Output (cell {code}) ──\n{log.TrimEnd('\n')}\n\n");
        }
    }

    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string Text(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => string.Concat(element.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString())),
        JsonValueKind.String => element.GetString()!,
        _ => ""
    };

    private static string NotebookOutput(JsonElement output)
    {
        var type = Text(Field(output, "output_type"));
        var data = Field(output, "data");
        var text = type switch
        {
            "stream" => Text(Field(output, "text")),
            "error" or "pyerr" => $"Error: {Text(Field(output, "ename"))}: {Text(Field(output, "evalue"))}\n" +
                string.Join('\n', Array(output, "traceback").Select(Text)),
            "execute_result" or "display_data" or "pyout" => data.ValueKind != JsonValueKind.Object
                ? Text(Field(output, "text")) : Text(Field(data, "text/plain")) is { Length: > 0 } plain
                    ? plain : Text(Field(data, "text/markdown")),
            _ => ""
        };
        if (text.Length == 0 && data.ValueKind == JsonValueKind.Object)
        {
            var mime = data.EnumerateObject().FirstOrDefault();
            return mime.Value.ValueKind == JsonValueKind.Undefined ? "" : $"[{mime.Name} output omitted]";
        }
        return string.Join('\n', PlainText.CleanOutput(text.Replace("\r\n", "\n", StringComparison.Ordinal)).Split('\n')
            .Select(line => line.TrimEnd('\r')).Select(line => line[(line.LastIndexOf('\r') + 1)..]));
    }
}
