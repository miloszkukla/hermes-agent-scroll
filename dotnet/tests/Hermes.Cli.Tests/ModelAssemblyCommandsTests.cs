using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Hermes.LocalModels.Tests;

namespace Hermes.Cli.Tests;

public sealed class ModelAssemblyCommandsTests
{
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Folder(CliFixture f) => Path.Combine(f.Profile.Home, "models");
    private static string Destination(CliFixture f, byte[] bytes) =>
        Path.Combine(Folder(f), $"model-{Digest(bytes)}-{bytes.Length}.gguf");

    private static string[] Parts(CliFixture f, bool metadataOnlyFirst = false)
    {
        byte[][] pieces = GgufFixture.Split(metadataOnlyFirst);
        var paths = new string[pieces.Length];
        for (int i = 0; i < pieces.Length; i++)
        {
            paths[i] = Path.Combine(f.Workspace, $"File with spaces-{i + 1:D5}-of-{pieces.Length:D5}.gguf");
            File.WriteAllBytes(paths[i], pieces[i]);
        }
        return paths;
    }

    private sealed class Answer(Func<string> read) : TextReader
    {
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<string?>(read());
        }
    }

    private static async Task<CliResult> ReviewAsync(CliFixture f, string first, Action<string>? before = null)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        using var input = new Answer(() =>
        {
            string preview = diagnostics.ToString();
            before?.Invoke(preview);
            return Regex.Match(preview, @"Type (MERGE [A-F0-9]{6}) to assemble").Groups[1].Value;
        });
        int code = await f.App(input, output, diagnostics, true)
            .RunAsync(["--home", f.Root, "local", "merge", first], f.Token);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConsentCoversEveryPartHashAndPublishedOutputInOrder(bool metadataOnlyFirst)
    {
        using var f = new CliFixture();
        var paths = Parts(f, metadataOnlyFirst);
        var pieces = paths.Select(File.ReadAllBytes).ToArray();
        byte[] expected = GgufFixture.Combined();
        string file = Destination(f, expected);
        var settings = File.ReadAllBytes(f.Profile.SettingsPath);
        string? review = null;
        bool publishedBeforeConsent = false;
        var result = await ReviewAsync(f, paths[0], text =>
        {
            review = text;
            publishedBeforeConsent = Directory.Exists(Folder(f));
        });
        Assert.True(result.Code == 0, result.Error);
        Assert.NotNull(review);
        Assert.False(publishedBeforeConsent);
        Assert.Contains("Hashing sources   100%", review);
        Assert.Contains("Planning output   100%", review);
        Assert.DoesNotContain("Assembling model", review);
        int start = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            string block = $"Part {i + 1} of {paths.Length}   {paths[i]}\nSize   {pieces[i].Length} bytes\nSHA-256   {Digest(pieces[i])}";
            start = review.IndexOf(block, start, StringComparison.Ordinal);
            Assert.True(start >= 0, review);
            Assert.Equal(pieces[i], File.ReadAllBytes(paths[i]));
        }
        Assert.Contains($"Destination   {file}\nSize   {expected.Length} bytes\nSHA-256   {Digest(expected)}", review[start..]);
        Assert.Contains("Rechecking sources   100%", result.Error);
        Assert.Contains("Assembling model   100%", result.Error);
        Assert.Contains("Verifying model   100%", result.Error);
        Assert.Contains(file, result.Out);
        Assert.DoesNotContain("Starting llama-server", result.Error);
        Assert.Equal(expected, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Folder(f)))));
        Assert.Equal(settings, File.ReadAllBytes(f.Profile.SettingsPath));
        Assert.Empty(f.Requests);

        var repeated = await ReviewAsync(f, paths[0]);
        Assert.NotEqual(0, repeated.Code);
        Assert.DoesNotContain("to assemble,", repeated.Error);
        Assert.Equal(expected, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task MaximumSetShowsEveryHashBeforeConsentWithoutClipping()
    {
        using var f = new CliFixture();
        const ushort count = 32;
        var files = new List<string>();
        for (ushort part = 0; part < count; part++)
        {
            (string, object)[] metadata = part == 0 ?
            [
                ("general.architecture", "llama"), ("general.name", "Synthetic split"),
                ("llama.context_length", 4096), ("llama.block_count", 4), ("llama.embedding_length", 512),
                ("llama.attention.head_count", 8), ("llama.attention.head_count_kv", 2)
            ] : [];
            var bytes = GgufFixture.Build([.. metadata, ("split.no", part), ("split.tensors.count", (int)count),
                ("split.count", count)], [new($"layer{part}.weight", 0, [16])]);
            string path = Path.Combine(f.Workspace, $"Long projection-{part + 1:D5}-of-{count:D5}.gguf");
            File.WriteAllBytes(path, bytes);
            files.Add(path);
        }
        var result = await f.RunWith("no\n", true, "local", "merge", files[0]);
        Assert.True(result.Code == 0, result.Error);
        int cursor = 0;
        foreach (var path in files)
        {
            int position = result.Error.IndexOf(path, cursor, StringComparison.Ordinal);
            Assert.True(position >= 0);
            cursor = result.Error.IndexOf(Digest(File.ReadAllBytes(path)), position, StringComparison.Ordinal);
            Assert.True(cursor > position);
        }
        Assert.Contains("Destination   ", result.Error[cursor..]);
        Assert.Contains("Type MERGE ", result.Error[cursor..]);
        Assert.Empty(result.Out);
        Assert.False(Directory.Exists(Folder(f)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    [InlineData("y")]
    [InlineData("MERGE")]
    [InlineData("no")]
    public async Task OnlyTheFreshChallengeCanAuthorizePublication(string answer)
    {
        using var f = new CliFixture();
        string first = Parts(f)[0];
        var result = await f.RunWith(answer + "\nyes\n", true, "local", "merge", first);
        Assert.True(result.Code == 0, result.Error);
        Assert.Contains("Type MERGE ", result.Error);
        Assert.Contains("assembly declined", result.Error);
        Assert.Empty(result.Out);
        Assert.False(Directory.Exists(Folder(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EditorDiscardsTypeaheadAndRefusesAPastedChallenge()
    {
        using var f = new CliFixture();
        string first = Parts(f)[0];
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var keys = new Queue<char>("yes\r");
        int buffered = 0;
        bool pasted = false;
        ConsoleKeyInfo Read()
        {
            if (keys.Count == 0 && !pasted)
            {
                string challenge = Regex.Match(diagnostics.ToString(), @"Type (MERGE [A-F0-9]{6}) to assemble").Groups[1].Value;
                foreach (char c in $"\u001b[200~{challenge}\u001b[201~\r") keys.Enqueue(c);
                pasted = true;
            }
            if (!pasted && !diagnostics.ToString().Contains("Type MERGE ", StringComparison.Ordinal)) buffered++;
            char key = keys.TryDequeue(out var next) ? next : '\r';
            return new(key, key switch { '\r' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, _ => 0 },
                false, false, false);
        }
        var app = new CliApplication(TextReader.Null, output, diagnostics, true, f.CreateProvider)
        {
            InputKeys = new(Read, () => keys.Count > 0)
        };
        int code = await app.RunAsync(["--home", f.Root, "local", "merge", first], f.Token);
        Assert.True(code == 0, diagnostics.ToString());
        Assert.Equal(4, buffered);
        Assert.Contains("Paste ignored", diagnostics.ToString());
        Assert.Contains("assembly declined", diagnostics.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(Folder(f)));
    }

    [Fact]
    public async Task NoninteractiveAndPausedMergeNeverOfferApproval()
    {
        using var f = new CliFixture();
        string first = Parts(f)[0];
        var blocked = await f.RunWith("yes\n", false, "local", "merge", first);
        Assert.Equal(2, blocked.Code);
        Assert.Contains("interactive terminal", blocked.Error);
        await f.Ok("pause");
        var paused = await f.RunWith("yes\n", true, "local", "merge", first);
        Assert.NotEqual(0, paused.Code);
        Assert.DoesNotContain("Type MERGE", paused.Error);
        Assert.DoesNotContain("SHA-256", paused.Error);
        Assert.False(Directory.Exists(Folder(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task SplitAndIncompleteInputsStaySeparateFromStandaloneFiles()
    {
        using var f = new CliFixture();
        string[] paths = Parts(f);
        string whole = Path.Combine(f.Workspace, "whole.gguf");
        File.WriteAllBytes(whole, GgufFixture.Model());
        var stage = await f.RunWith("yes\n", true, "local", "stage", paths[0]);
        Assert.NotEqual(0, stage.Code);
        Assert.DoesNotContain("Allow once?", stage.Error);
        var second = await ReviewAsync(f, paths[1]);
        var standalone = await ReviewAsync(f, whole);
        File.Delete(paths[1]);
        var missing = await ReviewAsync(f, paths[0]);
        foreach (var run in new[] { second, standalone, missing })
        {
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Type MERGE", run.Error);
            Assert.Empty(run.Out);
        }
        Assert.False(Directory.Exists(Folder(f)));
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("verify")]
    [InlineData("merge", "one.gguf", "two.gguf")]
    [InlineData("verify", "one.gguf", "two.gguf")]
    [InlineData("merge", "../outside.gguf")]
    [InlineData("verify", "../outside.gguf")]
    [InlineData("merge", "test.gguf", "--yes")]
    [InlineData("merge", "test.gguf", "-y")]
    [InlineData("merge", "test.gguf", "--interactive")]
    [InlineData("merge", "test.gguf", "--executable", "llama-server")]
    [InlineData("merge", "test.gguf", "--format", "text")]
    [InlineData("merge", "test.gguf", "--json")]
    [InlineData("merge", "test.gguf", "--output", "new.gguf")]
    [InlineData("verify", "test.gguf", "--format", "stream-json")]
    [InlineData("verify", "test.gguf", "--format", "text", "--json")]
    [InlineData("verify", "test.gguf", "--yes")]
    [InlineData("verify", "test.gguf", "--executable", "llama-server")]
    public async Task ArgumentErrorsAreRejectedBeforeOpeningTheProfile(params string[] args)
    {
        using var f = new CliFixture();
        string missing = Path.Combine(f.Root, "missing");
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        int code = await f.App(TextReader.Null, output, diagnostics, true)
            .RunAsync(["--home", missing, "local", .. args], f.Token);
        Assert.Equal(2, code);
        Assert.DoesNotContain("Type MERGE", diagnostics.ToString());
        Assert.False(Directory.Exists(missing));
        Assert.Empty(output.ToString());
    }
}
