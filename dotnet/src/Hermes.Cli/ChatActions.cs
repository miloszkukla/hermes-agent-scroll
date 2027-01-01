using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> SubmitConversationAsync(Conversation chat, string? question, CancellationToken token,
        ChatMessage? retry = null)
    {
        chat.Session ??= _host.CreateChat(_args.Get("name"), chat.Workspace, chat.Model);
        string text = retry?.Content ?? (string.IsNullOrEmpty(chat.Skill) ? question ?? "" : chat.Skill + "\n\n" + question);
        var attachments = retry == null ? (chat.Files.Count == 0 ? null : chat.Files.ToArray()) : retry.Attachments;
        if (retry == null)
        {
            chat.Skill = null;
            chat.Files.Clear();
        }
        string id = chat.Session.Id;
        int code = await RunTurnAsync(id, chat.Model ?? chat.Session.Model ?? _host.Settings.Model,
            (callbacks, ct) => NativeTurnAsync(id, text, chat.Model, attachments,
                callbacks with { Personality = chat.Personality, OfferFallbacks = Interactive && CanAsk }, ct), chat.First, token);
        chat.First = false;
        return code;
    }

    private async Task RetryAsync(Conversation chat, SessionInfo source, CancellationToken token)
    {
        if (source.Archived)
            throw new InvalidOperationException("Restore this archived chat before retrying.");
        var prompt = _host.Store.Messages(source.Id).LastOrDefault(m => m.Role == "user") ??
            throw new InvalidOperationException("There is no user message to retry.");
        if (string.IsNullOrWhiteSpace(prompt.Content) && prompt.Attachments is not { Count: > 0 })
            throw new InvalidOperationException("The saved prompt is empty.");
        if (!_host.Settings.Vision && prompt.Attachments?.Any(a => a.MediaType.StartsWith("image/", StringComparison.Ordinal)) == true)
            throw new InvalidOperationException("Enable image input on a vision-capable model before retrying this prompt.");
        token.ThrowIfCancellationRequested();

        // Copy only the original prefix. Repeating the text starts a fresh turn with normal tool approvals.
        var branch = _host.Store.BranchBefore(source.Id, prompt.Sequence);
        chat.SwitchTo(branch, inheritStyle: true);
        diagnostics.WriteLine(Clean($"Retrying in a branch. The original conversation is {source.Id}."));
        await SubmitConversationAsync(chat, null, token, prompt);
    }

    private void Personality(Conversation chat, string name)
    {
        if (name.Length == 0 || name.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            output.WriteLine($"Personality • {chat.Personality}");
            output.WriteLine(string.Join(", ", Personalities.Names));
            return;
        }
        chat.Personality = Personalities.Normalize(name);
        output.WriteLine($"Personality • {chat.Personality}");
    }

    private static (string Command, string Argument) SplitCommand(string line)
    {
        var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (parts.FirstOrDefault()?.ToLowerInvariant() ?? "", parts.ElementAtOrDefault(1) ?? "");
    }

    private Dictionary<string, string> SkillCommands()
    {
        if (!_host.Settings.Allows(Toolset.Skills))
            return [];
        var commands = _host.Library.Skills.List().ToDictionary(s => "/" + s.Name, s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in commands.Values.ToArray())
        {
            commands.TryAdd("/" + name.Replace('_', '-'), name);
            commands.TryAdd("/" + name.Replace('-', '_'), name);
        }
        return commands;
    }

    private async Task<string> LoadSkillsAsync(IEnumerable<string> names, bool headings, CancellationToken token)
    {
        var guides = new List<string>();
        foreach (var name in names)
        {
            if (!_host.Settings.Allows(Toolset.Skills))
                throw new InvalidOperationException("The Skills toolset is disabled in this profile.");
            string text = await _host.Library.Skills.ReadForUseAsync(name, token);
            guides.Add(headings ? $"[Selected skill {name}]\n{text}" : text);
        }
        return string.Join("\n\n", guides);
    }

    private async Task InvokeSkillsAsync(Conversation chat, string command, string argument, CancellationToken token)
    {
        var commands = SkillCommands();
        if (!commands.TryGetValue(command, out string? first))
            throw new ArgumentException("Unknown command. Type /help or /skills to list available commands.");

        var names = new List<string> { first };
        while (names.Count < 5 && argument.StartsWith('/'))
        {
            var (key, rest) = SplitCommand(argument);
            if (!commands.TryGetValue(key, out string? next) || names.Contains(next))
                break;
            names.Add(next);
            argument = rest;
        }
        // Resolve all guides before touching the conversation or consuming attachments.
        string loaded = await LoadSkillsAsync(names, true, token);
        diagnostics.WriteLine("Using skills • " + string.Join(", ", names));
        string prompt = argument.Length == 0 ? loaded : loaded + "\n\n" + argument;
        await SubmitConversationAsync(chat, prompt, token);
    }
}
