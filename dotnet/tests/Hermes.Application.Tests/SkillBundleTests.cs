using System.Text.Json;
using Hermes.Context;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private const string BundleName = "Release Pair";
    private const string BundleGuide = "release-read";
    private const string BundleInput = "/clear\nReview @file:notes.md literally.";

    private async Task<string> InstallBundleAsync(string body = "Guide says /quit and @file:notes.md.")
    {
        await _host.Library.Skills.SaveAsync(BundleGuide, SkillCatalog.Template(BundleGuide, "Read notes.", body),
            cancellationToken: Token);
        await _host.Library.Skills.SaveAsync("release-write", SkillCatalog.Template("release-write", "Write notes.",
            "Second guide."), cancellationToken: Token);
        var edit = _host.Bundles.ReviewSave(BundleName, [BundleGuide, "release-missing", "release-write"],
            "Fixture bundle", "Use both guides.");
        await _host.Bundles.ApplyAsync(edit, Token);
        return Path.Combine(_profile.Home, "skills", BundleGuide, "SKILL.md");
    }

    private int BundleUses(string name = BundleGuide)
    {
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(_profile.Home, "skills", ".usage.json")));
        return data.RootElement.GetProperty(name).GetProperty("use_count").GetInt32();
    }

    [Theory]
    [InlineData(true, AccessMode.Ask)]
    [InlineData(false, AccessMode.ReadOnly)]
    public async Task SkillBundleShowsAndSendsOneLiteralReviewedPrompt(bool existing, AccessMode access)
    {
        _host.Configure(_host.Settings with { Access = access });
        WriteReference("unrequested workspace contents");
        await InstallBundleAsync();
        var chat = existing ? _host.CreateChat(workspace: _workspace) : null;
        ApprovalRequest? seen = null;
        var review = await _host.ReviewBundleAsync(chat?.Id, "/RELEASE_PAIR", BundleInput, _workspace, "alternate",
            (request, _) =>
            {
                seen = request;
                if (!existing) Assert.Empty(_host.Store.List());
                if (chat != null) _host.Store.SaveDraft(chat.Id, "autosaved during consent");
                return Task.FromResult(true);
            }, Token);
        Assert.NotNull(review);
        Assert.NotNull(seen);
        Assert.Equal("skill_bundle", seen.ToolName);
        Assert.Contains("Model   alternate", seen.Details);
        Assert.Contains(_host.Settings.BaseUrl, seen.Details);
        Assert.Contains("Access   " + access, seen.Details);
        Assert.Contains("Missing   release-missing", seen.Details);
        Assert.Contains(_workspace, seen.Details);
        Assert.EndsWith(review.Message, seen.Details);
        Assert.StartsWith("Skill bundle · Release Pair" + AttachedContext.Marker, review.Message);
        Assert.Contains(BundleInput, review.Message);
        Assert.Contains("Use both guides.", review.Message);
        Assert.Contains("Guide says /quit and @file:notes.md.", review.Message);
        Assert.Contains("Second guide.", review.Message);
        Assert.DoesNotContain("unrequested workspace contents", review.Message);
        Assert.Empty(_routes);
        Assert.Equal(0, BundleUses());
        chat ??= _host.CreateChat(workspace: _workspace, model: "alternate");
        _host.RememberSession(chat.Id);
        _host.Store.SaveDraft(chat.Id, "unrelated draft");
        var callbacks = new TurnCallbacks { WorkspaceInput = review, OfferFallbacks = true };
        await _host.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token, modelOverride: "alternate");
        Assert.Equal("alternate", Assert.Single(_routes).Model);
        var payload = Assert.Single(_provider.Requests);
        Assert.Contains("skill_view", payload.Tools);
        Assert.Equal(review.Message, payload.Messages[^1].Content);
        Assert.Equal(review.Message, Assert.Single(_host.Store.Messages(chat.Id), m => m.Role == "user").Content);
        Assert.Equal("Skill bundle · Release Pair", _host.Store.Get(chat.Id)!.Title);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.SendAsync(chat.Id, review.Message, callbacks,
            cancellationToken: Token, modelOverride: "alternate"));
        Assert.Single(_provider.Requests);
        Assert.Equal(1, BundleUses());
        Assert.Equal(1, BundleUses("release-write"));
    }

    [Fact]
    public async Task SkillBundleDeclineAndCancellationBeforeCommitHaveNoSideEffects()
    {
        await InstallBundleAsync();
        Assert.Null(await _host.ReviewBundleAsync(null, BundleName, "", null, null, (_, _) => Task.FromResult(false), Token));
        Assert.Empty(_host.Store.List());
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ReviewBundleAsync(null, BundleName, "",
            null, null, (_, _) =>
            {
                lifetime.Cancel();
                return Task.FromResult(true);
            }, lifetime.Token));
        Assert.Empty(_host.Store.List());
        var chat = _host.CreateChat();
        var review = await _host.ReviewBundleAsync(chat.Id, BundleName, "", null, null, Allow, Token);
        Assert.NotNull(review);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.SendAsync(chat.Id, review.Message,
            new TurnCallbacks { WorkspaceInput = review }, cancellationToken: lifetime.Token));
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Empty(_provider.Requests);
        Assert.Equal(0, BundleUses());
    }

    [Theory]
    [InlineData("api")]
    [InlineData("unbound")]
    [InlineData("archived")]
    [InlineData("route")]
    [InlineData("chat-mode")]
    [InlineData("disabled")]
    [InlineData("disabled-saved")]
    [InlineData("pause")]
    [InlineData("queue")]
    public async Task SkillBundleRefusesIneligibleChatsBeforeShowingAnyGuide(string state)
    {
        await InstallBundleAsync();
        var chat = state is "api" or "unbound"
            ? _host.Store.Create(model: "local", apiManaged: state == "api")
            : _host.CreateChat();
        switch (state)
        {
            case "archived": _host.Store.Archive(chat.Id, true); break;
            case "route": _host.Configure(_host.Settings with { BaseUrl = "https://other.invalid/v1" }); break;
            case "chat-mode": _host.ConfigureTemporary(_host.Settings with { Access = AccessMode.Chat }); break;
            case "disabled": _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.Skills }); break;
            case "disabled-saved":
                _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Skills });
                _host.ConfigureTemporary(_host.Settings with { DisabledToolsets = Toolset.None });
                break;
            case "pause": _host.Pause.Engage(); break;
            case "queue": _host.Store.EnqueueInput(chat.Id, "held", []); break;
        }
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _host.ReviewBundleAsync(chat.Id, BundleName,
            BundleInput, null, null, (_, _) => throw new Xunit.Sdk.XunitException("Unexpected review"), Token));
        Assert.Equal(0, BundleUses());
        Assert.Empty(_routes);
    }

    [Theory]
    [InlineData("guide")]
    [InlineData("membership")]
    [InlineData("replacement")]
    [InlineData("workspace")]
    [InlineData("chat")]
    [InlineData("external-profile")]
    [InlineData("credential")]
    [InlineData("pause")]
    [InlineData("queue")]
    public async Task SkillBundleRevalidatesTheExactSourcesAndDestinationAfterConsent(string change)
    {
        var path = await InstallBundleAsync();
        var chat = _host.CreateChat(workspace: _workspace);
        var expected = change switch
        {
            "guide" or "membership" or "replacement" => typeof(IOException),
            "pause" => typeof(DispatchPausedException),
            _ => typeof(InvalidOperationException)
        };
        await Assert.ThrowsAsync(expected, () => _host.ReviewBundleAsync(chat.Id, BundleName,
            BundleInput, null, null, async (_, token) =>
            {
                switch (change)
                {
                    case "guide": File.AppendAllText(path, "\nNew instruction."); break;
                    case "membership":
                        await _host.Library.Skills.SaveAsync("release-missing",
                            SkillCatalog.Template("release-missing", "Changed membership.", "New."), cancellationToken: token);
                        break;
                    case "replacement": File.Move(path, path + ".old"); File.Copy(path + ".old", path); break;
                    case "workspace": Directory.Move(_workspace, _workspace + ".old"); Directory.CreateDirectory(_workspace); break;
                    case "chat": _host.Store.Append(chat.Id, new("user", "other operator")); break;
                    case "external-profile": _profile.Save(_host.Settings with { DisabledToolsets = Toolset.Skills }); break;
                    case "credential": _host.ConfigureTemporary(_host.Settings, "synthetic-new-secret"); break;
                    case "pause": _host.Pause.Engage(); break;
                    case "queue": _host.Store.EnqueueInput(chat.Id, "held", []); break;
                }
                return true;
            }, Token));
        Assert.Empty(_provider.Requests);
        if (change == "queue") Assert.Equal("held", Assert.Single(_host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Equal(0, BundleUses());
    }

    [Theory]
    [InlineData("chat")]
    [InlineData("preexisting")]
    [InlineData("model")]
    [InlineData("route")]
    [InlineData("permissions")]
    [InlineData("access")]
    [InlineData("text")]
    [InlineData("media")]
    [InlineData("unattended")]
    [InlineData("workspace-only")]
    [InlineData("source")]
    public async Task SkillBundleApprovalIsBoundToOnePrivateInteractiveSubmission(string change)
    {
        var path = await InstallBundleAsync();
        var chat = _host.CreateChat();
        var review = await _host.ReviewBundleAsync(change == "preexisting" ? null : chat.Id, BundleName, "",
            null, null, Allow, Token);
        Assert.NotNull(review);
        if (change == "chat") chat = _host.CreateChat();
        if (change == "route") _host.Configure(_host.Settings with { BaseUrl = "https://other.invalid/v1" });
        if (change == "permissions") _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Skills });
        if (change == "source") File.AppendAllText(path, "\nExtra instruction.");
        var expected = change == "source" ? typeof(IOException) : typeof(InvalidOperationException);
        await Assert.ThrowsAsync(expected, () => _host.SendAsync(chat.Id,
            change == "text" ? review.Message + "..." : review.Message, new TurnCallbacks { WorkspaceInput = review },
            change == "media" ? [new("example", "text/plain", "YWJj")] : null, Token,
            unattended: change == "unattended", accessOverride: change == "access" ? AccessMode.ReadOnly : null,
            workspaceOnly: change == "workspace-only", modelOverride: change == "model" ? "another" : null));
        Assert.Empty(_provider.Requests);
        Assert.Empty(_host.Store.Messages(chat.Id));
        Assert.Equal(0, BundleUses());
    }
}
