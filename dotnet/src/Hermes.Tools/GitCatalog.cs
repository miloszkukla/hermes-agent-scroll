using System.Buffers.Binary;
using System.Text;
using static Hermes.Tools.GitSource;

namespace Hermes.Tools;

internal sealed record GitEntry(string Mode, string Id)
{
    internal bool Regular => Mode is "100644" or "100755";
}

internal sealed partial class GitCatalog
{
    private readonly GitSource _data;
    private readonly GitObjects _objects;
    private readonly string? _head;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private int _treeEntries;
    private bool _worktreeConfig;
    private int Width => _data.HashBytes;
    internal bool IgnoreCase { get; private set; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    internal bool FileMode { get; private set; } = !OperatingSystem.IsWindows();
    internal bool ExternalExcludes { get; private set; }
    internal bool Filters { get; private set; }
    internal string? BranchReference { get; private set; }
    internal string? HeadId => _head;

    internal GitCatalog(GitSource data)
    {
        _data = data;
        _objects = new(data);
        if (data.Exists("commondir") || data.Exists("objects/info/alternates") ||
            data.Exists("objects/info/http-alternates") || data.Exists("reftable"))
            throw new InvalidOperationException("Nested common directories, external object stores and reftable references are unsupported.");
        if (!data.Exists("objects") || !data.Exists("refs") || !data.Exists("HEAD"))
            throw new InvalidOperationException("The selected folder does not contain a complete local Git repository.");
        Configure("config");
        if (_worktreeConfig && data.Linked)
            Configure("config.worktree");
        Filters |= data.Exists("info/attributes");
        _head = Head();
        if (_head != null)
            Require(_head.Length == Width * 2 && _head.All(char.IsAsciiHexDigitLower));
    }

    private bool Observe(string path) => _data.Observe(path);

    private void Configure(string path)
    {
        if (!Observe(path))
            return;
        var section = "";
        foreach (var raw in Utf8.GetString(_data.Read(path, 512 * 1024)).Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line[0] is ';' or '#')
                continue;
            if (line[0] == '[')
            {
                var end = line.IndexOf(']');
                Require(end > 1);
                section = line[1..end].Trim().Split([' ', '\t', '.'], 2)[0].ToLowerInvariant();
                if (line[(end + 1)..].Trim() is { Length: > 0 } tail && tail[0] is not ';' and not '#')
                    ExternalExcludes = true;
                if (section is "include" or "includeif")
                    ExternalExcludes = true;
                if (section == "filter")
                    Filters = true;
                continue;
            }
            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            var key = section + "." + parts[0].ToLowerInvariant();
            var value = parts.Length == 1 ? "true" : parts[1].Split([';', '#'], 2)[0].Trim().Trim('"').ToLowerInvariant();
            bool Enabled() => value switch
            {
                "true" or "1" or "yes" or "on" => true,
                "" or "false" or "0" or "no" or "off" => false,
                _ => throw new InvalidDataException()
            };
            switch (key)
            {
                case "extensions.objectformat":
                    Require(path == "config");
                    _data.HashBytes = value switch { "sha1" => 20, "sha256" => 32, _ => throw new InvalidDataException() };
                    break;
                case "core.ignorecase": IgnoreCase = Enabled(); break;
                case "core.filemode": FileMode = Enabled() && !OperatingSystem.IsWindows(); break;
                case "core.autocrlf": Filters |= value != "false"; break;
                case "core.attributesfile": Filters = true; break;
                case "core.excludesfile": ExternalExcludes = true; break;
                case "extensions.worktreeconfig":
                    Require(path == "config");
                    _worktreeConfig = Enabled();
                    ExternalExcludes |= !_data.Linked;
                    break;
                case "core.worktree": case "core.bare" when Enabled():
                    throw new InvalidOperationException("Only a local repository with an ordinary working tree can be inspected.");
            }
        }
    }

    private string? Head()
    {
        Observe("HEAD");
        var head = Utf8.GetString(_data.Read("HEAD", 4096)).TrimEnd('\r', '\n');
        if (!head.StartsWith("ref: ", StringComparison.Ordinal))
            return head;
        var name = head[5..];
        BranchReference = name;
        Require(name.StartsWith("refs/heads/", StringComparison.Ordinal) && !name.Contains("..", StringComparison.Ordinal) &&
                !name.Contains('\\') && !name.Contains(':') && !name.Any(FileAccessPolicy.UnsafeControl) &&
                name.Split('/').All(p => p.Length is > 0 and <= 255 && !p.StartsWith('.')));
        if (Observe(name))
            return Utf8.GetString(_data.Read(name, 4096)).TrimEnd('\r', '\n');
        if (!Observe("packed-refs"))
            return null;
        foreach (var line in Utf8.GetString(_data.Read("packed-refs", 4 * 1024 * 1024)).Split('\n'))
        {
            if (line.Length == 0 || line[0] is '^' or '#')
                continue;
            Require(line.Length > Width * 2 && line[Width * 2] == ' ');
            if (line[(Width * 2 + 1)..].TrimEnd('\r') == name)
                return line[..(Width * 2)];
        }
        return null;
    }

