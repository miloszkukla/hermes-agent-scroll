using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.LocalModels;

namespace Hermes.Application.Tests;

public sealed partial class HubMetadataTests
{
    private const string Repo = "example/Tiny-Text-GGUF";
    private const string Private = "publisher-controlled-private-message";
    private const long GiB = 1L << 30;
    private static readonly string Commit = new('b', 40);
    private static readonly LocalHardware Machine = new("test", 4, 8 * GiB, 8 * GiB, "fixture");

    private static byte[] Data(JsonNode node) => JsonSerializer.SerializeToUtf8Bytes(node);

    private static JsonObject Hit(string name = Repo) => new()
    {
        ["id"] = name, ["modelId"] = name, ["private"] = false, ["downloads"] = 2L, ["likes"] = 1,
        ["description"] = Private
    };

    private static JsonObject File(string name = "tiny.gguf", long size = 1024, char hash = 'a') => new()
    {
        ["rfilename"] = name, ["size"] = size, ["blobId"] = new string('d', 40),
        ["lfs"] = new JsonObject { ["size"] = size, ["sha256"] = new string(hash, 64), ["pointerSize"] = 135 }
    };

    private static JsonObject RepoData(params JsonObject[] items) => new()
    {
        ["id"] = Repo, ["modelId"] = Repo, ["private"] = false, ["gated"] = false, ["disabled"] = false,
        ["sha"] = Commit, ["siblings"] = new JsonArray(items), ["cardData"] = new JsonObject { ["description"] = Private }
    };

    private static HubRepository Inspect(JsonObject root, LocalHardware? machine = null) =>
        HubMetadata.Inspect(Repo, Data(root), machine ?? Machine);

