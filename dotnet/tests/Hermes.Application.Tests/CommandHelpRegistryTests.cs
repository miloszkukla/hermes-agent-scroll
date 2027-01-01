using Hermes.Application;

namespace Hermes.Application.Tests;

public sealed class CommandHelpRegistryTests
{
    // Extracted from CommandDef names, aliases and RETIRED_COMMANDS in hermes_cli/commands.py
    // at miloszkukla/hermes-agent-scroll main 3adeaf6889d7de273a430f43b72c1df0ed474d2e (MIT).
    // Registry membership reserves a name. It does not imply a native handler exists.
    private const string Primary = """
        start new topic clear redraw history save retry prompt
        undo rewind title handoff branch worktree compress rollback backup
        stop discard pause approve deny bg btw agents journey
        queue steer goal refine review loop plan moa status
        context whoami profile sethome resume config model personality statusbar
        timestamps diff verbose footer mute yolo approvals reasoning fast
        skin voice wake busy autoprune tools mcp toolsets skills
        memory bundles pet learn init cron suggestions blueprint curator
        kanban reload browser plugins help palette restart usage login
        billing insights platforms copy paste image update version debug
        quit
        """;

    private const string Aliases = """
        reset compose fork compact tasks learning memory-graph q
        s ctx sb ts suggest bp v exit
        """;

    private const string Retired = """
        set-home platform gateway snapshot snap export import
        sessions session switch reload-mcp reload-skills focus battery
        indicator egress codex-runtime hatch generate-pet subgoal commands
        topup subscription upgrade heartbeat hb proactive
        """;

    private static string[] Names(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void ReservedNamesAndRetiredHintsTrackPinnedRegistry()
    {
        var primary = Names(Primary);
        var aliases = Names(Aliases);
        var retired = Names(Retired);
        Assert.Equal(91, primary.Length);
        Assert.Equal(16, aliases.Length);
        Assert.Equal(27, retired.Length);
        var names = primary.Concat(aliases).Concat(retired);
        Assert.Equal(134, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var name in names)
        {
            Assert.Contains(name, AgentHost.ReservedBundleCommands);
            bool obsolete = retired.Contains(name);
            Assert.Equal(obsolete, CommandHelp.Retired("/" + name));
            Assert.Equal(obsolete, CommandHelp.Retired(" /" + name.Replace('-', '_').ToUpperInvariant() + "\targument"));
            Assert.False(CommandHelp.Retired("//" + name));
            Assert.False(CommandHelp.Retired("/" + name + "-extra"));
            if (!obsolete) continue;
            foreach (var surface in Enum.GetValues<HelpSurface>())
            {
                bool native = surface switch
                {
                    HelpSurface.PrivateTerminal when name == "sessions" => true,
                    HelpSurface.PrivateTerminal or HelpSurface.PrivateDesktop =>
                        name is "export" or "set-home" or "reload-mcp" or "reload-skills" or "subgoal",
                    HelpSurface.ConnectedTerminal or HelpSurface.ConnectedDesktop => name is "heartbeat" or "subgoal",
                    _ => false
                };
                string? hint = CommandHelp.Migration("/" + name + " private-suffix", surface);
                if (native) Assert.Null(hint);
                else
                {
                    Assert.StartsWith("/" + name + " is retired.", hint);
                    Assert.DoesNotContain("private-suffix", hint);
                }
            }
        }
    }

    [Theory]
    [InlineData("/HeLp Search me")]
    [InlineData("  /?")]
    [InlineData("/?\tmodel")]
    public void HelpHasExactBoundaries(string text)
    {
        Assert.True(CommandHelp.IsHelp(text));
        Assert.False(CommandHelp.IsHelp("send " + text));
        Assert.False(CommandHelp.IsHelp("/" + text.TrimStart()));
        Assert.False(CommandHelp.IsHelp("/helpme"));
        Assert.False(CommandHelp.IsHelp("/??"));
    }

    [Theory]
    [InlineData("line\nbreak")]
    [InlineData("line\u2028break")]
    [InlineData("text\u2066direction")]
    [InlineData("terminal\u001bcontrol")]
    public void SearchBoundsQueriesAndRejectsConcealedControls(string input)
    {
        Assert.False(CommandHelp.Valid(input));
        Assert.True(CommandHelp.Valid(new string('a', CommandHelp.Limit)));
        Assert.False(CommandHelp.Valid(new string('a', CommandHelp.Limit + 1)));
    }

    [Fact]
    public void IsolatedCodexIsReservedAndOnlySuggestedInPrivateClients()
    {
        Assert.Contains("codex", AgentHost.ReservedBundleCommands);
        Assert.False(CommandHelp.Retired("/codex"));
        Assert.Contains("Use /codex ", CommandHelp.Migration("/codex-runtime", HelpSurface.PrivateDesktop));
        Assert.Contains("hermes-dotnet codex", CommandHelp.Migration("/codex_runtime", HelpSurface.PrivateTerminal));
        Assert.Contains("hermes-dotnet codex", CommandHelp.Alternative("codex", HelpSurface.PrivateTerminal, false));
        Assert.Null(CommandHelp.Alternative("/codex", HelpSurface.PrivateDesktop, true));
        foreach (var surface in Enum.GetValues<HelpSurface>().Except([HelpSurface.PrivateDesktop, HelpSurface.PrivateTerminal]))
        {
            Assert.DoesNotContain("hermes-dotnet codex", CommandHelp.Alternative("/codex", surface, false));
            Assert.DoesNotContain("Use /codex ", CommandHelp.Migration("/codex-runtime", surface));
        }
    }

    [Fact]
    public void UnavailableNamesExplainTheLocalAlternativeOnlyForTheRightScope()
    {
        Assert.Contains("/settings", CommandHelp.Alternative("/config", HelpSurface.PrivateDesktop, false));
        Assert.DoesNotContain("/settings", CommandHelp.Alternative("/config", HelpSurface.ConnectedDesktop, false));
        Assert.Contains("hermes-dotnet backup", CommandHelp.Alternative("backup", HelpSurface.PrivateTerminal, false));
        Assert.Null(CommandHelp.Alternative("/backup", HelpSurface.PrivateDesktop, true));
        Assert.Null(CommandHelp.Alternative("arbitrary-user-text", HelpSurface.PrivateTerminal, false));
        Assert.Null(CommandHelp.Alternative("/topup arbitrary-user-text", HelpSurface.PrivateTerminal, false));
    }
}
