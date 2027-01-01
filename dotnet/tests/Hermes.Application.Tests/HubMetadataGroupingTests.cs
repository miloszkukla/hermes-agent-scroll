using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hermes.Application.Tests;

public sealed partial class HubMetadataTests
{
    [Fact]
    public void OfInTheNameDoesNotHideTheRepositoryOrChangePartOrdering()
    {
        var repo = Inspect(RepoData(File("Mixture-of-Experts-Q4.gguf"),
            File("Mixture-of-Experts-Q8-00001-of-00002.gguf"), File("Mixture-of-Experts-Q8-00002-of-00002.gguf")));
        Assert.Equal(2, repo.Builds.Count);
        Assert.True(repo.Builds[0].Split);
        Assert.Equal("Mixture-of-Experts-Q8-00001-of-00002.gguf", repo.Builds[0].FirstPath);
        Assert.False(repo.Builds[1].Split);
        Assert.Equal("Mixture-of-Experts-Q4.gguf", repo.Builds[1].FirstPath);
    }

    [Fact]
    public void Complete_sets_are_sorted_by_combined_size_and_parts_by_ordinal_at_one_commit()
    {
        const string prefix = "pack/demo-iq4_xs";
        var repo = RepoData(
            File(prefix + "-00002-of-00002.gguf", 700, 'd'),
            File("A/plain.gguf", 100), File("other/demo-iq4_xs.gguf", 200), File("B/plain.gguf", 100),
            File(prefix + "-00001-of-00002.gguf", 5, 'f'));
        var source = Data(repo);
        var result = HubMetadata.Inspect(Repo, source, Machine);
        Array.Clear(source);
        Assert.Equal(Repo, result.Repository);
        Assert.Equal(Commit, result.Commit);
        Assert.Equal([705L, 200L, 100L, 100L], result.Builds.Select(build => build.Bytes));
        Assert.Equal(["IQ4_XS", "IQ4_XS", "plain", "plain"], result.Builds.Select(build => build.Label));
        Assert.Equal(["A/plain.gguf", "B/plain.gguf"], result.Builds.Skip(2).Select(build => build.FirstPath));
        Assert.All(result.Builds, build =>
        {
            Assert.Equal(Repo, build.Repository);
            Assert.Equal(Commit, build.Commit);
            Assert.True(HubNames.ModelPath(build.FirstPath));
        });
        var split = result.Builds[0];
        Assert.True(split.Split);
        Assert.False(result.Builds[1].Split);
        Assert.Equal([new HubMember(prefix + "-00001-of-00002.gguf", 5, new string('f', 64)),
            new HubMember(prefix + "-00002-of-00002.gguf", 700, new string('d', 64))], split.Members);
        Assert.Throws<NotSupportedException>(() => ((IList<HubMember>)split.Members).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<HubBuild>)result.Builds).Clear());
        Assert.DoesNotContain(Private, JsonSerializer.Serialize(result));
    }

    [Fact]
    public void Projectors_draft_heads_and_sidecars_stay_out_of_the_model_picker()
    {
        var ignored = new[]
        {
            ".gitattributes", "README.md", "tiny.gguf_file", "imatrix.gguf", "model-MTP-Q4_K.gguf",
            "model-MTPhead.gguf", "MMproj-a.gguf", "tiny.DRAFT.gguf", "dspark.gguf",
            "vision-projector-Q8.gguf", "draft/model.gguf", "adapter.gguf", "other/LoRA-q5.gguf"
        };
        var root = RepoData(ignored.Select(name => new JsonObject { ["rfilename"] = name }).ToArray());
        Assert.Empty(Inspect(root).Builds);
        root["siblings"]!.AsArray().Add(File("Drafting-new-BF16.gguf"));
        Assert.Equal("BF16", Assert.Single(Inspect(root).Builds).Label);
    }

    [Theory]
    [InlineData("m-00001-of-00002.gguf")]
    [InlineData("m-00002-of-00002.gguf")]
    [InlineData("m-00000-of-00001.gguf")]
    [InlineData("m-00003-of-00002.gguf")]
    [InlineData("m-00001-of-00001.gguf")]
    [InlineData("m-00001-of-00033.gguf")]
    [InlineData("m-00001-of-foo.gguf")]
    [InlineData("m-1-of-2.gguf")]
    [InlineData("m-1-of-00002.gguf")]
    [InlineData("m-00001-of-2.gguf")]
    [InlineData("m-00001-of-00002-suffix.gguf")]
    [InlineData("m-00001-OF-00002.gguf")]
    [InlineData("m_00001_of_00002.gguf")]
    [InlineData("m.00001.of.00002.gguf")]
    [InlineData("m-part-1.gguf")]
    [InlineData("m-shard1.gguf")]
    [InlineData("m-00001.gguf")]
    public void Broken_part_is_never_promoted_to_a_standalone_model(string path) =>
        Refused(() => Inspect(RepoData(File("otherwise-valid.gguf"), File(path))));

    [Theory]
    [InlineData("m.gguf", "m.gguf")]
    [InlineData("m.gguf", "M.gguf")]
    [InlineData("m.gguf", "m.gguf/a.gguf")]
    [InlineData("m.gguf/a.gguf", "m.gguf")]
    [InlineData("Pack/a.gguf", "pack/b.gguf")]
    [InlineData("m.gguf", "m-00001-of-00002.gguf")]
    [InlineData("m-00001-of-00002.gguf", "m-00002-of-00003.gguf")]
    [InlineData("m-00001-of-00003.gguf", "m-00003-of-00003.gguf")]
    [InlineData("m-00001-of-00002.gguf", "M-00002-of-00002.gguf")]
    [InlineData("a/m-00001-of-00002.gguf", "A/m-00002-of-00002.gguf")]
    [InlineData("a/m-00001-of-00002.gguf", "b/m-00002-of-00002.gguf")]
    [InlineData("m-00001-of-00002.gguf", "m-00001-of-00002.gguf")]
    public void Missing_mixed_conflicting_or_duplicate_members_fail_the_repository(string first, string second) =>
        Refused(() => Inspect(RepoData(File(first), File(second))));

    [Fact]
    public void Maximum_shard_count_and_combined_size_are_hard_limits()
    {
        var files = Enumerable.Range(1, 32).Reverse().Select(i =>
            File(FormattableString.Invariant($"model-Q4_K_M-{i:D5}-of-00032.gguf"), 1L << 35)).ToArray();
        var result = Assert.Single(Inspect(RepoData(files)).Builds);
        Assert.Equal("Q4_K_M", result.Label);
        Assert.Equal(32, result.Members.Count);
        Assert.Equal(1L << 40, result.Bytes);
        Assert.Equal("model-Q4_K_M-00001-of-00032.gguf", result.FirstPath);
        Assert.Equal("model-Q4_K_M-00032-of-00032.gguf", result.Members[^1].Path);
        Refused(() => Inspect(RepoData(
            File("m-00001-of-00002.gguf", 1L << 40), File("m-00002-of-00002.gguf", 1))));
    }

    [Fact]
    public void Repository_limits_apply_before_filtering_siblings_and_after_grouping_parts()
    {
        var entries = Enumerable.Range(0, 3840).Select(i => new JsonObject { ["rfilename"] = $"note{i}.md" })
            .Concat(Enumerable.Range(0, 256).Select(i => File($"m{i}.gguf"))).ToArray();
        var root = RepoData(entries);
        Assert.Equal(256, Inspect(root).Builds.Count);
        root["siblings"]!.AsArray().Add(new JsonObject { ["rfilename"] = "extra.md" });
        Refused(() => Inspect(root));
        Refused(() => Inspect(RepoData(Enumerable.Range(0, 257).Select(i => File($"m{i}.gguf")).ToArray())));
    }

    [Fact]
    public void Four_gibibytes_of_overhead_apply_once_to_the_whole_model_and_never_guarantee_fit()
    {
        var root = RepoData(File("tiny-00001-of-00002.gguf", GiB),
            File("tiny-00002-of-00002.gguf", GiB), File("larger.gguf", 3 * GiB));
        var builds = Inspect(root).Builds;
        Assert.Equal("RAM estimate 7.0 GiB, exceeds budget", builds[0].Fit);
        Assert.Equal("RAM estimate 6.0 GiB, within budget, unverified", builds[1].Fit);
        Assert.Equal("RAM estimate 6.0 GiB, budget unknown",
            Inspect(root, Machine with { AvailableBytes = null }).Builds[1].Fit);
        Assert.Contains("exceeds budget", Inspect(root, Machine with { AvailableBytes = 0 }).Builds[1].Fit);
    }
}
