using System.Runtime.InteropServices;
using System.Text;

namespace Hermes.Cli.Tests;

public sealed class PromptComposerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PromptComposer WithEditor(Action<string> change, int status = 0) => new()
    {
        Variable = _ => "fixture",
        Run = (start, _) =>
        {
            change(Assert.Single(start.ArgumentList));
            return Task.FromResult(status);
        }
    };

    private static Task<bool> NoReview(string text, CancellationToken token) =>
        throw new InvalidOperationException("An invalid buffer reached operator review.");

    [Fact]
    public async Task QuotedExecutableAndArgumentsHaveNoShellOrSeedInterpolation()
    {
        string? path = null;
        var editor = new PromptComposer
        {
            Variable = name => name == "VISUAL" ? "\"front editor\" --wait 'with spaces' \"\" quote\\ me" : "unused",
            Run = (start, _) =>
            {
                Assert.False(start.UseShellExecute);
                Assert.Equal("front editor", start.FileName);
                path = start.ArgumentList[^1];
                Assert.Equal(["--wait", "with spaces", "", "quote me", path], start.ArgumentList);
                Assert.Equal(start.WorkingDirectory, Path.GetDirectoryName(path));
                Assert.EndsWith(".md", path);
                Assert.EndsWith("\n\n--help ; /exit", File.ReadAllText(path));
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(path));
                    Assert.Equal((UnixFileMode)0x1C0, File.GetUnixFileMode(start.WorkingDirectory));
                }
                File.WriteAllText(path, "#! header\r\n\r\n λ\r\n#! removed\r\n  #! kept\r\n# Notes\r\n", Encoding.UTF8);
                return Task.FromResult(0);
            }
        };
        string? shown = null;
        var prompt = await editor.EditAsync("--help ; /exit", (body, _) =>
        {
            shown = body;
            return Task.FromResult(true);
        }, Token);
        Assert.Equal("λ\n  #! kept\n# Notes", shown);
        Assert.Equal(shown, prompt);
        Assert.NotNull(path);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public void EditorFallbackAndSystemDefaultAreDirectInvocations()
    {
        var fallback = EditorCommand.StartInfo(name => name == "EDITOR" ? "editor --wait" : "", "draft.md");
        Assert.Equal("editor", fallback.FileName);
        Assert.Equal(["--wait", "draft.md"], fallback.ArgumentList);
        var system = EditorCommand.StartInfo(_ => null, "draft.md");
        Assert.Equal(OperatingSystem.IsWindows() ? "notepad.exe" : "nano", system.FileName);
        Assert.False(system.UseShellExecute);
        Assert.Equal("draft.md", Assert.Single(system.ArgumentList));
    }

    [Fact]
    public async Task MissingExecutablesAndRelativePathsAreNeverRetried()
    {
        var noPath = EditorCommand.StartInfo(_ => "missing-hermes-editor", "draft.md");
        noPath.Environment["PATH"] = "." + Path.PathSeparator + "bin";
        await Assert.ThrowsAsync<FileNotFoundException>(() => EditorCommand.RunAsync(noPath, Token));
        var relative = EditorCommand.StartInfo(_ => "./editor", "draft.md");
        await Assert.ThrowsAsync<ArgumentException>(() => EditorCommand.RunAsync(relative, Token));
    }

    [Theory]
    [InlineData("\"unterminated")]
    [InlineData("nonexistent; touch another-file")]
    [InlineData("sh -c 'another-program'")]
    [InlineData("cmd.exe /c other")]
    [InlineData("editor\nnext")]
    [InlineData("editor && other")]
    [InlineData("editor $(something)")]
    [InlineData("'' ''")]
    public void MalformedCommandsAndShellInvocationsAreRefused(string command)
    {
        Assert.Throws<ArgumentException>(() => EditorCommand.StartInfo(_ => command, "draft.md"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n\t ")]
    [InlineData("#! all\r\n#! comments\r\n")]
    public async Task EmptyBuffersCancelBeforeReview(string body)
    {
        var editor = WithEditor(path => File.WriteAllText(path, body));
        Assert.Null(await editor.EditAsync("never sent", NoReview, Token));
    }

    [Fact]
    public async Task NonzeroExitCannotSubmitEvenAnIntactSeed()
    {
        string? file = null;
        var editor = WithEditor(path => file = path, 12);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => editor.EditAsync("abandoned", NoReview, Token));
        Assert.Contains("exited unsuccessfully", error.Message);
        Assert.NotNull(file);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task CancellationDuringEditRemovesThePrivateFileWithoutPreview()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        string? file = null;
        var editor = WithEditor(path =>
        {
            file = path;
            cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.EditAsync("abandoned", NoReview, cancel.Token));
        Assert.NotNull(file);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task UnixAtomicSaveRequiresPrivateUserOwnedReplacement()
    {
        if (OperatingSystem.IsWindows()) return;
        var editor = WithEditor(path =>
        {
            File.WriteAllText(path + ".new", "replacement");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path + ".new", (UnixFileMode)0x180);
            File.Move(path + ".new", path, true);
        });
        var result = await editor.EditAsync("first", (body, _) => Task.FromResult(body == "replacement"), Token);
        Assert.Equal("replacement", result);
    }

    [Theory]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    [InlineData("fifo")]
    [InlineData("file-mode")]
    [InlineData("dir-mode")]
    [InlineData("removed")]
    public async Task UntrustedEditorPathsAreNeverReadOrFollowed(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new CliFixture();
        string outside = Path.Combine(f.Root, "outside.md");
        File.WriteAllText(outside, "unrelated");
        var editor = WithEditor(path =>
        {
            if (OperatingSystem.IsWindows()) return;
            File.Delete(path);
            switch (kind)
            {
                case "symlink": File.CreateSymbolicLink(path, outside); break;
                case "hardlink": Assert.Equal(0, Link(outside, path)); break;
                case "fifo": Assert.Equal(0, Fifo(path, 0x180)); break;
                case "file-mode":
                    File.WriteAllText(path, "public");
                    File.SetUnixFileMode(path, (UnixFileMode)0x1A4);
                    break;
                case "dir-mode":
                    File.WriteAllText(path, "private");
                    File.SetUnixFileMode(path, (UnixFileMode)0x180);
                    File.SetUnixFileMode(Path.GetDirectoryName(path)!, (UnixFileMode)0x1ED);
                    break;
            }
        });
        await Assert.ThrowsAnyAsync<IOException>(() => editor.EditAsync("seed", NoReview, Token));
        Assert.Equal("unrelated", File.ReadAllText(outside));
    }

    [Fact]
    public async Task ReplacedDirectoryCannotRedirectTheReadOrCleanup()
    {
        if (OperatingSystem.IsWindows()) return;
        string? old = null;
        string? path = null;
        try
        {
            var editor = WithEditor(file =>
            {
                path = file;
                string folder = Path.GetDirectoryName(file)!;
                old = folder + ".original";
                Directory.Move(folder, old);
                Directory.CreateDirectory(folder);
                File.WriteAllText(file, "preserve");
            });
            await Assert.ThrowsAnyAsync<IOException>(() => editor.EditAsync("seed", NoReview, Token));
            Assert.Equal("preserve", File.ReadAllText(path!));
            Assert.Empty(Directory.GetFileSystemEntries(old!));
        }
        finally
        {
            if (path != null && old != null)
            {
                File.Delete(path);
                Directory.Delete(Path.GetDirectoryName(path)!);
                Directory.Delete(old);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostPreviewChangesInvalidateTheApprovalEvenWithIdenticalSizeAndTime(bool replace)
    {
        string? path = null;
        var editor = WithEditor(file =>
        {
            path = file;
            File.WriteAllText(file, "safe");
        });
        bool reviewed = false;
        var error = await Record.ExceptionAsync(() => editor.EditAsync("seed", (text, _) =>
        {
            Assert.Equal("safe", text);
            reviewed = true;
            var modified = File.GetLastWriteTimeUtc(path!);
            if (replace) File.Delete(path!);
            File.WriteAllText(path!, "swap");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path!, (UnixFileMode)0x180);
            File.SetLastWriteTimeUtc(path!, modified);
            return Task.FromResult(true);
        }, Token));
        Assert.True(reviewed);
        Assert.True(error is IOException or InvalidOperationException, error?.ToString());
        Assert.NotNull(path);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("large")]
    [InlineData("utf8")]
    [InlineData("escape")]
    [InlineData("bidi")]
    [InlineData("nul")]
    public async Task InvalidBuffersNeverReachReview(string kind)
    {
        byte[] bytes = kind switch
        {
            "large" => new byte[65537],
            "utf8" => [0xC0, 0x80],
            "escape" => "hi\x1B[31m"u8.ToArray(),
            "bidi" => "left\u202Eright"u8.ToArray(),
            _ => "hi\0"u8.ToArray()
        };
        var editor = WithEditor(path => File.WriteAllBytes(path, bytes));
        bool seen = false;
        var error = await Record.ExceptionAsync(() => editor.EditAsync("", (_, _) =>
        {
            seen = true;
            return Task.FromResult(true);
        }, Token));
        Assert.True(error is InvalidOperationException or DecoderFallbackException or InvalidDataException, error?.ToString());
        Assert.False(seen);
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string source, string destination);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int Fifo(string path, uint mode);
}
