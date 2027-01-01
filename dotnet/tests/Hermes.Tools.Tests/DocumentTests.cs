using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Hermes.Documents;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace Hermes.Tools.Tests;

public sealed class DocumentTests : ToolFixture
{
    [Fact]
    public async Task WorkspacePdfTextDoesNotAuthorizeOverwrite()
    {
        var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        pdf.AddPage(595, 842).AddText("Report from June", 12, new PdfPoint(36, 740), font);
        var source = pdf.Build();
        string path = Path.Join(Workspace, "report.pdf");
        await File.WriteAllBytesAsync(path, source, Token);
        using var session = new WorkspaceTools(Home, Workspace, Allow);
        var data = await Run(session, "read_file", new { path = "report.pdf" });
        Assert.True(data.GetProperty("extracted_document").GetBoolean());
        Assert.Contains("Report from June", data.GetProperty("content").GetString());
        Assert.True((await Call(session, "write_file", new { path = "report.pdf", content = "replacement" })).IsError);
        Assert.Equal(source, await File.ReadAllBytesAsync(path, Token));
    }

    [Fact]
    public void AttachmentExtractionUsesOnlyTheSuppliedBytesAndHonorsLimits()
    {
        var bytes = """{"cells":[{"cell_type":"markdown","source":"From bytes"}]}"""u8.ToArray();
        Assert.Contains("From bytes", DocumentText.Read("no-local-path.ipynb", bytes, Token));
        Assert.Null(DocumentText.Read("notes.md", bytes, Token));
        Assert.Throws<InvalidDataException>(() => DocumentText.Read("big.docx", new byte[8 * 1024 * 1024 + 1], Token));
        Assert.Throws<OperationCanceledException>(() => DocumentText.Read("book.ipynb", bytes, new CancellationToken(true)));
    }

