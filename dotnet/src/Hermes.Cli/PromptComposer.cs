using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Hermes.Tools;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Cli;

internal sealed class PromptComposer
{
    private const string Header = "#! Save and exit to review one message. Clear the file to cancel.\n" +
        "#! Lines starting with #! are removed. Write UTF-8, up to 64 KiB.\n\n";
    private const string Name = "prompt.md";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal Func<string, string?> Variable { get; init; } = Environment.GetEnvironmentVariable;
    internal Func<ProcessStartInfo, CancellationToken, Task<int>> Run { get; init; } = EditorCommand.RunAsync;

    internal async Task<string?> EditAsync(string seed, Func<string, CancellationToken, Task<bool>> review,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (seed.Length > AgentsFile.MaxBytes || Utf8.GetByteCount(Header + seed) > AgentsFile.MaxBytes)
            throw new ArgumentException("The initial text and editor header must fit in 64 KiB.");
        string folder = Directory.CreateTempSubdirectory("hermes-prompt-").FullName;
        string path = Path.Combine(folder, Name);
        var parent = FileAccessPolicy.Stamp(folder, directory: true);
        using var root = OperatingSystem.IsWindows()
            ? FileAccessPolicy.PreventInstructionsFolderMove(folder, parent)
            : FileAccessPolicy.HoldPlanFolder(folder, parent);
        try
        {
            CheckFolder();
            var start = EditorCommand.StartInfo(Variable, path);
            // Keep the original open so neither the folder nor the file identity can be recycled.
            // Many Unix editors save by renaming a new regular file over the original.
            using var initial = WriteSeed(path, seed);
            CheckFolder();
            if (await Run(start, token) != 0)
                throw new InvalidOperationException("The editor exited unsuccessfully. Nothing sent.");
            token.ThrowIfCancellationRequested();
            CheckFolder();
            var stamp = FileAccessPolicy.Stamp(path);
            if (OperatingSystem.IsWindows()) FileAccessPolicy.CheckPlanHandle(initial, stamp);
            using var pin = FileAccessPolicy.PinInstructions(path, stamp);
            byte[] snapshot = Read();
            string prompt = Decode(snapshot);
            if (prompt.Length == 0 || !await review(prompt, token)) return null;
            token.ThrowIfCancellationRequested();
            if (!snapshot.AsSpan().SequenceEqual(Read()))
                throw new InvalidOperationException("The editor file changed during review. Nothing sent.");
            return prompt;

            byte[] Read()
            {
                CheckFolder();
                CheckPrivate(pin);
                var content = FileAccessPolicy.ReadInstructions(path, pin, stamp);
                CheckFolder();
                return content;
            }
        }
        finally
        {
            // Remove only this entry. Do not follow a moved folder or sweep editor backup files.
            try
            {
                if (OperatingSystem.IsWindows()) File.Delete(path);
                else UnlinkAt(root, Name, 0);
                if (FileAccessPolicy.Stamp(folder, directory: true) == parent)
                {
                    root.Dispose();
                    Directory.Delete(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        void CheckFolder()
        {
            FileAccessPolicy.CheckPlanHandle(root, FileAccessPolicy.Stamp(folder, directory: true), directory: true);
            CheckPrivate(root);
        }
    }

    private static SafeFileHandle WriteSeed(string path, string seed)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(Utf8.GetBytes(Header + seed));
        stream.Flush();
        var stamp = FileAccessPolicy.Stamp(path);
        FileAccessPolicy.CheckPlanHandle(stream.SafeFileHandle, stamp);
        return FileAccessPolicy.PinInstructions(path, stamp);
    }

    private static void CheckPrivate(SafeFileHandle pin)
    {
        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if (!OperatingSystem.IsWindows() &&
            (!FileAccessPolicy.OwnedByUser(pin) || (File.GetUnixFileMode(pin) & others) != 0))
            throw new IOException("The editor file or its directory is no longer private.");
    }

    private static string Decode(byte[] snapshot)
    {
        string text = Utf8.GetString(snapshot);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        text = text.Replace("\r\n", "\n");
        if (text.EnumerateRunes().Any(rune => Rune.IsControl(rune) && rune.Value is not ('\t' or '\n') ||
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            throw new InvalidOperationException("Remove hidden control characters from the prompt. Nothing sent.");
        return string.Join('\n', text.Split('\n').Where(line => !line.StartsWith("#!", StringComparison.Ordinal))).Trim();
    }

    [DllImport("libc", EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(SafeFileHandle directory, string name, int flags);
}
