using System.Text.Json;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("memory")]
    [InlineData("skills")]
    public async Task WriteInboxCancellationAfterClaimLeavesOnlyAnInspectableDismissal(string area)
    {
        var proposal = await StageInboxWrite(area);
        using var other = new AgentHost(_profile, _ => _provider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var directory = Directory.CreateDirectory(Path.Join(_profile.Home, "leases"));
        // Force a real asynchronous lock wait between the durable claim and the first file change.
        using (File.Open(Path.Join(directory.FullName, "library.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            var applying = _host.DecideWriteAsync(proposal, true, stop.Token);
            var active = other.ReviewWrite(area, proposal.Item.Id);
            stop.Cancel();
            Assert.Equal(WriteStatus.Interrupted, await applying);
            Assert.Equal(WriteStatus.Applying, active.Item.Status);
            Assert.False(active.CanApply);
            Assert.False(active.CanDiscard);
            Assert.Contains("CanaryLedger", active.Content);
        }
        var interrupted = other.ReviewWrite(area, proposal.Item.Id);
        Assert.Equal(WriteStatus.Interrupted, interrupted.Item.Status);
        Assert.False(interrupted.CanApply);
        Assert.True(interrupted.CanDiscard);
        Assert.Contains("CanaryLedger", interrupted.Content);
        Assert.Contains("already have changed", interrupted.Content);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.DecideWriteAsync(interrupted, true, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.DecideWriteAsync(proposal, true, Token));
        AssertInboxFilesAbsent();

        Assert.Equal(WriteStatus.Dismissed, await other.DecideWriteAsync(interrupted, false, Token));
        Assert.Empty(_host.PendingWrites(area));
        AssertInboxFilesAbsent();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteInboxResourceEditChecksTheReviewedOwningGuideEvenWhenItIsUnchangedInThePlan(bool changed)
    {
        const string reference = "references/notes.md";
        const string content = "Check CanaryLedger for the candidate.";
        var original = SkillCatalog.Template(InboxSkill, "Review releases.", "Inspect the candidate.");
        await _host.Library.Skills.SaveAsync(InboxSkill, original, cancellationToken: Token);
        ToolCall call = new("resource", "skill_manage", JsonSerializer.Serialize(new
        {
            action = "write_file", name = InboxSkill, file_path = reference, file_content = content
        }));
        var proposal = await StageInboxWrite("skills", call: call);
        Assert.Contains("Unchanged", proposal.Content);
        Assert.Contains("Inspect the candidate.", proposal.Content);
        Assert.Contains($"skills/{InboxSkill}/{reference}", proposal.Content);
        Assert.Contains(content, proposal.Content);
        string file = Path.Join(_profile.Home, "skills", InboxSkill, reference);
        Assert.False(File.Exists(file));

        if (changed)
        {
            var replacement = SkillCatalog.Template(InboxSkill, "Operator guide.", "Skip these checks.");
            await _host.Library.Skills.SaveAsync(InboxSkill, replacement, cancellationToken: Token);
            Assert.Equal(WriteStatus.Conflict, await _host.DecideWriteAsync(proposal, true, Token));
            Assert.Contains("Skip these checks.", _host.Library.Skills.Read(InboxSkill));
            Assert.False(File.Exists(file));
        }
        else
        {
            Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(proposal, true, Token));
            Assert.Contains("Inspect the candidate.", _host.Library.Skills.Read(InboxSkill));
            Assert.Equal(content, await File.ReadAllTextAsync(file, Token));
        }
        Assert.Empty(_host.PendingWrites("skills"));
    }

    [Theory]
    [InlineData("memory", "memories")]
    [InlineData("skills", "skills/release-checks")]
    public async Task WriteInboxIndependentProposalsCanShareANewParentDirectory(string area, string relative)
    {
        const string preference = "The user prefers stable builds.";
        static ToolCall CreateGuide(string name) =>
            new(name, "skill_manage", JsonSerializer.Serialize(new
            {
                action = "create", name, category = "release-checks",
                content = SkillCatalog.Template(name, InboxDescription, InboxBody)
            }));

        string id = _host.CreateChat().Id;
        var first = area == "memory" ? InboxCall(area) : CreateGuide("first-release-check");
        ToolCall second = area == "memory"
            ? new("profile", "memory", JsonSerializer.Serialize(new { action = "add", target = "user", content = preference }))
            : CreateGuide("second-release-check");
        var left = await StageInboxWrite(area, id, first);
        var receipt = await AskForInboxWrite(id, second, NoInboxApproval);
        Assert.False(receipt.IsError, receipt.Content);
        var sibling = Assert.Single(_host.PendingWrites(area), item => item.Id != left.Item.Id);
        var right = _host.ReviewWrite(area, sibling.Id);
        Assert.False(Directory.Exists(Path.Join(_profile.Home, relative)));

        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(left, true, Token));
        Assert.True(Directory.Exists(Path.Join(_profile.Home, relative)));
        Assert.Equal(WriteStatus.Applied, await _host.DecideWriteAsync(right, true, Token));
        Assert.Empty(_host.PendingWrites(area));
        if (area == "memory")
        {
            Assert.Equal(InboxNote, Assert.Single(_host.Library.Memory.Read("memory")));
            Assert.Equal(preference, Assert.Single(_host.Library.Memory.Read("user")));
        }
        else
        {
            Assert.Contains(InboxBody, _host.Library.Skills.Read("first-release-check"));
            Assert.Contains(InboxBody, _host.Library.Skills.Read("second-release-check"));
        }
    }

    [Fact]
    public async Task WriteInboxArchiveDoesNotMoveANewUnreviewedFileToTrash()
    {
        var original = SkillCatalog.Template(InboxSkill, InboxDescription, InboxBody);
        await _host.Library.Skills.SaveAsync(InboxSkill, original, cancellationToken: Token);
        var folder = Directory.CreateDirectory(Path.Join(_profile.Home, "skills", InboxSkill, "references"));
        string first = Path.Join(folder.FullName, "first.md");
        await File.WriteAllTextAsync(first, "Original checks.", Token);
        ToolCall call = new("archive", "skill_manage", JsonSerializer.Serialize(new { action = "delete", name = InboxSkill }));
        var proposal = await StageInboxWrite("skills", call: call);
        Assert.Contains("profile trash", proposal.Content);
        Assert.Contains("references/first.md", proposal.Content);
        Assert.Contains("Original checks.", proposal.Content);

        string second = Path.Join(folder.FullName, "second.md");
        await File.WriteAllTextAsync(second, "Unreviewed checks.", Token);
        Assert.Equal(WriteStatus.Conflict, await _host.DecideWriteAsync(proposal, true, Token));
        Assert.Contains(InboxDescription, _host.Library.Skills.Read(InboxSkill));
        Assert.Equal("Original checks.", await File.ReadAllTextAsync(first, Token));
        Assert.Equal("Unreviewed checks.", await File.ReadAllTextAsync(second, Token));
        Assert.Empty(_host.PendingWrites("skills"));
    }
}
