using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Hermes.Documents;

/// <summary>Extract an existing PDF text layer from memory. Never opens a path or fetches linked resources.</summary>
public static class PdfText
{
    public const int MaxBytes = 4 * 1024 * 1024;
    public const int MaxPages = 64;
    public const int MaxCharacters = 300_000;

    public static string Extract(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        Read(data, cancellationToken).Text;

    internal static (string Title, string Text) Read(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length > MaxBytes)
            throw new InvalidDataException("A PDF can be at most 4 MiB.");
        if (!data.Span.StartsWith("%PDF-"u8))
            throw new InvalidDataException("The selected file is not a PDF.");

        try
        {
            using var document = PdfDocument.Open(data, new ParsingOptions
            {
                MaxStackDepth = 64,
                UseLenientParsing = false,
                SkipMissingFonts = true
            });
            if (document.IsEncrypted)
                throw new InvalidDataException("Encrypted PDFs are not supported.");
            if (document.NumberOfPages is < 1 or > MaxPages)
                throw new InvalidDataException("Choose a PDF of 1 to 64 pages.");
            var text = new StringBuilder();
            for (var index = 1; index <= document.NumberOfPages; index++)
            {
                token.ThrowIfCancellationRequested();
                var page = document.GetPage(index);
                if (page.Letters.Count > MaxCharacters - text.Length)
                    throw new InvalidDataException("PDF text exceeds 300,000 characters.");
                var body = ContentOrderTextExtractor.GetText(page).Trim();
                if (body.Length == 0)
                    continue;
                if (text.Length != 0)
                    text.Append("\n\n");
                if (text.Length + body.Length > MaxCharacters)
                    throw new InvalidDataException("PDF text exceeds 300,000 characters.");
                text.Append(body);
            }
            token.ThrowIfCancellationRequested();
            if (text.Length == 0)
                throw new InvalidDataException("No readable PDF text was found. Scanned pages require OCR.");
            return (document.Information.Title ?? "", text.ToString());
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or InvalidDataException or OutOfMemoryException))
        {
            // Parser exceptions may contain arbitrary fragments from the file.
            throw new InvalidDataException("The PDF could not be read. Use a valid, unencrypted PDF with a text layer.");
        }
    }
}
