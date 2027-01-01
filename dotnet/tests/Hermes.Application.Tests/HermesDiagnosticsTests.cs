using System.Globalization;
using System.Text.Json.Nodes;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application.Tests;

public sealed class HermesDiagnosticsTests
{
    [Fact]
    public void VersionUsesOnlySharedNumericMetadataAndFixedPlatformLabels()
    {
        Assert.Equal(typeof(AgentHost).Assembly.GetName().Version!.ToString(3), HermesDiagnostics.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+$", HermesDiagnostics.Version);
        var lines = HermesDiagnostics.VersionDetails.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("Hermes .NET " + HermesDiagnostics.Version, lines[0]);
        Assert.Equal("Runtime             .NET " + Environment.Version.ToString(3), lines[1]);
        Assert.Matches(@"^Platform +(?:Windows|macOS|Linux|other) \((?:x64|x86|arm64|arm|other)\)$", lines[2]);
    }

    [Fact]
    public void SummaryHasAnExactFieldAllowlistAndUsefulDefaults()
    {
        string summary = HermesDiagnostics.Summary(new Preferences());
        Assert.Equal(HermesDiagnostics.VersionDetails + "\n\n" + """
            Access              Ask before changes
            Default workspace   unset
            Primary model       unset
            Tool groups         15 of 15 enabled
            Fallback routes     0 configured
            Optional settings   0 of 6 configured
            Context capacity    32,001 to 128,000 tokens
            Response limit      up to 4,096 tokens
            Turn limit          11 to 50 rounds

            Local summary only. Names, paths, credentials and chat text are omitted. Nothing was uploaded.
            """.ReplaceLineEndings("\n"), summary);
        string unavailable = HermesDiagnostics.Summary(null);
        Assert.StartsWith(HermesDiagnostics.VersionDetails, unavailable);
        Assert.Contains("Settings            unavailable", unavailable);
        Assert.DoesNotContain("Ask before changes", unavailable);
    }

    [Fact]
    public void DisjointPrivateSettingsProduceIdenticalShapeWithoutRenderingArbitraryStrings()
    {
        string privateText = "synthetic-private-value\nextra-key: prompt\r\u001b[31m\u202Ehttps://private.example.invalid/folder";
        var first = RedFlag(privateText, ProviderKind.Anthropic);
        var second = RedFlag("different", ProviderKind.Responses) with
        {
            DisabledToolsets = Toolset.Mcp | Toolset.A2A,
            Docker = new("other-image", "other-executable"),
            Ssh = null,
            ContextWindow = 128000,
            OutputTokens = 16384,
            MaxIterations = 500
        };
        string value = HermesDiagnostics.Summary(first);
        Assert.Equal(value, HermesDiagnostics.Summary(second));
        Assert.DoesNotContain("private", value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Anthropic", value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https:", value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mcp__", value);
        Assert.DoesNotContain("read_file", value);
        Assert.Contains("13 of 15 enabled", value);
        Assert.Contains("3 configured", value);
        Assert.Contains("6 of 6 configured", value);
        Assert.Contains("Read only", value);
        Assert.True(value.Length < 640);
        Assert.All(value, c => Assert.True(c == '\n' || c is >= ' ' and <= '~'));

        static Preferences RedFlag(string text, ProviderKind provider)
        {
            var fallback = new FallbackEndpoint(provider, text, text, text);
            return new()
            {
                BaseUrl = text, Model = text, KeyVariable = text, Protocol = provider, Effort = text,
                Workspace = text, GatewayProfile = text, GatewayExecutable = text, LastSession = text,
                Instructions = text + " mcp__example__read_file", Artwork = text, Accent = text, Skin = text,
                DisabledToolsets = Toolset.Files | Toolset.Terminal, Access = AccessMode.ReadOnly,
                Fallbacks = new(fallback, fallback, fallback),
                Subagents = new(provider, text, text, text),
                Speech = new(text, text, text, Voice: text), Transcription = new(text, text, text),
                Images = new(text, text, text), Code = new(text), Ssh = new(text, text, text, Executable: text),
                ContextWindow = 73284, OutputTokens = 15432, MaxIterations = 273
            };
        }
    }

    [Fact]
    public void DisposableProfileLogsUnknownKeysAndMessagesDoNotAffectTheReport()
    {
        var root = Directory.CreateTempSubdirectory("HermesDiagnostics-");
        try
        {
            var profile = new Profile(root.FullName, "private_test_name");
            var workspace = root.CreateSubdirectory("private_test_workspace").FullName;
            var settings = new Preferences
            {
                BaseUrl = "https://private.example.invalid/v1", Model = "private_test_model",
                KeyVariable = "PRIVATE_TEST_CREDENTIAL", Protocol = ProviderKind.Anthropic,
                Instructions = "private_test_instructions", Workspace = workspace,
                GatewayProfile = "private_test_remote"
            };
            profile.Save(settings);
            var document = JsonNode.Parse(File.ReadAllText(profile.SettingsPath))!.AsObject();
            document.Add("private_unregistered_extension", "private_nested_setting");
            File.WriteAllText(profile.SettingsPath, document.ToJsonString());
            string log = Path.Join(profile.Home, "debug.log");
            File.WriteAllText(log, "WARN private_logger private_message\nHTTP 500 private_error");
            int requests = 0;
            using var host = new AgentHost(profile, _ =>
            {
                requests++;
                throw new InvalidOperationException("Unexpected provider creation.");
            });
            var session = host.Store.Create("private_thread", workspace, settings.Model);
            host.Store.Append(session.Id, new ChatMessage("user", "private_question"));
            host.Store.Append(session.Id, new ChatMessage("assistant", "private_answer"));
            host.Store.SaveDraft(session.Id, "private_draft");
            var expected = HermesDiagnostics.Summary(new Preferences { Model = "configured", Workspace = "set" });
            Assert.Equal(expected, HermesDiagnostics.Summary(host.Settings));
            var files = Snapshot();
            using (File.Open(log, FileMode.Open, FileAccess.Read, FileShare.None))
            using (File.Open(profile.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(expected, HermesDiagnostics.Summary(host.Settings));
            Assert.Equal(files, Snapshot());
            Assert.DoesNotContain("private", expected, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(session.Id, expected);
            Assert.Equal(0, requests);

            (string File, DateTime Write, long Bytes)[] Snapshot() =>
                root.GetFiles("*", SearchOption.AllDirectories).OrderBy(f => f.FullName)
                    .Select(f => (f.FullName, f.LastWriteTimeUtc, f.Length)).ToArray();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void UnknownFlagsAndImpossibleCombinationsNeverBecomeDisplayText()
    {
        var report = HermesDiagnostics.Summary(new Preferences
        {
            Access = (AccessMode)121012, DisabledToolsets = (Toolset)(-232323),
            ContextWindow = int.MaxValue, OutputTokens = int.MaxValue, MaxIterations = int.MinValue,
            Model = null!, Workspace = " \t", Ssh = new("fake", "fake"), Docker = new("fake"),
            Fallbacks = new(null!)
        });
        Assert.Equal(7, report.Split('\n').Count(s => s.EndsWith("unknown", StringComparison.Ordinal)));
        Assert.DoesNotContain("121012", report);
        Assert.DoesNotContain("232323", report);
        Assert.DoesNotContain("214748364", report);
        Assert.Equal(2, report.Split('\n').Count(s => s.EndsWith("unset", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, 0, "unknown", "unknown")]
    [InlineData(4095, 1, "unknown", "unknown")]
    [InlineData(4096, 4095, "up to 32,000 tokens", "up to 4,096 tokens")]
    [InlineData(4096, 4096, "up to 32,000 tokens", "unknown")]
    [InlineData(32000, -1, "up to 32,000 tokens", "unknown")]
    [InlineData(32000, 4096, "up to 32,000 tokens", "up to 4,096 tokens")]
    [InlineData(32001, 4097, "32,001 to 128,000 tokens", "4,097 to 16,384 tokens")]
    [InlineData(128000, 16384, "32,001 to 128,000 tokens", "4,097 to 16,384 tokens")]
    [InlineData(128001, 16385, "over 128,000 tokens", "over 16,384 tokens")]
    [InlineData(10000000, 9999999, "over 128,000 tokens", "over 16,384 tokens")]
    [InlineData(10000001, 4096, "unknown", "unknown")]
    public void LimitsUseOnlyCoarseBands(int context, int response, string expectedContext, string expectedResponse)
    {
        string summary = HermesDiagnostics.Summary(new Preferences { ContextWindow = context, OutputTokens = response });
        Assert.Contains("Context capacity    " + expectedContext + "\n", summary);
        Assert.Contains("Response limit      " + expectedResponse + "\n", summary);
    }

    [Theory]
    [InlineData(0, "unknown")]
    [InlineData(1, "1 to 10 rounds")]
    [InlineData(10, "1 to 10 rounds")]
    [InlineData(11, "11 to 50 rounds")]
    [InlineData(50, "11 to 50 rounds")]
    [InlineData(51, "51 to 500 rounds")]
    [InlineData(500, "51 to 500 rounds")]
    [InlineData(501, "unknown")]
    public void IterationBoundsAndDisabledToolsAreReportedWithoutIdentifiers(int rounds, string limit)
    {
        var settings = new Preferences { MaxIterations = rounds, DisabledToolsets = Toolset.All, Access = AccessMode.Chat };
        string summary = HermesDiagnostics.Summary(settings);
        Assert.Contains("Turn limit          " + limit + "\n", summary);
        Assert.Contains("0 of 15 enabled", summary);
        Assert.Contains("Chat only", summary);
    }

    [Fact]
    public void CultureAndFallbackNamesCannotChangeNumericOutput()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            var fallback = new FallbackEndpoint(ProviderKind.Responses, "private", "private");
            var settings = new Preferences { Fallbacks = new(fallback), DisabledToolsets = Toolset.Files };
            string expected = HermesDiagnostics.Summary(settings);
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NumberGroupSeparator = "private-group";
            culture.NumberFormat.NumberDecimalSeparator = "private-decimal";
            CultureInfo.CurrentCulture = culture;
            Assert.Equal(expected, HermesDiagnostics.Summary(settings));
            Assert.Contains("1 configured", expected);
            Assert.Contains("2 configured", HermesDiagnostics.Summary(settings with { Fallbacks = new(fallback, fallback) }));
            Assert.Contains("Fallback routes     unknown", HermesDiagnostics.Summary(settings with
            {
                Fallbacks = new(fallback, null, fallback)
            }));
        }
        finally { CultureInfo.CurrentCulture = old; }
    }
}
