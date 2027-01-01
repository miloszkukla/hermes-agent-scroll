using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Hermes.Tools.Tests;

// Linked into other test projects so CLI and desktop checks need neither Git nor a user repository.
public static class WorktreeFixture
{
    public static string Create(string workspace, string path = "report.md", string body = "Status\n",
        string mode = "100644", bool sha256 = false)
    {
        if (!Path.IsPathFullyQualified(workspace) || Path.IsPathRooted(path) ||
            path.Contains('\\') || path.Contains(':') || path.Split('/').Any(s => s is "" or "." or ".." or ".git"))
            throw new ArgumentException("Use an isolated fixture and a relative test path.");
        string git = Path.Join(workspace, ".git");
        if (Directory.Exists(git) || File.Exists(git)) throw new IOException("Fixture already initialized.");
        Directory.CreateDirectory(Path.Join(git, "refs", "heads"));
        File.WriteAllText(Path.Join(git, "config"), "[core]\n\tbare = false\n\tfilemode = true\n" +
            (sha256 ? "\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = sha256\n" : ""));
        string blob = WriteObject(workspace, "blob", Encoding.UTF8.GetBytes(body), sha256);
        string tree = blob;
        foreach (var component in path.Split('/').Reverse())
        {
            string type = tree == blob ? mode : "40000";
            byte[] named = Encoding.UTF8.GetBytes($"{type} {component}\0");
            tree = WriteObject(workspace, "tree", [.. named, .. Convert.FromHexString(tree)], sha256);
        }
        const string author = "Fixture <fixture@example.test> 1672531200 +0000";
        string commit = WriteObject(workspace, "commit",
            Encoding.UTF8.GetBytes($"tree {tree}\nauthor {author}\ncommitter {author}\n\nFixture\n"), sha256);
        File.WriteAllText(Path.Join(git, "refs", "heads", "main"), commit + "\n");
        File.WriteAllText(Path.Join(git, "HEAD"), "ref: refs/heads/main\n");

        byte[] name = Encoding.UTF8.GetBytes(path), hash = Convert.FromHexString(blob);
        int flags = 12 + 40 + hash.Length;
        byte[] index = new byte[12 + ((42 + hash.Length + name.Length + 8) & ~7)];
        "DIRC"u8.CopyTo(index);
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32BigEndian(index.AsSpan(36), Convert.ToInt32(mode, 8));
        hash.CopyTo(index, 52);
        BinaryPrimitives.WriteUInt16BigEndian(index.AsSpan(flags), checked((ushort)name.Length));
        name.CopyTo(index, flags + 2);
        File.WriteAllBytes(Path.Join(git, "index"), [.. index, .. Hash(index, sha256)]);
        string working = Path.Join(workspace, path);
        Directory.CreateDirectory(Path.GetDirectoryName(working)!);
        File.WriteAllText(working, body);
        if (!OperatingSystem.IsWindows() && mode == "100755")
            File.SetUnixFileMode(working, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return commit;
    }

    private static byte[] Hash(byte[] bytes, bool sha256) => sha256 ? SHA256.HashData(bytes) : SHA1.HashData(bytes);

    internal static string WriteObject(string workspace, string kind, byte[] payload, bool sha256)
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes($"{kind} {payload.Length}\0"), .. payload];
        string id = Convert.ToHexStringLower(Hash(bytes, sha256));
        var folder = Directory.CreateDirectory(Path.Join(workspace, ".git", "objects", id[..2]));
        using var file = File.Create(Path.Join(folder.FullName, id[2..]));
        using var stream = new ZLibStream(file, CompressionLevel.Fastest);
        stream.Write(bytes);
        return id;
    }

    // Register the default report.md fixture as a second, detached checkout.
    public static void Register(string workspace, string sibling, bool relative = false)
    {
        string git = Path.Join(workspace, ".git");
        string admin = Path.Join(git, "worktrees", "sample");
        if (!Path.IsPathFullyQualified(sibling) || Directory.Exists(admin) || Directory.Exists(sibling))
            throw new ArgumentException("Use a new sibling path in the disposable fixture.");
        Directory.CreateDirectory(admin);
        Directory.CreateDirectory(sibling);
        string pointer = Path.Join(sibling, ".git");
        File.WriteAllText(pointer, "gitdir: " + (relative ? Path.GetRelativePath(sibling, admin) : admin) + "\n");
        File.WriteAllText(Path.Join(admin, "gitdir"), (relative ? Path.GetRelativePath(admin, pointer) : pointer) + "\n");
        File.WriteAllText(Path.Join(admin, "commondir"), "../..\n");
        File.Copy(Path.Join(git, "refs", "heads", "main"), Path.Join(admin, "HEAD"));
        File.Copy(Path.Join(git, "index"), Path.Join(admin, "index"));
        File.Copy(Path.Join(workspace, "report.md"), Path.Join(sibling, "report.md"));
    }
}
