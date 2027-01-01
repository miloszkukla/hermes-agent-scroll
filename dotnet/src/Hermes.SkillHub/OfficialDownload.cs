using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Tools;
using YamlDotNet.RepresentationModel;

namespace Hermes.SkillHub;

public sealed partial class OfficialSkillHub
{
    private const string ApiRoot = "https://api.github.com/repos/" + Repository;
    private static readonly Regex Segment = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private sealed record Blob(string Path, string Hash, int Size);

    private async Task<ReadOnlyMemory<byte>> GetBytesAsync(string url, int maximum, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK ||
            response.RequestMessage?.RequestUri is { } final && final != request.RequestUri)
            throw new HttpRequestException($"The official source returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("A response exceeds the skills download limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var result = new MemoryStream();
        var chunk = new byte[16_384];
        while (true)
        {
            var n = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (n == 0) break;
            if (result.Length + n > maximum)
                throw new InvalidDataException("A response exceeds the skills download limit.");
            result.Write(chunk, 0, n);
        }
        token.ThrowIfCancellationRequested();
        return result.GetBuffer().AsMemory(0, checked((int)result.Length));
    }

    private static bool GitId(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigitLower);

    private async Task<string> RevisionAsync(CancellationToken token)
    {
        var response = await GetBytesAsync(ApiRoot + "/git/ref/heads/main", 32_768, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(response, Strict);
        var root = doc.RootElement;
        if (Field(root, "ref") != "refs/heads/main" || !root.TryGetProperty("object", out var obj) ||
            Field(obj, "type") != "commit" || Field(obj, "sha") is not { } sha || !GitId(sha))
            throw new InvalidDataException("The official repository did not report a valid main revision.");
        return sha;
    }

    private async Task<List<Blob>> ManifestAsync(string root, string revision, CancellationToken token)
    {
        var files = new List<Blob>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        var total = 0;
        var directories = 0;
        while (queue.TryDequeue(out var directory))
        {
            if (++directories > 32)
                throw new InvalidDataException("The selected skill has too many folders.");
            var response = await GetBytesAsync($"{ApiRoot}/contents/{directory}?ref={revision}", 512 * 1_024, token)
                .ConfigureAwait(false);
            using var doc = JsonDocument.Parse(response, Strict);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The selected skill is not a directory.");
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (Field(item, "name") is not { } name || !Segment.IsMatch(name) || name.EndsWith('.') ||
                    Field(item, "path") is not { } path || path != directory + "/" + name ||
                    item.TryGetProperty("target", out _) || item.TryGetProperty("submodule_git_url", out _) ||
                    !paths.Add(path) || paths.Count > 160 || path.Length > 512 || path.Count(c => c == '/') > 13)
                    throw new InvalidDataException("The skill contains an unsafe, conflicting or unsupported path.");

                if (Field(item, "type") == "dir")
                {
                    queue.Enqueue(path);
                    continue;
                }

                if (Field(item, "type") != "file" || Field(item, "sha") is not { } sha || !GitId(sha) ||
                    !item.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                    !size.TryGetInt32(out var length) || length is < 0 or > 262_144 ||
                    (total += length) > 4_194_304 || files.Count >= 128)
                    throw new InvalidDataException("Skills Hub accepts up to 128 regular files, 256 KiB each and 4 MiB total.");
                files.Add(new(path[(root.Length + 1)..], sha, length));
            }
        }
        if (files.Count(file => file.Path == "SKILL.md") != 1)
            throw new InvalidDataException("The official package needs a SKILL.md at its root.");
        return files.OrderByDescending(file => file.Path == "SKILL.md").ToList();
    }

    private static string BlobId(ReadOnlySpan<byte> bytes)
    {
        // Git's existing object identity includes the object kind, size and NUL separator.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {bytes.Length}\0")));
        hash.AppendData(bytes);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void CheckPointer(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\ufeff').ReplaceLineEndings("\n");
        var end = text.IndexOf("\n---\n", StringComparison.Ordinal);
        if (end is < 4 or > 16_384 || !text.StartsWith("---\n", StringComparison.Ordinal))
            throw new InvalidDataException("The selected skill needs a valid, bounded SKILL.md header.");
        YamlMappingNode header;
        try
        {
            header = SkillCatalog.ParseHeader(text[4..end]);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("The selected skill has an invalid SKILL.md header.", ex);
        }
        if (header.Children.TryGetValue("metadata", out var meta) && meta is YamlMappingNode metadata &&
            metadata.Children.TryGetValue("hermes", out var value) && value is YamlMappingNode hermes &&
            hermes.Children.TryGetValue("upstream", out var upstream) && upstream is YamlMappingNode)
            throw new InvalidDataException(External);
    }

    private async Task<(string Revision, VerifiedPackage Package)> DownloadAsync(HubSkill skill, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var deadline = timeout.Token;
        try
        {
            var revision = await RevisionAsync(deadline).ConfigureAwait(false);
            var folder = PathFor(skill.Identifier);
            var manifest = await ManifestAsync(folder, revision, deadline).ConfigureAwait(false);
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var file in manifest)
                {
                    var url = $"https://raw.githubusercontent.com/{Repository}/{revision}/{folder}/{file.Path}";
                    var bytes = await GetBytesAsync(url, file.Size, deadline).ConfigureAwait(false);
                    if (bytes.Length != file.Size || BlobId(bytes.Span) != file.Hash)
                        throw new InvalidDataException("A file did not match the reviewed Git revision.");
                    if (file.Path == "SKILL.md")
                        CheckPointer(bytes.Span);
                    hashes.Add(file.Path, VerifiedPackage.Hash(bytes.Span));
                    var item = zip.CreateEntry($"{skill.Name}/{file.Path}", CompressionLevel.NoCompression);
                    item.ExternalAttributes = unchecked((int)0x81800000); // Always regular, non-executable 0600.
                    using var output = item.Open();
                    output.Write(bytes.Span);
                }
            }
            deadline.ThrowIfCancellationRequested();
            return (revision, new VerifiedPackage(skill, memory.ToArray(), hashes));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The official skill preview timed out.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException(ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                ? "GitHub refused the skill request. Check the public API rate limit."
                : "Unable to download the official skill. Check the connection or refresh the catalog.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The official source returned malformed metadata.");
        }
    }
}
