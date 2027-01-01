using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Mcp;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private int ShowSkills()
    {
        var skills = _host.Library.Skills.List(_args.Get("category"))
            .Select(s => new { s.Name, s.Category, s.IsBundled, description = SecretRedactor.Redact(s.Description) }).ToArray();
        return Print(skills, string.Join('\n', skills.Select(s => $"{s.Name,-24} {(s.IsBundled ? "bundled" : "local"),-8} {s.description}")));
    }

    private int PrintTools(IReadOnlyList<ToolDefinition> tools) =>
        Print(tools.Select(t => new { t.Name, description = SecretRedactor.Redact(t.Description) }),
            string.Join('\n', tools.Select(t => $"{t.Name,-24} {SecretRedactor.Redact(t.Description)}")));

    private int ShowMemory(string target)
    {
        var notes = _host.Library.Memory.Read(target).Select(n => SecretRedactor.Redact(n)).ToArray();
        return Print(notes, string.Join('\n', notes.Select(n => "• " + n)));
    }

    private async Task<int> LibraryAsync(CancellationToken token)
    {
        switch (_args.Command)
        {
            case "tools":
                return PrintTools(await _host.DescribeToolsAsync(ChatWorkspace(), token));
            case "mcp":
                if (_args.Action is not ("" or "list"))
                    throw new ArgumentException("Use mcp list to inspect configured tools.");
                await using (var session = await McpSession.ConnectAsync(_host.Profile.Home, CanAsk ? ApproveAsync : null, token))
                {
                    foreach (var warning in session.Warnings)
                        diagnostics.WriteLine(Clean(SecretRedactor.Redact(warning)));
                    return PrintTools(session.Definitions);
                }
            case "memory":
                return await MemoryAsync(token);
            default:
                return await SkillsAsync(token);
        }
    }

    private async Task<int> MemoryAsync(CancellationToken token)
    {
        var target = _args.Get("target") ?? "memory";
        if (_args.Action is "" or "list" or "show")
            return ShowMemory(target);
        string first = _args.Require(2, "Supply the text of the memory entry.");
        var operation = _args.Action switch
        {
            "add" => new MemoryOperation("add", _args.Join(2)),
            "patch" or "replace" when _args.At(3) != null => new MemoryOperation(_args.Action, _args.Join(3), first),
            "remove" => new MemoryOperation("remove", OldText: _args.Join(2)),
            _ => throw new ArgumentException("Use memory add TEXT, remove MATCH, patch MATCH REPLACEMENT or replace MATCH ENTRY.")
        };
        await _host.Library.Memory.UpdateAsync(target, [operation], token);
        return ShowMemory(target);
    }

    private async Task<int> SkillsAsync(CancellationToken token)
    {
        if (_args.Action is "" or "list")
            return ShowSkills();
        if (_args.Action is "browse" or "hub" or "search" or "refresh" or "inspect" or "preview" or "install")
            return await SkillHubAsync(token);
        var library = _host.Library.Skills;
        string name = _args.Require(2, "Specify the skill name.");
        switch (_args.Action)
        {
            case "show" or "view":
                string content = SecretRedactor.Redact(library.Read(name, _args.At(3)));
                return Print(new { name, content }, content);
            case "import" when _args.At(3) == null && !_args.Has("input"):
            case "export":
                var preview = _args.Action == "export"
                    ? library.PreviewExport(name, _args.Require(3, "Specify a new .skill or .zip path."), token)
                    : library.PreviewImport(name, _args.Get("category"), token);
                bool apply = _args.Has("apply");
                if (apply)
                    await library.ApplyAsync(preview, token);
                return Print(new
                {
                    applied = apply, preview.Name, description = SecretRedactor.Redact(preview.Description), preview.Category, preview.SourcePath,
                    preview.DestinationPath, preview.IsExport, preview.ShadowsBundled, preview.TotalBytes,
                    files = preview.Files.Select(f => new { f.RelativePath, f.ByteCount })
                }, SecretRedactor.Redact(preview.Summary) + (apply ? "\nApplied." : "\nPreview only. Add --apply to proceed."));
            case "create" or "import" or "override":
                string source;
                if (_args.Action == "create")
                {
                    string body = _args.Get("input") is { } path ? await ReadTextAsync(path, token) : _args.Join(3);
                    source = SkillCatalog.Template(name, _args.Get("description") ??
                        throw new ArgumentException("Supply --description for the skill."), body);
                }
                else
                    source = await ReadTextAsync(_args.Get("input") ?? _args.Require(3, "Specify a SKILL.md path."), token);
                if (library.List().Any(x => x.Name == name) && !await ConfirmAsync($"Replace the local guide for {name}?", token))
                    return 1;
                await library.SaveAsync(name, source, _args.Get("category"), token);
                return Print(new { name }, "Saved " + name);
            case "delete" or "remove":
                if (!await ConfirmAsync($"Archive the local guide for {name}?", token))
                    return 1;
                await library.DeleteAsync(name, token);
                return Print(new { archived = name }, "Archived " + name);
            default:
                throw new ArgumentException("Use skills list, show, create, import, export, delete, browse, search, inspect, install or refresh.");
        }
    }
}
