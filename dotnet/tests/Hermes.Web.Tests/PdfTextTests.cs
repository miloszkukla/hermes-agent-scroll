using Hermes.Documents;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Hermes.Web.Tests;

public sealed class PdfTextTests
{
    internal static byte[] Build(string text, int pages = 1)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var index = 1; index <= pages; index++)
        {
            var page = builder.AddPage(595, 842);
            if (text.Length > 0)
                page.AddText($"{text} page {index}", 12, new PdfPoint(36, 740), font);
        }
        return builder.Build();
    }

    [Fact]
    public void ExtractsPageTextInOrderWithoutReadingFiles()
    {
        var data = Build("Example", pages: 2);
        Assert.Equal("Example page 1\n\nExample page 2", PdfText.Extract(data, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void EmptyAndCorruptDocumentsDoNotMasqueradeAsReadableText()
    {
        Assert.Throws<InvalidDataException>(() => PdfText.Extract(Build(""), TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => PdfText.Extract("plain text"u8.ToArray(), TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => PdfText.Extract("%PDF-corrupt"u8.ToArray(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RejectsExcessiveFileSizeAndPageCounts()
    {
        var oversized = new byte[PdfText.MaxBytes + 1];
        Assert.Contains("4 MiB", Assert.Throws<InvalidDataException>(() =>
            PdfText.Extract(oversized, TestContext.Current.CancellationToken)).Message);
        Assert.Contains("64 pages", Assert.Throws<InvalidDataException>(() =>
            PdfText.Extract(Build("", 65), TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void CancellationPrecedesParsing()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => PdfText.Extract(ReadOnlyMemory<byte>.Empty, new CancellationToken(true)));
    }
}
