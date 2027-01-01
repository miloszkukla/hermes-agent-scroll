using System.Text;
using System.Text.Json;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void SaveCommandRecognizesMainAliasesAndQuotedLiteralNames()
    {
        Assert.Null(SaveCommand.Parse(null));
        Assert.Null(SaveCommand.Parse("   "));
        Assert.Equal(new SaveCommand("md"), SaveCommand.Parse("MARKDOWN"));
        Assert.Equal(new SaveCommand("html", Redact: true), SaveCommand.Parse("html --redact"));
        Assert.Equal(new SaveCommand("json", "A B.json", true), SaveCommand.Parse("snapshot 'A B.json' redact"));
        Assert.Equal(new SaveCommand("md", @"D:\Notes A\x.MD"), SaveCommand.Parse("md \"D:\\Notes A\\x.MD\""));
        Assert.Equal(new SaveCommand("html", "example.htm"), SaveCommand.Parse("Html example.htm"));
        Assert.Equal(new SaveCommand("md", "notes.markdown"), SaveCommand.Parse("md notes.markdown"));
    }

    [Theory]
    [InlineData("redact")]
    [InlineData("md --yes")]
    [InlineData("json --redact file.json")]
    [InlineData("html example.json")]
    [InlineData("json data.json extra.json")]
    [InlineData("md x.md --redact --redact")]
    [InlineData("md 'unclosed.md")]
    [InlineData("md \"x.md\"redact")]
    [InlineData("md ''")]
    [InlineData("md \u202eabc.md")]
    [InlineData("md note.md\n--redact")]
    [InlineData("zip")]
    [InlineData("md hidden\u00ADtext.md")]
    public void SaveCommandDoesNotGuessUnsupportedOrAmbiguousInputs(string arguments) =>
        Assert.Throws<ArgumentException>(() => SaveCommand.Parse(arguments));

    private string SaveChat(string content = "A committed question")
    {
        string id = _host.CreateChat("Private title", _workspace).Id;
        _host.Store.AppendBatch(id, [new("user", content), new("assistant", "An answer ✓")]);
        return id;
    }

    [Theory]
    [InlineData("md")]
    [InlineData("json")]
    [InlineData("html")]
    public async Task SaveTranscriptCreatesExactReviewedBytesWithNoChatOrModelEffects(string format)
    {
        string id = SaveChat();
        _host.Store.SaveDraft(id, "Draft before save.");
        var previous = _host.Store.Get(id);
        var target = Path.Combine(_workspace, $"Notes with spaces.{format}");
        int reviews = 0;
        SavePreview? seen = null;
        var path = await _host.SaveAsync(id, new(format, target), (preview, ct) =>
        {
            reviews++;
            Assert.Equal(Token, ct);
            Assert.Equal(target, preview.Path);
            Assert.False(File.Exists(target));
            Assert.Equal(format, preview.Format);
            Assert.False(preview.Redacted);
            Assert.Equal(2, preview.MessageCount);
            Assert.Equal(0, preview.ToolCount);
            Assert.Equal(0, preview.AttachmentCount);
            Assert.Contains("A committed question", preview.Content);
            Assert.DoesNotContain("Private title", preview.Content);
            Assert.DoesNotContain("Draft before save.", preview.Content);
            Assert.DoesNotContain("A committed question", preview.ToString());
            Assert.DoesNotContain("A committed question", JsonSerializer.Serialize(preview));
            Assert.Contains("private reasoning", preview.Omissions);
            seen = preview;
            return Task.FromResult(true);
        }, Token);
        Assert.Equal(1, reviews);
        Assert.Equal(target, path);
        Assert.NotNull(seen);
        var bytes = File.ReadAllBytes(target);
        Assert.Equal(seen.ByteCount, bytes.Length);
        Assert.Equal(Encoding.UTF8.GetBytes(seen.Content), bytes);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        Assert.Equal(previous, _host.Store.Get(id));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_routes);
    }

    [Fact]
    public async Task SaveTranscriptDefaultWaitsForExplicitConsentAndNeverOverwrites()
    {
        string id = SaveChat();
        string parent = Path.Combine(_profile.Home, "sessions", "saved");
        Assert.Null(await _host.SaveAsync(id, new("md"), (p, _) =>
        {
            Assert.Equal(parent, Path.GetDirectoryName(p.Path));
            Assert.False(Directory.Exists(parent));
            return Task.FromResult(false);
        }, Token));
        Assert.False(Directory.Exists(parent));
        var first = await _host.SaveAsync(id, new("markdown"), (_, _) => Task.FromResult(true), Token);
        var second = await _host.SaveAsync(id, new("markdown"), (_, _) => Task.FromResult(true), Token);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.EndsWith(".md", first);
        Assert.StartsWith("hermes_conversation_", Path.GetFileName(first));
        Assert.Equal(2, Directory.GetFiles(parent).Length);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(parent));
    }

    [Theory]
    [InlineData("md")]
    [InlineData("json")]
    [InlineData("html")]
    public async Task SaveTranscriptMasksConfiguredCredentialsAndOffersAdditionalScanning(string format)
    {
        const string key = "temporary-secret?A&B+%";
        const string credential = "sk-abcdefghijklmnop987654321";
        _host.ConfigureTemporary(_host.Settings, key);
        string id = SaveChat($"{key}\n{JsonEncodedText.Encode(key)}\n{Uri.EscapeDataString(key)}\n{credential}\npassword=PrivateMarker");
        int seen = 0;
        foreach (bool redact in new[] { false, true })
        {
            Assert.Null(await _host.SaveAsync(id, new(format, Redact: redact), (p, _) =>
            {
                seen++;
                Assert.Equal(redact, p.Redacted);
                Assert.DoesNotContain("temporary-secret", p.Content);
                Assert.Equal(!redact, p.Content.Contains(credential, StringComparison.Ordinal));
                Assert.Equal(!redact, p.Content.Contains("PrivateMarker", StringComparison.Ordinal));
                return Task.FromResult(false);
            }, Token));
        }
        Assert.Equal(2, seen);
        Assert.Equal(2, _host.Store.Messages(id).Count);
        Assert.Contains(key, _host.Store.Messages(id)[0].Content);
    }

    [Fact]
    public async Task SaveTranscriptRendersHostileMarkupAsInertQuotedText()
    {
        const string hostile = "</pre><script>alert(1)</script><img src=x onerror=alert(2)>\r\n" +
            "~~~\r# heading\n![remote](https://example.invalid/x)\n\u001b[0m\u202ehidden\U000E0061🙂";
        string id = SaveChat(hostile);
        var html = await _host.SaveAsync(id, new("html"), (_, _) => Task.FromResult(true), Token);
        var page = File.ReadAllText(html!);
        Assert.Contains("default-src 'none'", page);
        Assert.Contains("style-src 'sha256-", page);
        Assert.Contains("&lt;/pre&gt;&lt;script&gt;", page);
        Assert.DoesNotContain("<script", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\u001b', page);
        Assert.DoesNotContain('\u202e', page);

        var md = await _host.SaveAsync(id, new("md"), (_, _) => Task.FromResult(true), Token);
        var literal = File.ReadAllText(md!);
        Assert.Contains("\n    </pre><script>", literal);
        Assert.Contains("\n    ~~~\n    # heading\n    ![remote]", literal);
        Assert.Contains(@"\u001B[0m\u202Ehidden\U000E0061🙂", literal);
    }
}
