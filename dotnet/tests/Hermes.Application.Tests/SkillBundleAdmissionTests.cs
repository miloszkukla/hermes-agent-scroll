using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void SkillBundleBuiltInsCoverUpstreamAndNativeAliasesInLiveAndBackupCatalogs()
    {
        var portable = AgentHost.CreatePortableBundleCatalog(_profile.Home, _host.Settings);
        Assert.Contains("reload-skills", AgentHost.ReservedBundleCommands);
        Assert.Contains("file-history", AgentHost.ReservedBundleCommands);
        Assert.Contains("webhooks", AgentHost.ReservedBundleCommands);
        foreach (var command in AgentHost.ReservedBundleCommands)
        {
            string key = command.Replace('-', '_').ToUpperInvariant();
            Assert.Throws<ArgumentException>(() => _host.Bundles.ReviewSave(key, [BundleGuide]));
            Assert.Throws<ArgumentException>(() => portable.ReviewSave(key, [BundleGuide]));
        }
        Assert.NotNull(_host.Bundles.ReviewSave("weekly notes", [BundleGuide]).After);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SkillBundleCredentialChecksUseBothTemporaryAndSavedRoutes(bool temporary, bool escaped)
    {
        const string privateValue = "synthetic-operator-only-39&x";
        var sample = escaped ? System.Text.Json.JsonSerializer.Serialize(privateValue)[1..^1] : privateValue;
        var variable = "HERMES_FIXTURE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, privateValue);
        try
        {
            await InstallBundleAsync("Do not disclose " + sample);
            if (temporary) _host.ConfigureTemporary(_host.Settings, privateValue);
            else
            {
                _host.Configure(_host.Settings with { KeyVariable = variable });
                _host.ConfigureTemporary(_host.Settings with { KeyVariable = "" });
                var portable = AgentHost.CreatePortableBundleCatalog(_profile.Home, _profile.Load());
                Assert.Throws<ArgumentException>(() => portable.ReviewSave("another", [BundleGuide], sample));
            }
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ReviewBundleAsync(null,
                BundleName, "", null, null, (_, _) => throw new Xunit.Sdk.XunitException("Unexpected review"), Token));
            Assert.DoesNotContain(privateValue, refusal.Message);
            Assert.DoesNotContain(sample, refusal.Message);
            Assert.Empty(_host.Store.List());
            Assert.Empty(_routes);
            Assert.Equal(0, BundleUses());
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData("guide")]
    [InlineData("profile")]
    [InlineData("pause")]
    [InlineData("chat")]
    [InlineData("queue")]
    public async Task SkillBundleRechecksAfterProviderSetupBeforeDurableAppend(string changed)
    {
        var path = await InstallBundleAsync();
        int opened = 0;
        var chat = _host.CreateChat();
        using var host = new AgentHost(_profile, _ =>
        {
            opened++;
            switch (changed)
            {
                case "guide": File.AppendAllText(path, "\nLate update."); break;
                case "profile": _profile.Save(_host.Settings with { DisabledToolsets = Toolset.Skills }); break;
                case "pause": _host.Pause.Engage(); break;
                case "chat": _host.Store.Append(chat.Id, new("user", "newer question")); break;
                case "queue": _host.Store.EnqueueInput(chat.Id, "held", []); break;
            }
            return _provider;
        });
        var review = await host.ReviewBundleAsync(chat.Id, BundleName, "", null, null, Allow, Token);
        Assert.NotNull(review);
        var expected = changed switch
        {
            "guide" => typeof(IOException),
            "pause" => typeof(DispatchPausedException),
            _ => typeof(InvalidOperationException)
        };
        await Assert.ThrowsAsync(expected, () => host.SendAsync(chat.Id, review.Message,
            new TurnCallbacks { WorkspaceInput = review }, cancellationToken: Token));
        Assert.Equal(1, opened);
        Assert.Empty(_provider.Requests);
        Assert.Equal(changed == "chat" ? ["newer question"] : [], host.Store.Messages(chat.Id).Select(m => m.Content));
        if (changed == "queue") Assert.Equal("held", Assert.Single(host.Store.QueuedInputs(chat.Id)).Text);
        Assert.Equal(0, BundleUses());
    }

    [Fact]
    public async Task SkillBundleCountsDurableAdmissionEvenWhenGenerationFailsAndForbidsFallback()
    {
        await InstallBundleAsync();
        _host.Configure(_host.Settings with { Fallbacks = new(Spare()) });
        var chat = _host.CreateChat();
        var review = await _host.ReviewBundleAsync(chat.Id, BundleName, "", null, null, Allow, Token);
        Assert.NotNull(review);
        _provider.Respond = (_, _) =>
        {
            var stored = Assert.Single(_host.Store.Messages(chat.Id), m => m.Role == "user");
            Assert.Equal(review.Message, stored.Content);
            Assert.Equal(1, BundleUses());
            return Unavailable();
        };
        var requests = new List<ApprovalRequest>();
        var callbacks = new TurnCallbacks(Approve: (request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        }) { WorkspaceInput = review, OfferFallbacks = true };
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            _host.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token));
        Assert.Empty(requests);
        Assert.Equal("local", Assert.Single(_routes).Model);
        Assert.Single(_provider.Requests);
        Assert.Equal(1, BundleUses());
    }

    [Fact]
    public async Task SkillBundleCannotMoveToAnotherHostOrBranchAndFrozenRetryDoesNotReactivate()
    {
        var path = await InstallBundleAsync();
        var chat = _host.CreateChat();
        _host.Store.Append(chat.Id, new("user", "earlier"));
        _host.Store.Append(chat.Id, new("assistant", "earlier answer"));
        var review = await _host.ReviewBundleAsync(chat.Id, BundleName, "", null, null, Allow, Token);
        Assert.NotNull(review);
        var callbacks = new TurnCallbacks { WorkspaceInput = review };
        using (var other = new AgentHost(_profile, _ => _provider))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() =>
            _host.BranchForRewind(_host.Store.SelectPrompt(chat.Id, -1, Token), review: review));
        Assert.Single(_host.Store.List());
        await _host.SendAsync(chat.Id, review.Message, callbacks, cancellationToken: Token);
        var original = _host.Store.Messages(chat.Id).Last(message => message.Role == "user");
        Assert.Throws<InvalidOperationException>(() => _host.BranchForReviewedRetry(chat.Id, original, review));
        File.AppendAllText(path, "\nUnreviewed replacement.");
        var copy = await _host.ReviewWorkspaceInputAsync(chat.Id, original.Content, null, null, (request, _) =>
        {
            Assert.Equal("workspace_references", request.ToolName);
            Assert.EndsWith(original.Content, request.Details);
            return Task.FromResult(true);
        }, Token, saved: true);
        Assert.NotNull(copy);
        var (branch, input) = _host.BranchForReviewedRetry(chat.Id, original, copy);
        await _host.SendAsync(branch.Id, input.Message, new TurnCallbacks { WorkspaceInput = input }, cancellationToken: Token);
        Assert.Equal(original.Content, _provider.Requests.Last().Messages[^1].Content);
        Assert.Equal(1, BundleUses());
        Assert.Equal(1, BundleUses("release-write"));
    }
}
