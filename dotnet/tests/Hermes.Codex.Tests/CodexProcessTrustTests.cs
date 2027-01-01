using System.Runtime.InteropServices;
using Hermes.Core;

namespace Hermes.Codex.Tests;

public sealed partial class CodexProcessTests
{
    [DllImport("libc", EntryPoint = "link")]
    private static extern int HardLink(string path, string destination);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakePipe(string path, uint mode);

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    private static void Mode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(path, mode);
    }

    private static void Private(string path)
    {
        Directory.CreateDirectory(path);
        Mode(path, PrivateDirectory);
    }

    private void ReplaceImage(bool sameInode)
    {
        if (!sameInode)
        {
            var copy = _selected + ".copy";
            File.Copy(_selected, copy);
            File.Move(copy, _selected, overwrite: true);
            return;
        }
        var when = File.GetLastWriteTimeUtc(_selected);
        Mode(_selected, PrivateDirectory);
        using (var file = new FileStream(_selected, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 1;
            var data = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(data ^ 1));
        }
        File.SetLastWriteTimeUtc(_selected, when);
        Mode(_selected, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacedOrChangedImageAfterReviewIsNeverStarted(bool sameInode)
    {
        bool reviewed = false;
        await Assert.ThrowsAsync<IOException>(() => Open((_, _) =>
        {
            reviewed = true;
            ReplaceImage(sameInode);
            return Task.FromResult(true);
        }));
        Assert.True(reviewed);
        Assert.False(Directory.Exists(Owner));
    }

    [Fact]
    public async Task ChangingExecutableAfterStartupTerminatesEvenWhenTheBytesAreIdentical()
    {
        await using var owned = await Running();
        ReplaceImage(false);
        Assert.Throws<IOException>(owned.Check);
        await owned.Completion.WaitAsync(TimeSpan.FromSeconds(6), Token);
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("hard-linked")]
    [InlineData("public-write")]
    [InlineData("plain")]
    [InlineData("dynamic")]
    [InlineData("fifo")]
    public async Task ExecutableMustBeAStaticTrustedFileBeforeAsking(string kind)
    {
        string path = _selected + ".other";
        switch (kind)
        {
            case "linked": File.CreateSymbolicLink(path, _selected); break;
            case "hard-linked": Assert.Equal(0, HardLink(_selected, path)); break;
            case "public-write":
                File.Copy(_selected, path);
                Mode(path, PrivateDirectory | UnixFileMode.OtherWrite);
                break;
            case "plain":
                await File.WriteAllTextAsync(path, "not a binary", Token);
                Mode(path, PrivateDirectory);
                break;
            case "dynamic":
                var bytes = await File.ReadAllBytesAsync(_selected, Token);
                int firstHeader = checked((int)BitConverter.ToInt64(bytes, 32));
                BitConverter.GetBytes(3).CopyTo(bytes, firstHeader); // PT_INTERP
                await File.WriteAllBytesAsync(path, bytes, Token);
                Mode(path, PrivateDirectory);
                break;
            case "fifo": Assert.Equal(0, MakePipe(path, 0x1c0)); break;
        }
        int count = 0;
        var error = await Record.ExceptionAsync(() => CodexProcess.OpenAsync(_profile, path,
            CodexOperation.Status, null, (_, _) =>
            {
                count++;
                return Task.FromResult(false);
            }, Token, allowNetwork: false).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.True(error is IOException or InvalidDataException);
        Assert.Equal(0, count);
        Assert.False(Directory.Exists(Owner));
    }

    [Theory]
    [InlineData(CodexOperation.Chat, "model-1.0")]
    [InlineData(CodexOperation.Login, null)]
    [InlineData(CodexOperation.Logout, null)]
    [InlineData(CodexOperation.Status, null)]
    public async Task DeclineCreatesNoStateAndShowsTheCorrectAction(CodexOperation operation, string? model)
    {
        ApprovalRequest? seen = null;
        Assert.Null(await CodexProcess.OpenAsync(_profile, _selected, operation, model, (approval, _) =>
        {
            seen = approval;
            return Task.FromResult(false);
        }, Token, allowNetwork: false));
        Assert.NotNull(seen);
        Assert.Contains("Operation   " + operation, seen.Details);
        if (model != null) Assert.Contains("Model   " + model, seen.Details);
        else Assert.DoesNotContain("Model   ", seen.Details);
        Assert.False(Directory.Exists(Owner));
    }

    [Fact]
    public async Task ApprovalFailureDoesNotLeakDetailsOrBlockFutureWork()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Open((_, _) =>
            throw new InvalidOperationException("synthetic private data")));
        Assert.DoesNotContain("synthetic private data", failure.ToString());
        Assert.False(Directory.Exists(Owner));
        await using var retry = await Running();
        retry.Check();
    }

    [Fact]
    public async Task SharedProfileReportsSpecificPermissionsWithoutLeakingThePath()
    {
        Mode(_profile, PrivateDirectory | UnixFileMode.GroupRead);
        var error = await Assert.ThrowsAsync<CodexAccessException>(() => Open());
        Assert.Contains("0700", error.Message);
        Assert.DoesNotContain(_profile, error.Message);
        Assert.False(Directory.Exists(Owner));
    }

    [Theory]
    [InlineData("unowned")]
    [InlineData("linked-root")]
    [InlineData("linked-profile")]
    [InlineData("replaced-owner")]
    [InlineData("copied-root")]
    public async Task MissingOrUntrustedOwnershipFailsBeforeApproval(string change)
    {
        string home = _profile;
        switch (change)
        {
            case "unowned":
                Private(Owner);
                Private(Data);
                break;
            case "linked-root":
                Directory.CreateSymbolicLink(Owner, _root.FullName);
                break;
            case "linked-profile":
                home = Path.Join(_root.FullName, "alias");
                Directory.CreateSymbolicLink(home, _profile);
                break;
            case "replaced-owner":
                await (await Running()).DisposeAsync();
                File.WriteAllBytes(Path.Join(Owner, "owner"), new byte[32]);
                break;
            case "copied-root":
                await (await Running()).DisposeAsync();
                home = Path.Join(_root.FullName, "new-owner");
                Private(home);
                Directory.Move(Owner, Path.Join(home, "codex-app-server"));
                break;
        }
        int count = 0;
        await Assert.ThrowsAsync<IOException>(() => CodexProcess.OpenAsync(home, _selected,
            CodexOperation.Status, null, (_, _) =>
            {
                count++;
                return Task.FromResult(true);
            }, Token, allowNetwork: false));
        Assert.Equal(0, count);
    }

    [Theory]
    [InlineData("config")]
    [InlineData("credential-link")]
    [InlineData("hard-link")]
    [InlineData("public-account")]
    [InlineData("fifo-account")]
    [InlineData("plugin")]
    [InlineData("linked-temporary")]
    [InlineData("linked-generated")]
    [InlineData("other-root-file")]
    public async Task UnknownOrLinkedStateFailsBeforeApproval(string kind)
    {
        await (await Running()).DisposeAsync();
        string file = Path.Join(Data, "auth.json");
        switch (kind)
        {
            case "config": File.WriteAllText(Path.Join(Data, "config.toml"), "synthetic"); break;
            case "credential-link": File.CreateSymbolicLink(file, _selected); break;
            case "hard-link": Assert.Equal(0, HardLink(_selected, file)); break;
            case "public-account":
                File.WriteAllText(file, "synthetic");
                Mode(file, PrivateFile | UnixFileMode.OtherRead);
                break;
            case "fifo-account": Assert.Equal(0, MakePipe(file, 0x180)); break;
            case "plugin": File.WriteAllText(Path.Join(Data, "plugins", "foreign"), "synthetic"); break;
            case "linked-temporary":
                Directory.Delete(Path.Join(Data, "tmp"));
                Directory.CreateSymbolicLink(Path.Join(Data, "tmp"), _root.FullName);
                break;
            case "linked-generated": File.CreateSymbolicLink(Path.Join(Data, "state_5.sqlite"), _selected); break;
            case "other-root-file": File.WriteAllText(Path.Join(Owner, "unknown"), "synthetic"); break;
        }
        bool reached = false;
        await Assert.ThrowsAsync<IOException>(() => Open((_, _) =>
        {
            reached = true;
            return Task.FromResult(true);
        }).WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.False(reached);
    }

    [Theory]
    [InlineData("first-create")]
    [InlineData("profile")]
    [InlineData("state")]
    [InlineData("account")]
    [InlineData("marker")]
    [InlineData("unexpected")]
    public async Task WrongProfileOrAccountAtEndOfReviewIsRefused(string change)
    {
        string auth = Path.Join(Data, "auth.json");
        if (change != "first-create")
        {
            await (await Running()).DisposeAsync();
            File.WriteAllText(auth, "synthetic");
            Mode(auth, PrivateFile);
        }
        string? details = null;
        await Assert.ThrowsAsync<IOException>(() => Open((review, _) =>
        {
            details = review.Details;
            switch (change)
            {
                case "first-create": Private(Owner); break;
                case "profile":
                    Directory.Move(_profile, _profile + ".old");
                    Private(_profile);
                    break;
                case "state":
                    Directory.Move(Data, Data + ".old");
                    Private(Data);
                    break;
                case "account": File.AppendAllText(auth, "different"); break;
                case "marker":
                    string owner = Path.Join(Owner, "owner");
                    File.Copy(owner, owner + ".new");
                    File.Move(owner + ".new", owner, true);
                    break;
                case "unexpected": File.WriteAllText(Path.Join(Data, "config.toml"), "synthetic"); break;
            }
            return Task.FromResult(true);
        }));
        Assert.NotNull(details);
        Assert.DoesNotContain("synthetic", details);
    }
}
