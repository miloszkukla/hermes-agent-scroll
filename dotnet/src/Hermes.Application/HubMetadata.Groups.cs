using System.Globalization;
using System.Text.RegularExpressions;
using Hermes.LocalModels;

namespace Hermes.Application;

internal static partial class HubMetadata
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;

    [GeneratedRegex(@"(?:^|[-_./])(?:mmproj|projector|dspark|mtp|mtphead|draft|drafthead|adapter|lora|imatrix)(?:[-_./]|$)", Options)]
    private static partial Regex Companion();

    [GeneratedRegex(@"(?:^|[-_.])(?:[0-9]+[-_.]?of(?:[-_.0-9]|$)|of[-_.]?[0-9]+|(?:part|shard)[-_.]?[0-9]+|[0-9]{5}$)", Options)]
    private static partial Regex SplitLike();

    internal static bool LooksSplit(string leaf) => SplitLike().IsMatch(leaf[..^5]);

    [GeneratedRegex(@"(?:IQ|Q)[0-9][_A-Z0-9]*|BF16|F16|F32", Options)]
    private static partial Regex Quant();

    private static (string Stem, int Number, int Count) Part(string path)
    {
        int start = path.LastIndexOf('/') + 1;
        string leaf = path[start..];
        const int suffix = 20; // -00001-of-00002.gguf
        if (leaf.Length > suffix && leaf[^suffix] == '-' && leaf.EndsWith(".gguf", StringComparison.Ordinal) &&
            leaf.AsSpan(^14..^10).SequenceEqual("-of-") &&
            int.TryParse(leaf.AsSpan(^19..^14), NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            int.TryParse(leaf.AsSpan(^10..^5), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
        {
            if (count is < 2 or > GgufAssembly.MaxParts || number < 1 || number > count ||
                SplitLike().IsMatch(leaf[..^suffix]) || !HubNames.Path(path[..^suffix])) throw Invalid();
            return (path[..^suffix], number, count);
        }

        // A malformed part must never become an independently downloadable model.
        if (LooksSplit(leaf)) throw Invalid();
        return (path[..^5], 1, 1);
    }

    private sealed class Family(string stem, int count)
    {
        private readonly HubMember?[] _members = new HubMember?[count];
        private long _bytes;

        internal void Add(string spelling, int number, int declared, HubMember member)
        {
            if (spelling != stem || declared != _members.Length || _members[number - 1] != null ||
                member.Bytes > GgufReader.MaxFileBytes - _bytes) throw Invalid();
            _members[number - 1] = member;
            _bytes += member.Bytes;
        }

        internal HubBuild Build(string repo, string commit, LocalHardware hardware)
        {
            string leaf = stem[(stem.LastIndexOf('/') + 1)..];
            var quant = Quant().Match(leaf);
            string label = quant.Success ? quant.Value.ToUpperInvariant() : leaf;
            if (!HubNames.Path(label)) throw Invalid();
            return new HubBuild(repo, commit, label, _members.Select(member => member ?? throw Invalid()),
                Estimate(_bytes, hardware));
        }
    }

    private static string Estimate(long bytes, LocalHardware hardware)
    {
        const long gib = 1L << 30;
        long estimate = bytes + 4 * gib;
        string warning = hardware.BudgetBytes switch
        {
            null => "budget unknown",
            long budget when estimate > budget => "exceeds budget",
            _ => "within budget, unverified"
        };
        return FormattableString.Invariant($"RAM estimate {estimate / (double)gib:F1} GiB, {warning}");
    }
}
