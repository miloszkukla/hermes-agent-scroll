using System.Security.Cryptography;
using System.Text;

namespace Hermes.Tools;

internal sealed partial class WorkspaceFiles
{
    // Do not retain file text. Each page belongs to exactly one path, chat and byte version.
    private const int MaxTrackedFiles = 1000;
    private const int MaxPageRanges = 256;
    private readonly OrderedDictionary<string, Receipt> _receipts = new(StringComparer.Ordinal);
    private readonly OrderedDictionary<string, byte> _displayHashes = new(StringComparer.Ordinal);

    private sealed class Receipt(string hash, bool complete)
    {
        private readonly List<(int Start, int End)> _pages = [];
        internal string Hash { get; } = hash;
        internal bool Complete { get; private set; } = complete;

        internal void Include(int start, int end, int total)
        {
            if (Complete || end < start && total != 0) return;
            int at = 0;
            while (at < _pages.Count && _pages[at].End < start - 1) at++;
            while (at < _pages.Count && _pages[at].Start <= end + 1)
            {
                start = Math.Min(start, _pages[at].Start);
                end = Math.Max(end, _pages[at].End);
                _pages.RemoveAt(at);
            }
            if (start == 1 && end == total)
            {
                Complete = true;
                _pages.Clear();
                return;
            }
            if (_pages.Count == MaxPageRanges)
            {
                _pages.Clear();
                at = 0;
            }
            _pages.Insert(at, (start, end));
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string DisplayHash(string text) => Digest(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n").TrimEnd('\n')));

    private void ReadPage(string path, byte[] data, string display, bool eligible, int start, int end, int total)
    {
        var hash = Digest(data);
        var displayHash = end > start ? DisplayHash(display) : null;
        lock (CommitLock)
        {
            EnsureOpen();
            if (displayHash != null && _displayHashes.TryAdd(displayHash, 0) && _displayHashes.Count > MaxTrackedFiles)
                _displayHashes.RemoveAt(0);
            if (_receipts.TryGetValue(path, out var previous) && previous.Hash != hash)
                _receipts.Remove(path);
            if (!eligible || start > Math.Max(total, 1)) return;
            if (!_receipts.TryGetValue(path, out var receipt))
                Remember(path, receipt = new(hash, false));
            receipt.Include(start, end, total);
        }
    }

    // Call while holding CommitLock. Eviction can only require a fresh read, never confer access.
    private void Remember(string path, Receipt receipt)
    {
        _receipts.Remove(path);
        if (_receipts.Count == MaxTrackedFiles) _receipts.RemoveAt(0);
        _receipts.Add(path, receipt);
    }

    private bool CurrentRead(string path, string hash) =>
        _receipts.TryGetValue(path, out var receipt) && receipt.Complete && receipt.Hash == hash;

    private string? PatchWarning(IEnumerable<(string Path, string? Hash)> versions)
    {
        int count = 0;
        var names = new List<string>();
        foreach (var (path, hash) in versions)
        {
            lock (CommitLock)
                if (!_receipts.TryGetValue(path, out var prior) || prior.Hash == hash) continue;
            count++;
            if (names.Count < 3 && scope.Relative(path) is { Length: <= 160 } name)
                names.Add(name);
        }
        if (count == 0) return null;
        var files = count == names.Count ? string.Join(", ", names) : count == 1 ? "One patch target" : $"{count} patch targets";
        var verb = count == 1 ? "was" : "were";
        return $"{files} {verb} modified since last read. This patch uses the current files. Read them again before a whole-file replacement.";
    }

    private bool CopiedDisplay(string? original, string candidate)
    {
        if (candidate.Trim() == "File unchanged since last read. The content from the earlier read_file result " +
            "in this conversation is still current — refer to that instead of re-reading.") return true;
        if (!candidate.Contains('|') || !candidate.Contains('\n')) return false;
        var hash = DisplayHash(candidate);
        lock (CommitLock)
            if (_displayHashes.ContainsKey(hash)) return true;

        // A numbered table is valid file content. For an edited page, match the gutter against
        // the actual source too. A new numbered file is never rejected on its shape alone.
        if (original == null) return false;
        using var proposed = new StringReader(candidate);
        using var actual = new StringReader(original);
        int last = 0, count = 0, numbered = 0, lineNumber = 0;
        var matches = false;
        while (proposed.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            count++;
            var split = line.IndexOf('|');
            if (split < 1 || !int.TryParse(line.AsSpan(0, split), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var number) || number < 1) continue;
            if (last != 0 && number != last + 1) return false;
            numbered++;
            last = number;
            if (matches || line.Length == split + 1) continue;
            while (lineNumber < number && actual.ReadLine() is { } source)
                if (++lineNumber == number && line.AsSpan(split + 1).SequenceEqual(source)) matches = true;
        }
        return matches && numbered >= 2 && numbered * 5 >= count * 3;
    }

    private void ValidateCandidate(string path, string? original, string changed, CancellationToken token)
    {
        WorkspaceCandidate.CheckTarget(path, original);
        if (CopiedDisplay(original, changed))
            throw new InvalidDataException("This looks like copied read_file output. Remove the line-number prefixes before saving.");
        try { WorkspaceCandidate.CheckSyntax(path, original, changed, token); }
        catch (InvalidDataException ex)
        {
            lock (CommitLock) _receipts.Remove(path);
            throw new InvalidDataException($"{scope.Relative(path)}: {ex.Message} Read the current file again before replacing it.");
        }
    }
}