    internal byte[] Blob(GitEntry entry)
    {
        var body = _objects.Read(entry.Id, "blob");
        Require(body.Length <= BlobLimit);
        return body;
    }

    internal Dictionary<string, GitEntry> Committed(Func<string, bool> descend)
    {
        var result = new Dictionary<string, GitEntry>(StringComparer.Ordinal);
        if (_head == null)
            return result;
        var commit = _objects.Read(_head, "commit");
        Require(commit.Length >= 6 + Width * 2 && commit.AsSpan().StartsWith("tree "u8) && commit[5 + Width * 2] == '\n');
        Tree(Encoding.ASCII.GetString(commit, 5, Width * 2), "", 0, descend, result);
        return result;
    }

    private void Tree(string id, string prefix, int depth, Func<string, bool> descend, Dictionary<string, GitEntry> result)
    {
        Require(depth <= 64 && prefix.Length <= 4096);
        var bytes = _objects.Read(id, "tree").AsSpan();
        while (bytes.Length != 0)
        {
            _data.Token.ThrowIfCancellationRequested();
            Require(++_treeEntries <= EntryLimit);
            var space = bytes.IndexOf((byte)' ');
            var end = bytes.IndexOf((byte)0);
            Require(space is 5 or 6 && end > space + 1 && end <= bytes.Length - Width - 1);
            var mode = Encoding.ASCII.GetString(bytes[..space]);
            var name = Utf8.GetString(bytes[(space + 1)..end]);
            Require(name is not ("." or "..") && !name.Contains('/') && name.Length <= 4096 - prefix.Length);
            _data.Charge((prefix.Length + name.Length) * 2);
            var path = prefix + name;
            var hash = Convert.ToHexStringLower(bytes.Slice(end + 1, Width));
            if (mode == "40000")
            {
                if (descend(path))
                    Tree(hash, path + "/", depth + 1, descend, result);
            }
            else
                Require(result.TryAdd(path, new(mode, hash)));
            bytes = bytes[(end + 1 + Width)..];
        }
    }

    internal Dictionary<string, GitEntry> Index()
    {
        var result = new Dictionary<string, GitEntry>(StringComparer.Ordinal);
        if (!Observe("index"))
        {
            Require(_head == null);
            return result;
        }
        var data = _data.Read("index", 16 * 1024 * 1024);
        _data.VerifyChecksum(data);
        var end = data.Length - Width;
        Require(data.AsSpan().StartsWith("DIRC"u8));
        var version = Number(data, 4);
        var count = Number(data, 8);
        Require(version is 2 or 3 or 4 && count is >= 0 and <= EntryLimit);
        var at = 12;
        byte[] previous = [];
        for (var n = 0; n < count; ++n)
        {
            _data.Token.ThrowIfCancellationRequested();
            var start = at;
            Require(at <= end - 42 - Width);
            var mode = Convert.ToString(Number(data, at + 24), 8);
            var hash = Convert.ToHexStringLower(data.AsSpan(at + 40, Width));
            var flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 40 + Width));
            at += 42 + Width;
            if ((flags & 0x3000) != 0)
                throw new InvalidOperationException("Resolve the unmerged index before inspecting changes.");
            if ((flags & 0x4000) != 0)
            {
                Require(version != 2 && at <= end - 2);
                var extended = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
                at += 2;
                if (extended != 0)
                    throw new InvalidOperationException("Sparse and intent-to-add index entries are unsupported.");
            }
            var prefix = 0;
            if (version == 4)
            {
                var remove = Distance(() => at < end ? data[at++] : throw new InvalidDataException());
                Require(remove <= previous.Length);
                prefix = previous.Length - (int)remove;
            }
            var length = data.AsSpan(at, end - at).IndexOf((byte)0);
            if (length == 0 && prefix == 0)
                throw new InvalidOperationException("A pathless entry, as used in a split index, is unsupported.");
            Require(length >= 0 && length + prefix <= 4096 && (flags & 4095) == Math.Min(length + prefix, 4095));
            _data.Charge((prefix + length) * 2);
            var name = new byte[prefix + length];
            previous.AsSpan(0, prefix).CopyTo(name);
            data.AsSpan(at, length).CopyTo(name.AsSpan(prefix));
            var path = Utf8.GetString(name);
            Require(result.TryAdd(path, new(mode, hash)));
            previous = name;
            at += length + 1;
            if (version < 4)
                at = start + ((at - start + 7) & ~7);
            Require(at <= end);
        }
        while (at < end)
        {
            Require(at <= end - 8);
            if (data[at] is < (byte)'A' or > (byte)'Z')
                throw new InvalidOperationException("This index has a required unsupported extension, such as a split index.");
            var length = Number(data, at + 4);
            Require(length >= 0 && length <= end - at - 8);
            at += 8 + length;
        }
        return result;
    }
}
