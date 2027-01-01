using System.Collections.Immutable;
using Hermes.Context;
using Hermes.LocalModels;

namespace Hermes.Application;

public sealed record HubHit(string Repository, long Downloads, long Likes);

public sealed record HubMember(string Path, long Bytes, string Sha256);

/// <summary>One immutable standalone model or a complete, ordered set of shards at a single revision.</summary>
public sealed class HubBuild
{
    internal HubBuild(string repository, string commit, string label, IEnumerable<HubMember> members, string fit)
    {
        Repository = repository;
        Commit = commit;
        Label = label;
        Members = members.ToImmutableList();
        Bytes = Members.Sum(member => member.Bytes);
        Fit = fit;
    }

    public string Repository { get; }
    public string Commit { get; }
    public string Label { get; }
    public IReadOnlyList<HubMember> Members { get; }
    public string FirstPath => Members[0].Path;
    public long Bytes { get; }
    public bool Split => Members.Count > 1;
    public string Fit { get; }
}

public sealed class HubRepository
{
    internal HubRepository(string repository, string commit, IEnumerable<HubBuild> builds)
    {
        Repository = repository;
        Commit = commit;
        Builds = builds.ToImmutableList();
    }

    public string Repository { get; }
    public string Commit { get; }
    public IReadOnlyList<HubBuild> Builds { get; }
}

internal interface IHubTransport
{
    Task<byte[]> SearchAsync(string query, Action authorize, CancellationToken token);
    Task<byte[]> InspectAsync(string repository, Action authorize, CancellationToken token);
    Task CopyAsync(HubBuild build, HubMember member, Stream output, Action authorize, Action<long> progress,
        CancellationToken token, Action? checkRequest = null);
}

internal static class HubNames
{
    internal static bool Query(string? text) => text is { Length: >= 2 and <= 80 } && text.Trim() == text &&
        char.IsAsciiLetterOrDigit(text[0]) && text.All(c => NameChar(c) || c == ' ') && Safe(text);

    internal static bool Repository(string? text) => text is { Length: <= 193 } &&
        text.Split('/') is [var owner, var name] && Part(owner, 96) && Part(name, 96) && Safe(text);

    internal static bool Path(string? text) => text is { Length: <= 384 } &&
        text.Split('/') is { Length: <= 8 } parts && parts.All(segment => Part(segment, 192)) && Safe(text);

    internal static bool Commit(string? text) => text is { Length: 40 } && text.All(char.IsAsciiHexDigitLower);
    internal static bool Digest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);

    internal static bool ModelPath(string? text)
    {
        if (text == null || !Path(text) || !text.EndsWith(".gguf", StringComparison.Ordinal)) return false;
        var leaf = text[(text.LastIndexOf('/') + 1)..];
        if (GgufReader.IsCompanionName(leaf) || leaf[..^5].Split('-', '_', '.').Any(token =>
            token.Equals("draft", StringComparison.OrdinalIgnoreCase) || token.Equals("dspark", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("mmproj", StringComparison.OrdinalIgnoreCase) || token.Equals("mtp", StringComparison.OrdinalIgnoreCase))) return false;
        if (!HubMetadata.LooksSplit(leaf)) return true;
        return leaf.Length > 20 && leaf.AsSpan(^20).StartsWith("-00001-of-", StringComparison.Ordinal) &&
            int.TryParse(leaf.AsSpan(^10..^5), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out int count) && count is >= 2 and <= GgufAssembly.MaxParts;
    }

    internal static string Manifest(HubBuild build) =>
        $"Repository   {build.Repository}\nCommit   {build.Commit}\n" + string.Join('\n', build.Members.Select(member =>
            FormattableString.Invariant($"{member.Path}   {member.Bytes} bytes   SHA-256   {member.Sha256}")));

    private static bool NameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';

    private static bool Part(string text, int limit) => text.Length > 0 && text.Length <= limit &&
        char.IsAsciiLetterOrDigit(text[0]) && text[^1] != '.' && !text.Contains("..", StringComparison.Ordinal) &&
        text.All(NameChar);

    private static bool Safe(string value) => !value.Contains("hf_", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("sk-", StringComparison.OrdinalIgnoreCase) && SecretRedactor.Redact(value) == value;
}