    private static void Refused(Action action)
    {
        var ex = Assert.Throws<InvalidDataException>(action);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(Private, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Search_preserves_order_only_for_safe_public_rows_and_projects_no_raw_metadata()
    {
        var first = Hit();
        first["downloads"] = long.MaxValue;
        var second = Hit("demo/text");
        second.Remove("modelId");
        second["gated"] = false;
        second["disabled"] = false;
        second["likes"] = 0;
        var list = new JsonArray(first);
        foreach (var (key, value) in new (string, JsonNode?)[]
        {
            ("private", true), ("private", "false"), ("gated", "manual"), ("gated", true),
            ("disabled", true), ("modelId", "some/alias"), ("likes", -1), ("likes", "2"),
            ("downloads", null), ("downloads", 1.5), ("downloads", ulong.MaxValue)
        })
        {
            var bad = Hit("ineligible/repo");
            bad[key] = value;
            list.Add(bad);
        }
        var missing = Hit("unknown/visibility");
        missing.Remove("private");
        list.Add(missing);
        list.Add(second);
        var hits = HubMetadata.Search(Data(list));
        Assert.Equal([new HubHit(Repo, long.MaxValue, 1), new HubHit("demo/text", 2, 0)], hits);
        Assert.Throws<NotSupportedException>(() => ((IList<HubHit>)hits).Clear());
        Assert.DoesNotContain(Private, JsonSerializer.Serialize(hits));
    }

    [Theory]
    [InlineData("-option/name")]
    [InlineData("owner/--switch")]
    [InlineData("owner/name/subfolder")]
    [InlineData("owner/../target")]
    [InlineData("owner/hidden\u202e")]
    [InlineData("owner/\u001b[31m")]
    [InlineData("owner/hf_notacredential")]
    [InlineData("owner/sk-fake")]
    [InlineData("owner/${HOME}")]
    [InlineData("https://example.test/owner/name")]
    [InlineData("owner/name?token")]
    public void Unsafe_identifiers_cannot_enter_either_projection(string name)
    {
        Assert.Empty(HubMetadata.Search(Data(new JsonArray(Hit(name)))));
        var repo = RepoData(File());
        repo["id"] = name;
        repo["modelId"] = name;
        Refused(() => HubMetadata.Inspect(name, Data(repo), Machine));
    }

    [Fact]
    public void A_search_page_has_at_most_twenty_distinct_rows()
    {
        var rows = new JsonArray(Enumerable.Range(0, 20).Select(i => Hit($"example/m{i}")).ToArray());
        Assert.Equal(20, HubMetadata.Search(Data(rows)).Count);
        rows.Add(Hit("example/m20"));
        Refused(() => HubMetadata.Search(Data(rows)));
        Refused(() => HubMetadata.Search(Data(new JsonArray(Hit(), Hit(Repo.ToLowerInvariant())))));
        Refused(() => HubMetadata.Search(Data(new JsonObject { ["error"] = Private })));
        Refused(() => HubMetadata.Search(Data(new JsonArray("malformed"))));
    }

    [Theory]
    [InlineData("private")]
    [InlineData("gated")]
    [InlineData("disabled")]
    [InlineData("id")]
    [InlineData("sha")]
    [InlineData("siblings")]
    public void Repository_requires_explicit_public_enabled_ungated_identity_commit_and_members(string key)
    {
        var repo = RepoData(File());
        repo.Remove(key);
        Refused(() => Inspect(repo));
        repo[key] = true;
        Refused(() => Inspect(repo));
        repo[key] = "false";
        Refused(() => Inspect(repo));
    }

    [Fact]
    public void An_error_or_incomplete_page_cannot_be_combined_with_an_apparently_valid_result()
    {
        foreach (var key in new[] { "error", "truncated", "partial", "siblingsTruncated", "nextPageToken" })
        {
            var root = RepoData(File());
            root[key] = key is "error" or "nextPageToken" ? JsonValue.Create(Private) : JsonValue.Create(true);
            Refused(() => Inspect(root));
        }
        var ambiguous = RepoData(File());
        ambiguous["Private"] = true;
        Refused(() => Inspect(ambiguous));
        var file = File();
        file["Size"] = 1023;
        Refused(() => Inspect(RepoData(file)));
        var hit = Hit();
        hit["Gated"] = "manual";
        Refused(() => HubMetadata.Search(Data(new JsonArray(hit))));
    }

    [Fact]
    public void A_commit_must_be_full_lowercase_and_the_repository_name_must_match_exactly()
    {
        var repo = RepoData(File());
        repo.Remove("modelId");
        Assert.Equal(Commit, Inspect(repo).Commit);
        Refused(() => HubMetadata.Inspect(Repo.ToUpperInvariant(), Data(repo), Machine));
        repo["modelId"] = "other/repo";
        Refused(() => Inspect(repo));
        repo["modelId"] = Repo;
        foreach (var value in new[] { Commit[..8], Commit.ToUpperInvariant(), Commit + "\n", new string('a', 64), new string('g', 40) })
        {
            repo["sha"] = value;
            Refused(() => Inspect(repo));
        }
    }

    [Fact]
    public void Only_unambiguous_lfs_sizes_and_full_sha256_are_accepted()
    {
        foreach (Action<JsonObject> tamper in new Action<JsonObject>[]
        {
            file => file.Remove("rfilename"), file => file.Remove("size"), file => file.Remove("lfs"),
            file => file["size"] = "1024", file => file["size"] = 1024.5, file => file["size"] = ulong.MaxValue,
            file => file["lfs"] = "unknown", file => file["lfs"]!["size"] = 1023,
            file => file["lfs"]!.AsObject().Remove("size"), file => file["lfs"]!.AsObject().Remove("sha256"),
            file => file["lfs"]!["sha256"] = new string('a', 40), file => file["lfs"]!["sha256"] = new string('Q', 64),
            file => file["lfs"]!["sha256"] = new string('A', 64), file => file["lfs"]!["oid"] = new string('e', 64)
        })
        {
            var file = File();
            tamper(file);
            Refused(() => Inspect(RepoData(file)));
        }
        foreach (long bytes in new long[] { -1, 0, (1L << 40) + 1, long.MaxValue })
            Refused(() => Inspect(RepoData(File(size: bytes))));
        Assert.Equal(1L << 40, Assert.Single(Inspect(RepoData(File(size: 1L << 40))).Builds).Bytes);
    }

    [Theory]
    [InlineData("../bad.gguf")]
    [InlineData("a../b.gguf")]
    [InlineData("bad//x.gguf")]
    [InlineData("a/b/c/d/e/f/g/h/x.gguf")]
    [InlineData("a/./x.gguf")]
    [InlineData("a/%2e%2e/x.gguf")]
    [InlineData("folder\\escape.gguf")]
    [InlineData("https://untrusted.invalid/a.gguf")]
    [InlineData("dir/--flag.gguf")]
    [InlineData("folder/${variable}.gguf")]
    [InlineData("folder/hf_fake.gguf")]
    [InlineData("a/sk-fake.gguf")]
    [InlineData("invisible\u202d.gguf")]
    [InlineData("a/\nID.gguf")]
    public void Malformed_display_and_network_paths_are_never_returned(string name) =>
        Refused(() => Inspect(RepoData(File(name))));

    [Fact]
    public void Bounded_input_checks_also_apply_to_ignored_metadata_and_error_documents()
    {
        var largest = Encoding.UTF8.GetBytes("[]" + new string(' ', 4 * 1024 * 1024 - 2));
        Assert.Empty(HubMetadata.Search(largest));
        Refused(() => HubMetadata.Search([.. largest, 32]));
        Refused(() => HubMetadata.Search([]));
        Refused(() => HubMetadata.Search([.. "[{\"description\":\""u8, 0xff, .. "\"}]"u8]));
        foreach (string text in new[]
        {
            """[{"id":"one/model","id":"one/model"}]""",
            """[{"description":{"a":"publisher-controlled-private-message","\u0061":1}}]""",
            """[{"description":"\uD800"}]""", """[] []""", """[null]""",
            """{"error":"publisher-controlled-private-message"}""",
            new string('[', 60) + new string(']', 60)
        })
        {
            var data = Encoding.UTF8.GetBytes(text);
            Refused(() => HubMetadata.Search(data));
            Refused(() => HubMetadata.Inspect(Repo, data, Machine));
        }
        var repo = RepoData(File());
        repo["metadata"] = new JsonArray(Enumerable.Range(0, 262144).Select(_ => (JsonNode?)null).ToArray());
        Refused(() => Inspect(repo));
    }
}
