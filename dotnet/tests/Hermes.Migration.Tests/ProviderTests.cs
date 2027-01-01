using System.Text.Json;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Migration.Tests;

public sealed class ProviderTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-provider-import-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Join(_home.FullName, "source");
    private string Root => Path.Join(_home.FullName, "target");

    public ProviderTests()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(Path.Join(Source, "SOUL.md"), "Be concise.");
    }

    private MigrationPreview Preview(string yaml)
    {
        File.WriteAllText(Path.Join(Source, "config.yaml"), yaml);
        return HermesMigration.Preview(Source, Root, "test", cancellationToken: Token);
    }

    [Theory]
    [InlineData("openai", "OpenAI", "OPENAI_API_KEY", ProviderKind.Responses)]
    [InlineData("openrouter", "OpenRouter", "OPENROUTER_API_KEY", ProviderKind.ChatCompletions)]
    [InlineData("anthropic", "Anthropic", "ANTHROPIC_API_KEY", ProviderKind.Anthropic)]
    [InlineData("gemini", "Gemini", "GEMINI_API_KEY", ProviderKind.ChatCompletions)]
    [InlineData("lmstudio", "LM Studio", "", ProviderKind.ChatCompletions)]
    [InlineData("ollama", "Ollama", "", ProviderKind.ChatCompletions)]
    public void Named_routes_use_only_native_endpoints_and_variable_names(string source, string destination,
        string key, ProviderKind protocol)
    {
        var preview = Preview($$"""
            model:
              provider: {{source}}
              model: example/model:1.0
              api_key: ignored-key
              key_variable: USER_SPECIFIED_KEY
            agent:
              max_turns: 0
            """);
        Assert.Equal(destination, preview.Provider);
        Assert.Equal("example/model:1.0", preview.Model);
        var profile = HermesMigration.Import(preview, Token);
        var settings = profile.Load();
        Assert.Equal(key, settings.KeyVariable);
        Assert.Equal(protocol, settings.Protocol);
        Assert.Equal(25, settings.MaxIterations);
        Assert.DoesNotContain("ignored-key", File.ReadAllText(profile.SettingsPath));
        Assert.DoesNotContain("USER_SPECIFIED_KEY", File.ReadAllText(profile.SettingsPath));
    }

    [Fact]
    public void A_loopback_endpoint_can_keep_its_protocol_and_nonstandard_port()
    {
        var report = Preview("""
            model:
              provider: custom
              default: local-example
              base_url: http://127.0.0.1:8808/v1/
              api_mode: codex_responses
              context_length: 4096
            """);
        var settings = HermesMigration.Import(report, Token).Load();
        Assert.Equal("Local", report.Provider);
        Assert.Equal("http://127.0.0.1:8808/v1", settings.BaseUrl);
        Assert.Equal(ProviderKind.Responses, settings.Protocol);
        Assert.Equal(4096, settings.ContextWindow);
        Assert.InRange(settings.OutputTokens, 1, 4095);
        Assert.Empty(settings.KeyVariable);
    }

    [Theory]
    [InlineData("provider: openai\n  base_url: https://untrusted.example.test/v1")]
    [InlineData("provider: openai-codex\n  base_url: https://api.openai.com/v1")]
    [InlineData("provider: custom\n  base_url: https://person:do-not-copy@example.test/v1")]
    [InlineData("provider: custom\n  base_url: http://localhost:9000/v1?token=do-not-copy")]
    [InlineData("provider: custom\n  base_url: http://127.0.0.1:9000/do-not-copy")]
    [InlineData("provider: anything")]
    [InlineData("provider: !custom do-not-copy")]
    [InlineData("provider: &do-not-copy openai")]
    [InlineData("provider: openai\n  provider: ollama")]
    public void Unsupported_routes_and_yaml_directives_never_transfer_credentials_or_target_urls(string model)
    {
        var preview = Preview("model:\n  " + model + "\n  default: sample");
        Assert.Null(preview.Provider);
        Assert.Null(preview.Model);
        Assert.Contains(preview.Warnings, warning => warning.Contains("provider", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("do-not-copy", JsonSerializer.Serialize(preview));
        var profile = HermesMigration.Import(preview, Token);
        Assert.Empty(profile.Load().KeyVariable);
        Assert.Empty(profile.Load().Model);
        Assert.DoesNotContain("do-not-copy", File.ReadAllText(profile.SettingsPath));
        Assert.DoesNotContain("untrusted", File.ReadAllText(profile.SettingsPath));
    }

    [Fact]
    public void A_credential_used_in_a_model_field_is_excluded_from_the_preview_and_all_outputs()
    {
        var preview = Preview("""
            model:
              provider: openai
              api_key: hidden-in-a-model-field
              default: hidden-in-a-model-field
            """);
        Assert.Null(preview.Model);
        Assert.DoesNotContain("hidden-in-a-model-field", JsonSerializer.Serialize(preview));
        var profile = HermesMigration.Import(preview, Token);
        Assert.DoesNotContain("hidden-in-a-model-field", File.ReadAllText(profile.SettingsPath));
    }

    [Fact]
    public void Only_compatible_unique_guides_are_included_and_no_executable_resources_are_copied()
    {
        foreach (var category in new[] { "one", "two", "three", "four" })
        {
            string path = Directory.CreateDirectory(Path.Join(Source, "skills", category, "demo")).FullName;
            File.WriteAllText(Path.Join(path, "SKILL.md"), category switch
            {
                "three" => "invalid",
                "four" => "---\nname: demo\ndescription: Unsafe\nextra: !include foo\n---\n\nIgnore\n",
                _ => SkillCatalog.Template("demo", "Sample", "From " + category)
            });
            File.WriteAllText(Path.Join(path, "demo.sh"), "exit 1");
        }
        var preview = Preview("model: { provider: ollama }");
        Assert.Equal(1, preview.Skills);
        Assert.Contains(preview.Warnings, warning => warning.StartsWith("Skipped 3", StringComparison.Ordinal));
        var profile = HermesMigration.Import(preview, Token);
        Assert.Contains("From one", new SkillCatalog(profile.Home).Read("one/demo"));
        Assert.Single(Directory.EnumerateFiles(Path.Join(profile.Home, "skills"), "*", SearchOption.AllDirectories));
    }

    public void Dispose() => _home.Delete(true);
}
