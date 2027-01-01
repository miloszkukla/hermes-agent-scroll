using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Cli.Tests;

internal sealed record CliResult(int Code, string Out, string Error)
{
    internal JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Out);
    internal JsonElement[] Lines => Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
}

internal sealed record ProviderRequest(ProviderOptions Options, IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolDefinition> Tools);

internal sealed class CliFixture : IDisposable
{
    internal string Root { get; } = Directory.CreateTempSubdirectory("hermes-cli-").FullName;
    internal string Workspace { get; }
    internal Profile Profile { get; }
    internal string ApiKey { get; } = Guid.NewGuid().ToString("N");
    internal CancellationToken Token => TestContext.Current.CancellationToken;
    internal List<ProviderRequest> Requests { get; } = [];
    internal Func<ProviderRequest, CancellationToken, Task<ChatMessage>> Answer { get; set; } =
        (_, _) => Task.FromResult(new ChatMessage("assistant", "Hello λ", Reasoning: "provider-private"));

    internal CliFixture()
    {
        Workspace = Directory.CreateDirectory(Path.Combine(Root, "work")).FullName;
        Profile = new Profile(Root);
        Profile.Save(new Preferences { Workspace = Workspace, Model = "stored-model", Instructions = "profile-private" });
    }

    private sealed class Provider(CliFixture fixture, ProviderOptions options) : IChatProvider
    {
        public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
            Action<string> onText, Action<TokenUsage>? onUsage = null, CancellationToken cancellationToken = default)
        {
            var request = new ProviderRequest(options, messages, tools);
            fixture.Requests.Add(request);
            var row = await fixture.Answer(request, cancellationToken);
            if (row.Content.Length > 1)
            {
                onText(row.Content[..1]);
                onText(row.Content[1..]);
            }
            onUsage?.Invoke(new(13, 5, 2));
            return row;
        }
    }

    internal IChatProvider CreateProvider(ProviderOptions options) => new Provider(this, options);

    internal CliApplication App(TextReader input, TextWriter output, TextWriter diagnostics, bool terminal = false) =>
        new(input, output, diagnostics, terminal, CreateProvider) { GetApiKey = () => ApiKey };

    internal Task<CliResult> Run(params string[] args) => RunWith("", false, args);

    internal async Task<CliResult> RunWith(string input, bool terminal, params string[] args)
    {
        using var source = new StringReader(input);
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        int code = await App(source, output, diagnostics, terminal).RunAsync(["--home", Root, .. args], Token);
        return new(code, output.ToString(), diagnostics.ToString());
    }

    internal async Task<CliResult> Ok(params string[] args)
    {
        var result = await Run(args);
        Assert.True(result.Code == 0, $"Exit {result.Code}\n{result.Error}\n{result.Out}");
        return result;
    }

    public void Dispose()
    {
        Directory.Delete(Root, true);
    }
}
