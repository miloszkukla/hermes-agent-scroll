using System.Text.Json;
using Hermes.Application;
using Hermes.Tools;

namespace Hermes.Cli.Tests;

public sealed partial class TerminalCuratorTests
{
    private static string Policy(CliFixture f) => Path.Combine(f.Profile.Home, "curator", "policy.json");
    private static string Usage(CliFixture f) => Path.Combine(f.Profile.Home, "skills", ".usage.json");

    private static string Seed(CliFixture f)
    {
        string directory = Directory.CreateDirectory(Path.Combine(f.Profile.Home, "skills", "reports", "digest")).FullName;
        string path = Path.Combine(directory, "SKILL.md");
        File.WriteAllText(path, SkillCatalog.Template("digest", "Project report", "Keep this guide private."));
        Directory.CreateDirectory(Path.Combine(directory, "references"));
        File.WriteAllText(Path.Combine(directory, "references", "notes.md"), "Keep these notes private.");
        File.WriteAllText(Usage(f), """
            {"digest":{"created_by":"agent","source":"profile","state":"active","created_at":"2024-01-01T00:00:00Z","last_activity_at":"2024-01-01T00:00:00Z","use_count":0}}
            """);
        return path;
    }

    [Fact]
    public async Task BothReviewSpellingsAreDeterministicAndNeverWriteAnything()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        string before = File.ReadAllText(Usage(f));
        var status = await f.Ok("curator");
        Assert.Contains("Skill curator", status.Out);
        Assert.Contains("1 eligible to archive", status.Out);
        var run = await f.Ok("curator", "run");
        Assert.Contains("reports/digest", run.Out);
        Assert.Contains("Archive", run.Out);
        Assert.Contains("No skills were changed.", run.Out);
        Assert.Equal(run.Out, (await f.Ok("curator", "run", "--dry-run")).Out);
        Assert.Equal(run.Out, (await f.Ok("curator", "dry-run")).Out);
        var report = await f.Ok("curator", "status", "--json");
        var skill = Assert.Single(report.Json.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "digest");
        Assert.True(skill.GetProperty("canArchive").GetBoolean());
        Assert.Equal("Archive", skill.GetProperty("recommendation").GetString());
        var archives = await f.Ok("curator", "list-archived", "--format", "json");
        Assert.Empty(archives.Json.GetProperty("archives").EnumerateArray());
        Assert.False(archives.Json.TryGetProperty("skills", out _));
        var other = await f.Ok("curator", "run", "--profile", "other");
        Assert.DoesNotContain("reports/digest", other.Out);
        var slash = await f.RunWith("/curator\n/curator run --dry-run\n/curator dry-run\n/curator list-archived\n/quit\n",
            true, "chat", "--yes");
        Assert.True(slash.Code == 0, slash.Error);
        Assert.Equal(2, slash.Out.Split("reports/digest").Length - 1);
        Assert.DoesNotContain("Allow once?", slash.Error);
        Assert.DoesNotContain("private.", run.Out + report.Out + slash.Out + slash.Error);
        Assert.True(File.Exists(guide));
        Assert.False(File.Exists(Policy(f)));
        Assert.Equal(before, File.ReadAllText(Usage(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task EveryPauseAndPinChangeRequiresItsOwnDecision()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        string before = File.ReadAllText(guide);
        var decline = await f.RunWith("n\n", true, "curator", "pin", "digest", "--yes");
        Assert.NotEqual(0, decline.Code);
        Assert.Contains("curator_pin", decline.Error);
        Assert.Contains("Curator change declined.", decline.Error);
        Assert.False(File.Exists(Policy(f)));
        var pause = await f.RunWith("yes\n", true, "curator", "pause", "--yes");
        Assert.True(pause.Code == 0, pause.Error);
        Assert.Contains("curator_pause", pause.Error);
        var chat = await f.RunWith("/curator resume\nn\n/curator resume\ny\n/curator pin reports/digest\ny\n/curator run\n/quit\n",
            true, "chat", "--yes");
        Assert.True(chat.Code == 0, chat.Error);
        Assert.Equal(3, chat.Error.Split("Allow once?").Length - 1);
        Assert.Contains("Curator change declined.", chat.Error);
        Assert.Contains("1 pinned", chat.Out);
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        Assert.False(host.Curator.Inspect(f.Token).Paused);
        var pinned = Assert.Single(host.Curator.Inspect(f.Token).Skills, s => s.Name == "digest");
        Assert.True(pinned.Pinned);
        Assert.False(pinned.CanArchive);
        var blocked = await f.RunWith("yes\n", true, "curator", "archive", "digest", "--yes");
        Assert.NotEqual(0, blocked.Code);
        Assert.DoesNotContain("Allow once?", blocked.Error);
        var unpin = await f.RunWith("yes\n", true, "curator", "unpin", "digest");
        Assert.True(unpin.Code == 0, unpin.Error);
        Assert.Contains("curator_unpin", unpin.Error);
        Assert.False(Assert.Single(host.Curator.Inspect(f.Token).Skills, s => s.Name == "digest").Pinned);
        Assert.Equal(before, File.ReadAllText(guide));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task MovesPreserveResourcesAndRequireTheCompleteArchiveId()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        string before = File.ReadAllText(guide);
        var command = await f.RunWith("/curator archive reports/digest\ny\n/curator list-archived\n/quit\n", true, "chat", "--yes");
        Assert.True(command.Code == 0, command.Error);
        Assert.Contains("curator_archive", command.Error);
        Assert.Contains("SKILL.md", command.Error);
        Assert.Contains("notes.md", command.Error);
        Assert.DoesNotContain("private.", command.Error);
        Assert.False(File.Exists(guide));
        using var host = new AgentHost(f.Profile, f.CreateProvider);
        var archived = Assert.Single(host.Curator.Inspect(f.Token).Archives);
        Assert.Contains(archived.Id, command.Out);
        Assert.True(archived.CanRestore, archived.Blocker);
        var partial = await f.RunWith("y\n", true, "curator", "restore", archived.Id[..^1]);
        Assert.NotEqual(0, partial.Code);
        Assert.DoesNotContain("Allow once?", partial.Error);
        var decline = await f.RunWith("\n", true, "curator", "restore", archived.Id, "--yes");
        Assert.NotEqual(0, decline.Code);
        Assert.Contains("curator_restore", decline.Error);
        Assert.False(File.Exists(guide));
        var restore = await f.RunWith("yes\n", true, "curator", "restore", archived.Id, "--yes");
        Assert.True(restore.Code == 0, restore.Error);
        Assert.Contains("curator_restore", restore.Error);
        Assert.Contains("notes.md", restore.Error);
        Assert.Equal(before, File.ReadAllText(guide));
        Assert.Equal("Keep these notes private.", File.ReadAllText(Path.Combine(Path.GetDirectoryName(guide)!, "references", "notes.md")));
        Assert.Empty(host.Curator.Inspect(f.Token).Archives);
        Assert.False(Assert.Single(host.Curator.Inspect(f.Token).Skills, s => s.Name == "digest").CanArchive);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task UnsupportedPackageFilesStopReviewWithoutPartialResults()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(guide)!, "other.md"), "Private unrecognized content.");
        var report = await f.Ok("curator", "run", "--json");
        Assert.False(report.Json.GetProperty("complete").GetBoolean());
        Assert.NotEmpty(report.Json.GetProperty("issues").EnumerateArray());
        var run = await f.RunWith("/curator run\n/curator archive digest\n/quit\n", true, "chat", "--yes");
        Assert.Contains("Incomplete inspection.", run.Out);
        Assert.DoesNotContain("Private unrecognized content.", run.Out + run.Error + report.Out);
        Assert.DoesNotContain("Allow once?", run.Error);
        Assert.True(File.Exists(guide));
        Assert.False(File.Exists(Policy(f)));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RecoveryConfirmsTheReceiptWithoutRepeatingACompletedMove()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        var archive = await f.RunWith("yes\n", true, "curator", "archive", "digest");
        Assert.True(archive.Code == 0, archive.Error);

        // Simulate interruption after the atomic rename and before recording its completion.
        string complete = File.ReadAllText(Policy(f));
        using var state = JsonDocument.Parse(complete);
        var receipt = state.RootElement.GetProperty("receipts")[0];
        string item = receipt.GetRawText();
        string when = receipt.GetProperty("archived_at").GetRawText();
        string pending = complete.Replace("[" + item + "]", "[]")
            .Replace("\"pending\":null", $"\"pending\":{{\"item\":{item},\"restore\":false,\"at\":{when}}}");
        File.WriteAllText(Policy(f), pending);

        var status = await f.Ok("curator", "status", "--json");
        Assert.True(status.Json.GetProperty("canRecover").GetBoolean(), status.Out);
        var decline = await f.RunWith("/curator recover\nn\n/quit\n", true, "chat", "--yes");
        Assert.Contains("curator_recover", decline.Error);
        Assert.Equal(pending, File.ReadAllText(Policy(f)));
        var recovery = await f.RunWith("yes\n", true, "curator", "recover");
        Assert.True(recovery.Code == 0, recovery.Error);
        Assert.Contains("Record the completed move", recovery.Error);
        Assert.Equal(complete, File.ReadAllText(Policy(f)));
        Assert.False(File.Exists(guide));
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task RecoveryCannotInventAPendingMoveOrRepairUnreadableState()
    {
        using var f = new CliFixture();
        string guide = Seed(f);
        foreach (bool damaged in new[] { false, true })
        {
            if (damaged)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Policy(f))!);
                File.WriteAllText(Policy(f), "invalid private content");
            }
            var run = await f.RunWith("y\n", true, "curator", "recover", "--yes");
            Assert.NotEqual(0, run.Code);
            Assert.DoesNotContain("Allow once?", run.Error);
            Assert.DoesNotContain("invalid private content", run.Error);
            Assert.True(File.Exists(guide));
        }
        Assert.Equal("invalid private content", File.ReadAllText(Policy(f)));
        Assert.Empty(f.Requests);
    }
}
