namespace Hermes.Codex.Tests;

public sealed class CodexProcessArgumentsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(CodexOperation.Chat, null)]
    [InlineData(CodexOperation.Chat, "")]
    [InlineData(CodexOperation.Chat, "/model")]
    [InlineData(CodexOperation.Chat, "name/override")]
    [InlineData(CodexOperation.Chat, "name --args")]
    [InlineData(CodexOperation.Chat, "sk-example")]
    [InlineData(CodexOperation.Chat, "A\nname")]
    [InlineData(CodexOperation.Chat, "abc\u202eabc")]
    [InlineData(CodexOperation.Chat, "name\u2007value")]
    [InlineData(CodexOperation.Login, "other")]
    [InlineData(CodexOperation.Status, "other")]
    [InlineData(CodexOperation.Logout, "other")]
    [InlineData((CodexOperation)999, null)]
    public async Task InvalidOperationOrModelCannotReachApproval(CodexOperation operation, string? model)
    {
        string root = Path.Join(Path.GetTempPath(), "fixture-" + Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAsync<ArgumentException>(() => CodexProcess.OpenAsync(root,
            Path.Join(root, "unavailable"), operation, model, (_, _) =>
            throw new InvalidOperationException("Unexpected review."), Token, allowNetwork: false));
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("")]
    [InlineData("newline\n")]
    [InlineData("hidden\u200btext")]
    [InlineData("reversed\u202etext")]
    [InlineData("wrapped\u2028text")]
    [InlineData("separator\u2029text")]
    [InlineData("control\0text")]
    [InlineData("codex-app-server/state/auth.json")]
    public async Task UnsafeReviewPathCannotReachApproval(string path)
    {
        string profile = Path.Join(Path.GetTempPath(), "fixture-" + Guid.NewGuid().ToString("N"));
        if (path.Length > 0 && path != "relative") path = Path.Join(profile, path.Replace('/', Path.DirectorySeparatorChar));
        await Assert.ThrowsAsync<ArgumentException>(() => CodexProcess.OpenAsync(profile, path,
            CodexOperation.Status, null, (_, _) => throw new InvalidOperationException("Unexpected review."),
            Token, allowNetwork: false));
    }

    [Fact]
    public async Task PreCancelledOperationHasNoFileOrReviewSideEffects()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CodexProcess.OpenAsync("", "",
            CodexOperation.Chat, null, (_, _) => throw new InvalidOperationException("Unexpected review."),
            cancelled.Token, allowNetwork: false));
    }
}
