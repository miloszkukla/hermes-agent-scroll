using System.Security.Cryptography;
using System.Text.Json;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Migration.Tests;

public sealed class OpenClawTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("hermes-openclaw-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Path.Join(_home.FullName, "original");
    private string Root => Path.Join(_home.FullName, "native");
    private string Destination => Path.Join(Root, "profiles", "bridge");
    private const string Config = """
        {
          // A provider with a slash in the model ID
          "agents": {"defaults": {
            "model": {"primary":"openrouter/anthropic/example", "fallbacks":["openai/alternate"]},
            "timeoutSeconds": 700, "thinkingDefault":"always", "workspace":"~/.openclaw/workspace"
          }},
          "models": {"providers":{"openrouter":{
            "apiKey":"provider-private-value", "baseUrl":"https://openrouter.ai/api/v1/",
            "api":"openai-completions",
            "models":[{"id":"anthropic/example", "contextWindow":128000, "maxTokens":8000}]
          }}},
          "channels": {"telegram":{"botToken":"channel-private-value"}},
          "gateway": {"auth":{"token":"gateway-private-value"}},
          "env":{"vars":{"SOMETHING":"env-private-value"}},
          "mcpServers": {"guard":{"headers":{"Authorization":"Bearer header-private-value"}}},
          "tools": {"exec":{"security":"full"}},
        }
        """;
    private const string Guide = """
        ---
        name: copyedit
        description: Review short documents
        ---

        Check names and numbers.
        """;

    public OpenClawTests() => Directory.CreateDirectory(Source);
    public void Dispose() => _home.Delete(true);

    private void Write(string relative, string body)
    {
        string path = Path.Join(Source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
    }

    private MigrationPreview Preview(MigrationOptions? options = null) =>
        OpenClawMigration.Preview(Source, Root, "bridge", options, Token);

    private string[] Snapshot() => Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(p => p + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Fact]
    public void Preview_is_read_only_and_import_merges_notes_and_scopes_compatible_guides()
    {
        Write("openclaw.json", Config);
        Write("workspace/SOUL.md", "Answer briefly. provider-private-value");
        Write("workspace/USER.md", "Tea. channel-private-value\r\n§\r\nCoffee. gateway-private-value");
        Write("workspace/MEMORY.md", "First note\n§\nOther note");
        Write("workspace/memory/2026-03-02.md", "Last note. env-private-value");
        Write("workspace/memory/2026-03-01.md", "Other note\n§\nEarlier note");
        Write("workspace/skills/editing/copyedit/SKILL.md", Guide + "\nheader-private-value");
        Write("skills/copyedit/SKILL.md", Guide + "\nManaged duplicate");
        Write("workspace/.agents/skills/planner/SKILL.md", Guide.Replace("copyedit", "planner"));
        Write("skills/shared/SKILL.md", Guide.Replace("copyedit", "shared"));
        Write("skills/invalid/SKILL.md", "No guide header");
        foreach (string file in new[] { ".env", "credentials/session.json", "agents/main/agent/auth-profiles.json",
            "agents/main/sessions/log.jsonl", "state.db", "workspace/AGENTS.md", "workspace/skills/editing/copyedit/run.sh",
            "workspace/memory/.hidden.md", "workspace/memory/nested/other.md", "workspace/memory/day.json", "SOUL.md" })
            Write(file, "excluded-private-value");
        string[] initial = Snapshot();

        var preview = Preview();
        Assert.True(preview.IsOpenClaw);
        Assert.False(preview.Options.Sessions);
        Assert.False(Directory.Exists(Root));
        Assert.Equal(Destination, preview.DestinationHome);
        Assert.Equal("OpenRouter", preview.Provider);
        Assert.Equal("anthropic/example", preview.Model);
        Assert.True(preview.Identity);
        Assert.Equal(0, preview.Sessions);
        Assert.Equal(3, preview.Skills);
        Assert.Equal(2, preview.MemoryFiles);
        Assert.Contains(preview.Warnings, warning => warning.Contains("Merged 2 daily"));
        Assert.Contains(preview.Warnings, warning => warning.Contains("Skipped 2 duplicate"));
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(preview));
        Assert.Equal(initial, Snapshot());

        var profile = HermesMigration.Import(preview, Token);
        Assert.Equal(Destination, profile.Home);
        var settings = profile.Load();
        Assert.Equal(ProviderKind.ChatCompletions, settings.Protocol);
        Assert.Equal("https://openrouter.ai/api/v1", settings.BaseUrl);
        Assert.Equal("OPENROUTER_API_KEY", settings.KeyVariable);
        Assert.Equal("anthropic/example", settings.Model);
        Assert.Equal(128000, settings.ContextWindow);
        Assert.Equal(8000, settings.OutputTokens);
        Assert.Equal(70, settings.MaxIterations);
        Assert.Equal("high", settings.Effort);
        Assert.Null(settings.Workspace);
        Assert.Equal("Answer briefly. ***", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        var notes = new MemoryStore(profile.Home);
        Assert.Equal(["First note", "Other note", "Earlier note", "Last note. ***"], notes.Read("memory"));
        Assert.Equal(["Tea. ***", "Coffee. ***"], notes.Read("user"));
        var catalog = new SkillCatalog(profile.Home);
        Assert.Equal(Guide + "\n***", catalog.Read("openclaw-imports/copyedit"));
        Assert.Equal(Guide.Replace("copyedit", "planner"), catalog.Read("openclaw-imports/planner"));
        Assert.Equal(Guide.Replace("copyedit", "shared"), catalog.Read("openclaw-imports/shared"));
        Assert.False(File.Exists(profile.SessionsPath));
        foreach (string file in Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("private-value", File.ReadAllText(file));
        Assert.Equal([Destination], Directory.EnumerateDirectories(Path.Join(Root, "profiles")));
        Assert.Equal(initial, Snapshot());
        Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Import(preview, Token));
    }

    [Theory]
    [InlineData("openclaw.json", "workspace")]
    [InlineData("clawdbot.json", "workspace.default")]
    [InlineData("moltbot.json", "workspace-main")]
    public void Conventional_layouts_support_string_models_and_config_is_optional(string file, string workspace)
    {
        Write(workspace + "/SOUL.md", "Nia");
        Assert.True(Preview().Identity);
        Write(file, """{"agents":{"defaults":{"model":"anthropic/example","contextTokens":4096,"timeoutSeconds":9999}}}""");
        var profile = OpenClawMigration.Import(Preview(), Token);
        Assert.Equal("Nia", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        var settings = profile.Load();
        Assert.Equal(ProviderKind.Anthropic, settings.Protocol);
        Assert.Equal(4096, settings.ContextWindow);
        Assert.Equal(2048, settings.OutputTokens);
        Assert.Equal(200, settings.MaxIterations);
    }

    [Theory]
    [InlineData("workspace-sam", false)]
    [InlineData("local/sam", true)]
    public void Selected_agent_takes_precedence_over_other_workspaces(string folder, bool explicitPath)
    {
        Write("workspace/SOUL.md", "Wrong");
        Write(folder + "/SOUL.md", "Sam");
        Write("openclaw.json", JsonSerializer.Serialize(new
        {
            agents = new
            {
                defaults = new { model = "anthropic/other" },
                list = new object[] { new { id = "main" }, new { id = "sam", @default = true, model = "ollama/example",
                    workspace = explicitPath ? Path.Join(Source, folder) : null } }
            }
        }));
        var profile = OpenClawMigration.Import(Preview(), Token);
        Assert.Equal("Sam", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        Assert.Equal("example", profile.Load().Model);
    }

    [Fact]
    public void Selections_never_disable_redaction_or_copy_unselected_source_data()
    {
        Write("openclaw.json", Config);
        Write("workspace/SOUL.md", "provider-private-value");
        Write("workspace/memory/day.md", "Note");
        Write("skills/copyedit/SKILL.md", Guide);
        var preview = Preview(new(Provider: false, Memory: false, Skills: false));
        Assert.Null(preview.Provider);
        Assert.Equal(0, preview.MemoryFiles);
        Assert.Equal(0, preview.Skills);
        var profile = OpenClawMigration.Import(preview, Token);
        Assert.Empty(profile.Load().Model);
        Assert.Equal("***", File.ReadAllText(Path.Join(profile.Home, "SOUL.md")));
        Assert.Empty(new MemoryStore(profile.Home).Read("memory"));
        Assert.False(File.Exists(Path.Join(profile.Home, "skills/openclaw-imports/copyedit/SKILL.md")));
    }

    [Fact]
    public void Empty_selection_or_wrong_source_kind_does_not_publish()
    {
        Write("openclaw.json", Config);
        Write("workspace/SOUL.md", "Example");
        var preview = Preview(new(false, false, false, false, true));
        Assert.False(preview.Identity);
        Assert.Null(preview.Model);
        Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Import(preview, Token));
        var hermes = HermesMigration.Preview(Source, Root, "bridge", cancellationToken: Token);
        Assert.False(hermes.IsOpenClaw);
        Assert.Throws<ArgumentException>(() => OpenClawMigration.Import(hermes, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("openai", "https://api.openai.com/v1", "openai-responses", ProviderKind.Responses)]
    [InlineData("openai", "https://api.openai.com/v1", "openai", ProviderKind.ChatCompletions)]
    [InlineData("anthropic", "https://api.anthropic.com/v1", "anthropic-messages", ProviderKind.Anthropic)]
    [InlineData("private", "http://127.0.0.1:8123/v1", "openai-completions", ProviderKind.ChatCompletions)]
    [InlineData("openai", "http://localhost:8123/v1", "openai", ProviderKind.ChatCompletions)]
    public void Explicit_supported_endpoints_bind_only_native_keys(string provider, string endpoint, string api, ProviderKind protocol)
    {
        Write("openclaw.json", JsonSerializer.Serialize(new
        {
            agents = new { defaults = new { model = "example", thinkingDefault = "adaptive" } },
            models = new { providers = new Dictionary<string, object> { [provider] = new { baseUrl = endpoint, apiType = api } } }
        }));
        var settings = OpenClawMigration.Import(Preview(), Token).Load();
        Assert.Equal(endpoint, settings.BaseUrl);
        Assert.Equal(protocol, settings.Protocol);
        Assert.Equal("medium", settings.Effort);
        Assert.Equal("example", settings.Model);
        if (endpoint.StartsWith("http:", StringComparison.Ordinal))
            Assert.Empty(settings.KeyVariable);
        else
            Assert.Equal(provider.ToUpperInvariant() + "_API_KEY", settings.KeyVariable);
    }

    [Theory]
    [InlineData("https://remote.invalid/v1")]
    [InlineData("http://127.0.0.1.example/v1")]
    [InlineData("http://127.0.0.1@remote.invalid/v1")]
    [InlineData("http://127.0.0.1/v1?key=private-value")]
    [InlineData("http://user:private-value@localhost:8765/v1")]
    [InlineData("http://localhost:8080/private-value/")]
    [InlineData("https://api.openai.com/v1#private-value")]
    [InlineData("https://api.openai.com//v1")]
    [InlineData("file:///private-value")]
    public void Never_bind_a_credential_to_a_nonportable_endpoint(string address)
    {
        Write("openclaw.json", JsonSerializer.Serialize(new
        {
            agents = new { defaults = new { model = "openai/example" } },
            models = new { providers = new { openai = new { baseUrl = address } } }
        }));
        Write("workspace/SOUL.md", "Example");
        var preview = Preview();
        Assert.Null(preview.Provider);
        Assert.Null(preview.Model);
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(preview));
        var profile = OpenClawMigration.Import(preview, Token);
        Assert.Empty(profile.Load().KeyVariable);
        Assert.DoesNotContain("private-value", File.ReadAllText(profile.SettingsPath));
    }

    [Theory]
    [InlineData("""{"agents":{"defaults":{"model":"openai-codex/example"}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/example"}},"auth":{"profiles":{"openai:personal":{"mode":"oauth"}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"anthropic/example"}},"models":{"providers":{"anthropic":{"auth":"token"}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/example"}},"models":{"providers":{"openai":{"api":"unsupported"}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"OpenAI/example"}},"models":{"providers":{"openai":{"baseUrl":"https://other.invalid"}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/example"}},"models":{"providers":{"openai":{"auth":"none"}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/example"}},"models":{"providers":{"openai":{"api":false}}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"op-enai/example"}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"unknown"}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/private-value"}},"gateway":{"auth":{"token":"private-value"}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/sk-private-value"}}}""")]
    [InlineData("""{"agents":{"defaults":{"model":"openai/bad model"}}}""")]
    public void Secret_like_models_ambiguous_routes_and_subscription_auth_are_not_converted(string config)
    {
        Write("openclaw.json", config);
        var preview = Preview();
        Assert.Null(preview.Provider);
        Assert.Null(preview.Model);
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(preview));
        Assert.Throws<InvalidOperationException>(() => HermesMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("openclaw.json")]
    [InlineData("workspace/USER.md")]
    [InlineData("workspace/memory/2026-03-01.md")]
    [InlineData("workspace/SOUL.md")]
    [InlineData("skills/copyedit/SKILL.md")]
    public void Source_changes_invalidate_verified_selection_before_publishing(string file)
    {
        Write("openclaw.json", Config);
        Write("workspace/SOUL.md", "Initial");
        Write("workspace/memory/2026-03-01.md", "Memory");
        var preview = Preview();
        Write(file, file == "openclaw.json" ? Config.Replace("provider-private-value", "other") : Guide);
        var error = Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Import(preview, Token));
        Assert.Contains("changed", error.Message);
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("workspace/../../other")]
    [InlineData("~/.ssh")]
    [InlineData("~/.openclaw/../other")]
    [InlineData("agents/main/agent")]
    [InlineData("credentials")]
    [InlineData("$EXTERNAL_WORKSPACE")]
    [InlineData(".agents")]
    [InlineData("")]
    [InlineData(null)]
    public void Reject_external_hidden_or_sensitive_workspaces_without_switching_agents(string? candidate)
    {
        string path = candidate ?? Path.Join(_home.FullName, "other");
        Write("openclaw.json", JsonSerializer.Serialize(new { agents = new { defaults = new { workspace = path } } }));
        Write("workspace/SOUL.md", "Another agent");
        Write("../other/SOUL.md", "External");
        Write("agents/main/agent/SOUL.md", "Private");
        Write("credentials/SOUL.md", "Private");
        Write(".agents/SOUL.md", "Private");
        var preview = Preview();
        Assert.False(preview.Identity);
        Assert.Contains(preview.Warnings, warning => warning.Contains("configured workspace"));
        Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Import(preview, Token));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Links_and_swapped_directories_are_rejected_on_recheck()
    {
        if (OperatingSystem.IsWindows())
            return;
        Write("workspace/SOUL.md", "Allowed");
        var preview = Preview();
        string folder = Path.Join(Source, "workspace");
        string moved = Path.Join(_home.FullName, "moved");
        Directory.Move(folder, moved);
        Directory.CreateSymbolicLink(folder, moved);
        Assert.Throws<UnauthorizedAccessException>(() => OpenClawMigration.Import(preview, Token));
        Directory.Delete(folder);
        Directory.Move(moved, folder);
        Directory.CreateDirectory(Path.Join(folder, "memory"));
        File.CreateSymbolicLink(Path.Join(folder, "memory", "day.md"), Path.Join(folder, "SOUL.md"));
        Assert.Throws<UnauthorizedAccessException>(() => Preview());
        Assert.False(Directory.Exists(Root));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("not json private-value")]
    [InlineData("""{"apiKey":"private-value","apiKey":"other"}""")]
    [InlineData("""{"model": "private-value", "broken": }""")]
    [InlineData("""{"agents":{"list":[{"default":true}]}}""")]
    [InlineData("""{"agents":{"defaults":{"workspace":false}}}""")]
    public void Invalid_config_fails_closed_even_when_provider_deselected(string config)
    {
        Write("openclaw.json", config);
        Write("workspace/SOUL.md", "private-value");
        var error = Assert.Throws<InvalidDataException>(() => Preview(new(Provider: false)));
        Assert.DoesNotContain("private-value", error.ToString());
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Secret_references_are_not_resolved_or_mistaken_for_model_names()
    {
        Write("openclaw.json", """
            {
              "agents":{"defaults":{"workspace":"./workspace/","model":"ollama/default"}},
              "models":{"providers":{"ollama":{"apiKey":{"source":"exec","provider":"default","id":"opaque-secret-id"}}}}
            }
            """);
        Write("workspace/SOUL.md", "Use the default. opaque-secret-id");
        var profile = OpenClawMigration.Import(Preview(), Token);
        Assert.Equal("default", profile.Load().Model);
        Assert.Equal("Use the default. ***", File.ReadAllText(profile.IdentityPath));
        Assert.DoesNotContain("opaque-secret-id", File.ReadAllText(profile.SettingsPath));
    }

    [Fact]
    public void Reject_oversized_merged_notes_and_allow_explicit_exclusion()
    {
        Write("workspace/SOUL.md", "Example");
        Write("workspace/MEMORY.md", new string('a', 150000));
        Write("workspace/memory/day.md", new string('日', 45000));
        Assert.Throws<InvalidDataException>(() => Preview());
        var preview = Preview(new(Memory: false));
        Assert.True(preview.Identity);
        Assert.Equal(0, preview.MemoryFiles);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Cancellation_and_destination_collision_do_not_write()
    {
        Write("workspace/SOUL.md", "Example");
        var preview = Preview();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => OpenClawMigration.Preview(Source, Root, "bridge", cancellationToken: stop.Token));
        Assert.Throws<OperationCanceledException>(() => OpenClawMigration.Import(preview, stop.Token));
        Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Preview(Source, Source, "bridge", cancellationToken: Token));
        Assert.False(Directory.Exists(Root));
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Join(Destination, "SOUL.md"), "Leave me alone");
        Assert.Throws<InvalidOperationException>(() => OpenClawMigration.Import(preview, Token));
        Assert.Equal("Leave me alone", File.ReadAllText(Path.Join(Destination, "SOUL.md")));
    }
}