    private string Package(string fileName, params (string Name, string Xml)[] parts)
    {
        var path = Path.Join(Workspace, fileName);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, xml) in parts)
        {
            using var part = archive.CreateEntry(name).Open();
            part.Write(Encoding.UTF8.GetBytes(xml));
        }
        return path;
    }

    [Fact]
    public async Task WordParagraphsKeepBreaksButExcludePhoneticAnnotations()
    {
        var path = Package("report.docx", ("word/document.xml", """
            <w:document xmlns:w="urn:word"><w:body>
            <w:p><w:r><w:t>Start</w:t><w:tab/></w:r>
            <w:ruby><w:rt><w:r><w:t>Noise</w:t></w:r></w:rt>
            <w:rubyBase><w:r><w:t>Here</w:t></w:r></w:rubyBase></w:ruby>
            </w:p><w:p><w:r><w:t>Next</w:t><w:br/><w:t>line</w:t></w:r></w:p></w:body></w:document>
            """));
        var result = await Run(new WorkspaceTools(Home, Workspace), "read_file", new { path });
        Assert.True(result.GetProperty("extracted_document").GetBoolean());
        Assert.Equal("1|Start\tHere\n2|Next\n3|line\n", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task RejectsMissingPartsMalformedMarkupAndDocumentTypeDeclarations()
    {
        var tools = new WorkspaceTools(Home, Workspace);
        var paths = new[]
        {
            Package("empty.docx", ("other.xml", "<document/>")),
            Package("broken.docx", ("word/document.xml", "<document>")),
            Package("unsupported.docx", ("word/document.xml", """<!DOCTYPE doc [<!ENTITY x "INJECT">]><doc><p><t>&x;</t></p></doc>""")),
            Package("huge.docx", ("word/document.xml", new string(' ', 8 * 1024 * 1024 + 1))),
            Seed("malformed.xlsx", "broken archive"),
            Seed("malformed.ipynb", "not a notebook")
        };
        foreach (var path in paths)
        {
            var result = await Call(tools, "read_file", new { path });
            Assert.True(result.IsError, path);
            Assert.DoesNotContain("INJECT", result.Content);
        }
    }

    [Fact]
    public async Task SpreadsheetTextUsesTabSeparatedSparseColumnsAndVisibleSheetsOnly()
    {
        var path = Package("book.xlsx",
            ("xl/workbook.xml", """
                <workbook xmlns:r="urn:rels"><sheets>
                <sheet name="Table" r:id="r1"/><sheet name="Other" r:id="r2" state="hidden"/>
                </sheets></workbook>
                """),
            ("xl/_rels/workbook.xml.rels", """
                <Relationships>
                <Relationship Id="r1" Target="worksheets/sheet1.xml"/>
                <Relationship Id="r2" Target="/xl/worksheets/sheet2.xml"/>
                </Relationships>
                """),
            ("xl/sharedStrings.xml", "<sst><si><t>First</t><rPh><t>annotation</t></rPh></si></sst>"),
            ("xl/worksheets/sheet1.xml", """
                <worksheet><sheetData>
                <row><c t="s"><v>0</v></c><c r="C1" t="inlineStr"><is><t>Third</t><rPh><t>annotation</t></rPh></is></c></row>
                <row><c t="b"><v>1</v></c><c><v>42</v></c></row>
                </sheetData></worksheet>
                """),
            ("xl/worksheets/sheet2.xml", "<worksheet><sheetData><row><c><v>99</v></c></row></sheetData></worksheet>"));
        var result = await Run(new WorkspaceTools(Home, Workspace), "read_file", new { path });
        var content = result.GetProperty("content").GetString();
        Assert.Contains("Sheet: Table", content);
        Assert.Contains("2|First\t\tThird\n3|TRUE\t42\n", content);
        Assert.DoesNotContain("annotation", content);
        Assert.DoesNotContain("Other", content);
        Assert.DoesNotContain("99", content);
    }

    [Fact]
    public async Task SlidesUseNaturalOrderAndSkipHiddenSlides()
    {
        var path = Package("slides.pptx",
            ("ppt/slides/slide10.xml", "<slide><p><t>Last</t></p></slide>"),
            ("ppt/slides/slide1.xml", """<slide show="0"><p><t>Invisible</t></p></slide>"""),
            ("ppt/slides/slide2.xml", "<slide><p><t>First</t></p></slide>"));
        var result = await Run(new WorkspaceTools(Home, Workspace), "read_file", new { path });
        var content = result.GetProperty("content").GetString()!;
        Assert.Contains("2|First\n", content);
        Assert.Contains("4|Last\n", content);
        Assert.DoesNotContain("Invisible", content);
    }

    [Theory]
    [InlineData("doc.odt")]
    [InlineData("sheets.ods")]
    [InlineData("slides.odp")]
    public async Task OpenDocumentTextSupportsNormalPagination(string name)
    {
        var path = Package(name, ("content.xml", """
            <doc xmlns:text="urn:test"><text:h>Header</text:h><text:p>One <text:span>two</text:span></text:p></doc>
            """));
        var result = await Run(new WorkspaceTools(Home, Workspace), "read_file", new { path, offset = 2, limit = 1 });
        Assert.Equal("2|One two\n", result.GetProperty("content").GetString());
    }

    [Fact]
    public async Task NotebookExcludesRichMediaMetadataAndAnsiAndDoesNotAuthorizeOverwrite()
    {
        var tools = new WorkspaceTools(Home, Workspace, Allow);
        var path = Seed("work.ipynb", """
            {"metadata":{"extra":"excluded"},"cells":[{"cell_type":"markdown","source":["Title\n"]},
            {"cell_type":"code","source":"2 + 2","outputs":[
              {"output_type":"stream","text":"old\rnew\n\u001b[31mred\u001b[0m"},
              {"output_type":"execute_result","data":{"text/plain":"4","text/html":"<p>excluded</p>"}},
              {"output_type":"display_data","data":{"image/png":"excluded"}}]}]}
            """);
        var result = await Run(tools, "read_file", new { path });
        var content = result.GetProperty("content").GetString();
        Assert.Contains("Title", content);
        Assert.Contains("2 + 2", content);
        Assert.Contains("|new\n", content);
        Assert.Contains("|red\n", content);
        Assert.Contains("|4\n", content);
        Assert.Contains("[image/png output omitted]", content);
        Assert.DoesNotContain("excluded", content);
        Assert.DoesNotContain("old", content);
        Assert.True((await Call(tools, "write_file", new { path, content = "changed" })).IsError);
    }

    [Fact]
    public async Task NotebookLargeOutputsAreCountedAndClipped()
    {
        var output = new { output_type = "stream", text = new string('a', 30_000) };
        var cell = new { cell_type = "code", source = "generate()", outputs = new[] { output } };
        var path = Seed("log.ipynb", JsonSerializer.Serialize(new { cells = new[] { cell } }));
        var result = await Run(new WorkspaceTools(Home, Workspace), "read_file", new { path });
        var text = result.GetProperty("content").GetString()!;
        Assert.Contains("output chars truncated in log.ipynb, cell 1", text);
        Assert.DoesNotContain(new string('a', 20_001), text);
    }
}
