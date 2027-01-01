using System.Security.Cryptography;
using System.Text;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.LocalModels.Fixture;
using Hermes.LocalModels.Tests;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    private (string Path, string Engine) LocalInputs(string scenario = "")
    {
        string path = Path.Combine(_workspace, "operator-selected-weights.gguf");
        File.WriteAllBytes(path, GgufFixture.Model(name: "never save this name"));
        if (scenario.Length > 0) File.WriteAllText(path + ".scenario", scenario);
        return (path, FakeServer.Prepare(_root.FullName));
    }

    [Fact]
    public async Task LocalModelDeclineAndCancellationDoNotStartAnExecutableOrCreateAChat()
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        var original = _host.Settings;
        int approvals = 0;
        var digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(engine, Token)));
        var declined = await _host.StartLocalModelAsync(model, engine, (review, ct) =>
        {
            approvals++;
            Assert.Equal("local_model", review.ToolName);
            Assert.Contains(engine, review.Details);
            Assert.Contains(digest, review.Details, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(model, review.Details);
            Assert.Contains("RAM budget", review.Details);
            Assert.Contains("account's permissions", review.Details);
            return Task.FromResult(false);
        }, token: Token);
        Assert.Null(declined);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.StartLocalModelAsync(model, engine, (_, _) =>
            {
                approvals++;
                source.Cancel();
                return Task.FromResult(true);
            }, token: source.Token));
        Assert.Equal(2, approvals);
        Assert.False(File.Exists(model + ".pid"));
        Assert.Empty(_host.Store.List());
        Assert.Empty(_routes);
        Assert.Equal(original, _host.Settings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalModelLaunchRejectsFileReplacementDuringReview(bool replaceBinary)
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        string target = replaceBinary ? engine : model;
        var error = await Record.ExceptionAsync(() => _host.StartLocalModelAsync(model, engine, (_, _) =>
        {
            File.Copy(target, target + ".changed");
            File.Move(target + ".changed", target, true);
            return Task.FromResult(true);
        }, token: Token));
        Assert.NotNull(error);
        Assert.True(error is IOException or InvalidOperationException or InvalidDataException, error.Message);
        Assert.False(File.Exists(model + ".pid"));
        Assert.Empty(_host.Store.List());
    }

    [Fact]
    public async Task LocalModelChatHasAnIsolatedRouteEvenAfterClosingAndBranching()
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs();
        _host.Configure(_host.Settings with { Workspace = _workspace, Model = "other", BaseUrl = "https://provider.invalid/v1" });
        var original = _host.Settings;
        var profile = await File.ReadAllBytesAsync(_profile.SettingsPath, Token);
        var info = await LocalModelInspector.InspectAsync(model, token: Token);
        Assert.False(File.Exists(model + ".pid"));
        await using var local = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(local);
        Assert.True(local.IsRunning);
        Assert.Equal(info.Model, local.Model);
        Assert.Equal(4096, local.ContextLength);
        string id = local.SessionId;
        Assert.Null(_host.Store.Get(id)!.Workspace);
        var estimate = _host.ContextBreakdown(id, Token, canUseDesktop: true);
        Assert.Equal(4096, estimate.ContextMax);
        Assert.Equal(1024, estimate.OutputReserve);
        Assert.Equal(0, estimate.ToolCount);
        Assert.True(estimate.ContextUsed > 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.StartLocalModelAsync(model, engine, Allow, token: Token));
        Assert.Throws<InvalidOperationException>(() => _host.ChooseChatModel(_host.ReviewProvider(id), "other", true));
        await Assert.ThrowsAsync<ArgumentException>(() => local.SendAsync(new string('x', 50000), token: Token));
        Assert.Empty(_host.Store.Messages(id));
        var committed = new List<ChatMessage>();
        var output = new List<string>();
        var usage = new List<TokenUsage>();
        string question = "Read @file:secret and keep this literal";
        var response = await local.SendAsync(question, new(committed.Add, output.Add, Usage: usage.Add) { OfferFallbacks = true }, Token);
        Assert.Equal("Fixture ready", response.Content);
        Assert.Equal(response.Content, string.Concat(output));
        Assert.Equal(["user", "assistant"], committed.Select(row => row.Role));
        Assert.Equal(new TokenUsage(7, 2), Assert.Single(usage));
        Assert.Equal(question, committed[0].Content);
        Assert.Equal(response.Content, (await local.SendAsync("follow up", token: Token)).Content);
        var saved = _host.Store.Messages(id);
        Assert.Equal(5, saved.Count);
        Assert.All(saved, row => Assert.Null(row.ToolCalls));
        Assert.Equal(14, _host.Store.Get(id)!.InputTokens);
        string export = _host.Store.ExportJson(id);
        Assert.DoesNotContain(_workspace, export);
        Assert.DoesNotContain("never save this name", export);
        Assert.DoesNotContain("127.0.0.1", export);
        Assert.Equal(original, _host.Settings);
        Assert.Equal(profile, await File.ReadAllBytesAsync(_profile.SettingsPath, Token));
        await local.DisposeAsync();
        await local.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => local.SendAsync("never", token: Token));
        Assert.False(local.IsRunning);
        using var reopened = new AgentHost(_profile, options => { _routes.Enqueue(options); return _provider; });
        foreach (var chat in new[] { id, reopened.Store.Branch(id).Id })
        {
            var review = reopened.ReviewProvider(chat);
            Assert.True(review.NeedsConfirmation);
            Assert.Contains("Local GGUF", review.PreviousOrigin);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SendAsync(chat, "never", cancellationToken: Token));
        }
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
        reopened.ChooseChatModel(reopened.ReviewProvider(id), "other", true);
        Assert.Empty(_routes);
        await reopened.SendAsync(id, "approved", cancellationToken: Token);
        Assert.Equal("other", Assert.Single(_routes).Model);
        Assert.Single(_provider.Requests);
    }

    [Theory]
    [InlineData("die")]
    [InlineData("leak")]
    [InlineData("error-key")]
    public async Task LocalModelProtocolErrorsNeverPublishTheLaunchCredentialOrRetryElsewhere(string scenario)
    {
        if (!LocalServerSupport.IsSupported) return;
        var (model, engine) = LocalInputs(scenario);
        await using var session = await _host.StartLocalModelAsync(model, engine, Allow, token: Token);
        Assert.NotNull(session);
        var visible = new List<string>();
        var error = await Record.ExceptionAsync(() => session.SendAsync("hello", new(Delta: visible.Add) { OfferFallbacks = true }, Token));
        Assert.NotNull(error);
        if (scenario == "leak") Assert.Contains("private credential", error.Message);
        Assert.Empty(visible);
        Assert.Equal(["system", "user"], _host.Store.Messages(session.SessionId).Select(m => m.Role));
        Assert.Single(File.ReadLines(model + ".trace"), line => line == "chat");
        Assert.Empty(_routes);
        Assert.Empty(_provider.Requests);
    }

    [Fact]
    public async Task LocalModelResponseFilterPreservesOrdinaryTextAndHidesSensitiveOrNonTextMetadata()
    {
        const string key = "1234abcd1234abcd";
        var reply = new ChatMessage("assistant", "hello 1234ab", Reasoning: key);
        var script = new ScriptedProvider { Respond = (_, _) => Task.FromResult(reply) };
        var local = new LocalModelSession.LocalTextProvider(script, key);
        var visible = new StringBuilder();
        var clean = await local.CompleteAsync([], [new("never", "", "{}")], s => visible.Append(s), cancellationToken: Token);
        Assert.Equal(reply.Content, visible.ToString());
        Assert.Equal(visible.ToString(), clean.Content);
        Assert.Null(clean.Reasoning);
        Assert.Empty(Assert.Single(script.Requests).Tools);
        script.Respond = (_, _) => throw new HttpRequestException("Message", new IOException(key));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => local.CompleteAsync([], [], _ => { }, cancellationToken: Token));
        Assert.DoesNotContain(key, error.ToString());
        script.Respond = (_, _) => Task.FromResult(new ChatMessage("assistant", "", [new("x", "terminal", "{}")]));
        await Assert.ThrowsAsync<InvalidDataException>(() => local.CompleteAsync([], [], _ => { }, cancellationToken: Token));
    }
}
