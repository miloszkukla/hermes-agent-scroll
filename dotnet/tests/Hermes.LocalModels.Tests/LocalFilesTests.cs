using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Hermes.LocalModels.Tests;

public sealed class LocalFilesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateDirectory(Path.Join(
        OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(), $"hermes-local-files-{Guid.NewGuid():N}"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Model(string name = "weights.gguf")
    {
        var path = Path.Join(_root.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, GgufFixture.Model());
        return path;
    }

    private string Executable()
    {
        var extension = OperatingSystem.IsWindows() ? ".exe" : "";
        var source = Path.Join(AppContext.BaseDirectory, "Hermes.LocalModels.Fixture" + extension);
        var path = Path.Join(_root.FullName, "renamed server" + extension);
        File.Copy(source, path);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public void AppHostIsVerifiedWithoutStartingIt()
    {
        var path = Executable();
        var expected = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        using var file = LocalFiles.OpenExecutable(path, Token);
        Assert.Equal(expected, file.Sha256);
        Assert.Equal(path, file.Path);
        Assert.Equal(new FileInfo(path).Length, file.Length);
        Assert.Equal(File.GetLastWriteTimeUtc(path), file.LastWriteTimeUtc);
        file.Recheck(Token);
        file.Recheck(Token);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_root.FullName)));
    }

    [Fact]
    public void GgufReaderSeesFullLengthAndIndependentPositions()
    {
        var path = Model("nested/模型 with spaces.GGUF");
        using var file = LocalFiles.OpenModel(path, Token);
        Assert.Null(file.Sha256);
        using var first = file.OpenHeader();
        using var second = file.OpenHeader();
        Assert.True(first.CanRead);
        Assert.True(first.CanSeek);
        Assert.False(first.CanWrite);
        Assert.Equal((byte)'G', first.ReadByte());
        Assert.Equal(0, second.Position);
        second.Position = 3;
        var parsed = GgufReader.Read(second, path, Token);
        Assert.Equal("llama", parsed.Architecture);
        Assert.Equal(file.Length, parsed.FileBytes);
        Assert.Equal(3, second.Position);
        Assert.Equal(1, first.Position);
        Assert.Equal((byte)'F', second.ReadByte());
        Assert.Equal((byte)'G', first.ReadByte());
        Assert.Equal(first.Length, first.Seek(0, SeekOrigin.End));
        Assert.Equal(-1, first.ReadByte());
        Assert.Throws<NotSupportedException>(() => second.WriteByte(4));
        Assert.Throws<NotSupportedException>(() => second.SetLength(0));
        file.Recheck(Token);
    }

    [Fact]
    public void SparseMultiGigabyteInputNeverAllocatesOrExposesTheWeights()
    {
        const long size = 6L * 1024 * 1024 * 1024 + 123;
        var path = Model();
        using (var stream = File.OpenWrite(path))
        {
            if (OperatingSystem.IsWindows())
                Assert.True(DeviceIoControl(stream.SafeFileHandle, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero));
            stream.SetLength(size);
        }
        using var file = LocalFiles.OpenModel(path, Token);
        using var capped = file.OpenHeader();
        Assert.Equal(size, file.Length);
        Assert.Equal(size, capped.Length);
        Assert.Equal(64L * 1024 * 1024 - 1, capped.Seek(64L * 1024 * 1024 - 1, SeekOrigin.Begin));
        Assert.Equal(0, capped.ReadByte());
        Assert.Throws<InvalidDataException>(() => capped.ReadByte());
        Assert.Throws<InvalidDataException>(() => capped.Seek(0, SeekOrigin.End));
        Assert.Throws<InvalidDataException>(() => capped.Seek(long.MaxValue, SeekOrigin.Current));
        Assert.Throws<InvalidDataException>(() => capped.Seek(long.MinValue, SeekOrigin.Begin));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.OpenHeader(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.OpenHeader(64 * 1024 * 1024 + 1));
        using var small = file.OpenHeader(4);
        var bytes = new byte[8];
        Assert.Equal(4, small.Read(bytes, 2, 6));
        Assert.Equal("GGUF"u8.ToArray(), bytes[2..6]);
        Assert.Throws<InvalidDataException>(() => small.ReadByte());
        file.Recheck(Token);
    }

    [Fact]
    public void DisposalAndCancellationStopSubsequentReads()
    {
        var path = Model();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => LocalFiles.OpenModel(path, cancel.Token));
        Assert.Throws<OperationCanceledException>(() => LocalFiles.OpenExecutable(Executable(), cancel.Token));
        using var file = LocalFiles.OpenModel(path, Token);
        using var stream = file.OpenHeader();
        Assert.Throws<OperationCanceledException>(() => file.Recheck(cancel.Token));
        file.Dispose();
        Assert.False(stream.CanRead);
        Assert.Throws<ObjectDisposedException>(() => stream.ReadByte());
        Assert.Throws<ObjectDisposedException>(() => file.OpenHeader());
        Assert.Throws<ObjectDisposedException>(() => file.Recheck(Token));
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [DllImport("kernel32")]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputLength,
        IntPtr output, int outputLength, out int returned, IntPtr overlapped);

    public void Dispose() => _root.Delete(true);

    [Fact]
    public void PathValidationNeverProbesOrNormalizesParentTraversal()
    {
        var absent = Path.Join(_root.FullName, "not-installed", "A model.GGUF");
        Assert.Equal(absent, LocalFiles.ValidatePath(absent, false));
        Assert.False(File.Exists(absent));
        foreach (var path in new[]
        {
            "", "relative.gguf", @"\\host\share\remote.gguf", "//host/share/remote.gguf", @"\\?\C:\tools\a.gguf",
            Path.Join(_root.FullName, "fake.bin"), Path.Join(_root.FullName, "a", "..", "b.gguf"),
            Path.Join(_root.FullName, ".", "b.gguf"), Path.Join(_root.FullName, "a\u202eb.gguf"),
            Path.Join(_root.FullName, "a\nb.gguf")
        })
            Assert.Throws<ArgumentException>(() => LocalFiles.OpenModel(path, Token));
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(absent, Token));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux.exe")]
    [InlineData("COM1.gguf")]
    [InlineData("lpt².bin")]
    [InlineData("conout$.gguf")]
    [InlineData("clock$.exe")]
    [InlineData("test:stream.gguf")]
    [InlineData("test.")]
    [InlineData("test ")]
    public void WindowsDeviceAndStreamNamesAreRejected(string name)
    {
        Assert.True(LocalFiles.InvalidWindowsName(name));
        Assert.False(LocalFiles.InvalidWindowsName("computer name.gguf"));
    }

    [Fact]
    public void MissingEmptyAndWrongTypeFilesFailBeforeParsing()
    {
        var path = Path.Join(_root.FullName, "empty.gguf");
        File.WriteAllBytes(path, []);
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(path, Token));
        var directory = Directory.CreateDirectory(Path.Join(_root.FullName, "folder.gguf"));
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(directory.FullName, Token));
        var fake = Executable();
        File.WriteAllBytes(fake, new byte[128]);
        Assert.Throws<InvalidDataException>(() => LocalFiles.OpenExecutable(fake, Token));
        File.WriteAllText(fake, "#!/bin/sh\nexit 0\n");
        Assert.Throws<InvalidDataException>(() => LocalFiles.OpenExecutable(fake, Token));
    }

    [Fact]
    public void UnixChecksExecuteAndWritePermissionsBeforeHashing()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Executable();
        foreach (var flags in new[] { UnixFileMode.UserRead, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupWrite,
            UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.OtherWrite })
        {
            File.SetUnixFileMode(path, flags);
            Assert.Throws<UnauthorizedAccessException>(() => LocalFiles.OpenExecutable(path, Token));
        }
    }

    [Fact]
    public void LinksToOrdinaryFilesAreNeverAccepted()
    {
        var model = Model();
        var server = Executable();
        var extension = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var (original, name) in new[] { (model, "alias.gguf"), (server, "alias" + extension) })
        {
            var alias = Path.Join(_root.FullName, name);
            if (OperatingSystem.IsWindows()) Assert.True(CreateHardLink(alias, original, IntPtr.Zero));
            else Assert.Equal(0, MakeHardLink(original, alias));
        }
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(model, Token));
        Assert.Throws<IOException>(() => LocalFiles.OpenExecutable(server, Token));
    }

    [Fact]
    public void FilesAndDirectoryAncestorsCannotBeSymbolicLinks()
    {
        var model = Model("source/model.gguf");
        var server = Executable();
        var link = Path.Join(_root.FullName, "alias.gguf");
        var binary = Path.Join(_root.FullName, OperatingSystem.IsWindows() ? "alias.exe" : "alias");
        var directory = Path.Join(_root.FullName, "alias-folder");
        try
        {
            File.CreateSymbolicLink(link, model);
            File.CreateSymbolicLink(binary, server);
            Directory.CreateSymbolicLink(directory, Path.GetDirectoryName(model)!);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(link, Token));
        Assert.Throws<IOException>(() => LocalFiles.OpenExecutable(binary, Token));
        Assert.Throws<IOException>(() => LocalFiles.OpenModel(Path.Join(directory, "model.gguf"), Token));
    }

    [Fact]
    public async Task UnixDevicesAndFifosDoNotBlockFileInspection()
    {
        if (OperatingSystem.IsWindows()) return;
        var fifo = Path.Join(_root.FullName, "input.gguf");
        Assert.Equal(0, MakeFifo(fifo, 0x1C0));
        await Task.Run(() =>
        {
            Assert.Throws<IOException>(() => LocalFiles.OpenExecutable("/dev/null", Token));
            Assert.Throws<IOException>(() => LocalFiles.OpenModel(fifo, Token));
            Assert.Throws<IOException>(() => LocalFiles.OpenExecutable(fifo, Token));
        }, Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeHardLink(string original, string link);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo(string path, uint mode);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string alias, string original, IntPtr security);

    [Fact]
    public void SameSizeAndTimestampAtIdenticalPathCannotReplaceAnApprovedFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Model("original/model.gguf");
        var old = Path.Join(_root.FullName, "moved");
        using var file = LocalFiles.OpenModel(path, Token);
        // Renaming the parent leaves the original descriptor and file metadata unchanged.
        Directory.Move(Path.GetDirectoryName(path)!, old);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Join(old, "model.gguf"), path);
        File.SetLastWriteTimeUtc(path, file.LastWriteTimeUtc);
        Assert.Equal(file.Length, new FileInfo(path).Length);
        Assert.Equal(file.LastWriteTimeUtc, File.GetLastWriteTimeUtc(path));
        Assert.Throws<IOException>(() => file.Recheck(Token));
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!);
        Directory.CreateSymbolicLink(Path.GetDirectoryName(path)!, old);
        Assert.Throws<IOException>(() => file.Recheck(Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangesInPlaceAreDetectedEvenIfTheModificationTimeIsRestored(bool executable)
    {
        var path = executable ? Executable() : Model();
        var originalTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, originalTime);
        using var file = executable ? LocalFiles.OpenExecutable(path, Token) : LocalFiles.OpenModel(path, Token);
        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<IOException>(() => File.OpenWrite(path));
            Assert.ThrowsAny<IOException>(() => File.Delete(path));
            file.Recheck(Token);
            return;
        }
        await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            stream.Position = file.Length - 1;
            var value = stream.ReadByte();
            stream.Position = file.Length - 1;
            stream.WriteByte((byte)(value ^ 0x7F));
        }
        File.SetLastWriteTimeUtc(path, originalTime);
        Assert.Equal(file.Length, new FileInfo(path).Length);
        Assert.Equal(file.LastWriteTimeUtc, File.GetLastWriteTimeUtc(path));
        Assert.Throws<IOException>(() => file.Recheck(Token));
    }

    [Fact]
    public void MissingFileOrChangedUnixPermissionsCancelLaunch()
    {
        if (OperatingSystem.IsWindows()) return;
        using var executable = LocalFiles.OpenExecutable(Executable(), Token);
        File.SetUnixFileMode(executable.Path, UnixFileMode.UserRead);
        Assert.Throws<IOException>(() => executable.Recheck(Token));
        using var model = LocalFiles.OpenModel(Model(), Token);
        File.Delete(model.Path);
        Assert.Throws<IOException>(() => model.Recheck(Token));
    }

    [Theory]
    [InlineData(Architecture.X64, 0x10000, 0x20000)]
    [InlineData(Architecture.Arm64, 0x4000, 0x8000)]
    public void LinuxOpenFlagsRespectTheTargetPlatform(Architecture architecture, int directory, int noFollow)
    {
        Assert.Equal((directory, noFollow), LocalFiles.LinuxFlags(architecture));
    }

    [Fact]
    public void ExecutableHeadersRejectLibrariesAndTruncatedFiles()
    {
        byte[] elf = new byte[64];
        "\u007fELF"u8.CopyTo(elf);
        elf[4] = 2;
        elf[5] = elf[6] = 1;
        elf[16] = 3;
        elf[18] = 183;
        elf[24] = 1;
        Assert.True(LocalFiles.ElfHeader(elf));
        Assert.False(LocalFiles.ElfHeader(elf.AsSpan(0, 60)));
        elf[24] = 0;
        Assert.False(LocalFiles.ElfHeader(elf));

        byte[] pe = new byte[24];
        "PE\0\0"u8.CopyTo(pe);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(4), 0x8664);
        pe[22] = 2;
        Assert.True(LocalFiles.PeHeader(pe));
        Assert.False(LocalFiles.PeHeader(pe.AsSpan(0, 22)));
        pe[23] = 0x20;
        Assert.False(LocalFiles.PeHeader(pe));

        byte[] mach = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(mach, 0xFEEDFACF);
        BinaryPrimitives.WriteUInt32LittleEndian(mach.AsSpan(4), 0x0100000C);
        mach[12] = 2;
        Assert.True(LocalFiles.MachHeader(mach));
        Assert.False(LocalFiles.MachHeader(mach.AsSpan(0, 31)));
        mach[12] = 6;
        Assert.False(LocalFiles.MachHeader(mach));
    }
}
