using System.Text;
using Hermes.Application;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string BundleUsage = "Use bundles list, show NAME, reload, create NAME [--skill NAME]... or delete NAME.";

    private void CheckSkillAccess()
    {
        if (!_host.Settings.Allows(Toolset.Skills) || !_host.Profile.Load().Allows(Toolset.Skills))
            throw new InvalidOperationException("The Skills toolset is disabled in this profile.");
    }

    private async Task<int> BundlesAsync(CancellationToken token)
    {
        string action = _args.Action;
        bool edit = action is "create" or "delete";
        if (action is not ("" or "list" or "show" or "create" or "delete" or "reload") ||
            _args.At(edit || action == "show" ? 3 : 2) != null)
            throw new ArgumentException(BundleUsage);
        foreach (var key in _args.Keys)
        {
            if (key is "home" or "profile" || !edit && key is "json" or "format") continue;
            if (edit && key == "yes") continue;
            if (action == "create" && key is "skill" or "description" or "instruction" or "force") continue;
            throw new ArgumentException($"Unsupported bundles option --{key}.");
        }
        if (_args.Get("format") is not (null or "text" or "json"))
            throw new ArgumentException("Choose text or JSON for a bundle report.");

        token.ThrowIfCancellationRequested();
        CheckSkillAccess();
        if (!edit)
            return ShowBundles(action, action == "show" ? _args.Require(2, BundleUsage) : "");

        if (!LocalTerminal)
            throw new ArgumentException("Creating or deleting a bundle requires an interactive terminal for review.");
        UseEditor();
        var profile = _host.Profile.Load();
        string name = _args.Require(2, BundleUsage);
        SkillBundleEdit review;
        if (action == "delete")
            review = _host.Bundles.ReviewDelete(name);
        else
        {
            var members = _args.All("skill").ToList();
            if (members.Count == 0)
            {
                diagnostics.WriteLine("Enter one skill name per line. Enter on an empty line finishes the list. Type /cancel to leave.");
                while (true)
                {
                    diagnostics.Write("skill › ");
                    diagnostics.Flush();
                    DiscardTerminalInput(token);
                    string? member = (await ReadLineAsync(token))?.Trim();
                    if (member == null || member.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        diagnostics.WriteLine("Bundle creation cancelled.");
                        return 1;
                    }
                    if (member.Length == 0) break;
                    if (members.Count == 16)
                        throw new ArgumentException("Choose up to 16 skills for one bundle.");
                    members.Add(member);
                }
            }
            review = _host.Bundles.ReviewSave(name, members, _args.Get("description") ?? "",
                _args.Get("instruction") ?? "", _args.Has("force"));
        }

        string verb = review.After == null ? "Delete" : review.Before == null ? "Create" : "Replace";
        string details = $"Profile   {_host.Profile.Name}\nFile   skill-bundles/{review.FileName}\n" +
            $"\nBefore\n{review.BeforeYaml ?? "(absent)"}\n\nAfter\n{review.AfterYaml ?? "(removed)"}";
        var request = new ApprovalRequest("edit_skill_bundle", $"{verb} this skill bundle?", details);
        if (!await ApproveTerminalSelectionAsync(request, token))
        {
            diagnostics.WriteLine("Bundle change declined.");
            return 1;
        }
        token.ThrowIfCancellationRequested();
        CheckSkillAccess();
        if (profile with { LastSession = null } != _host.Profile.Load() with { LastSession = null })
            throw new InvalidOperationException("This profile changed. Review the bundle change again.");
        await _host.Bundles.ApplyAsync(review, token);
        output.WriteLine(review.After == null ? $"Deleted bundle /{review.Before!.Slug}." :
            $"Saved bundle /{review.After.Slug}. Type /{review.After.Slug} in a private chat to review it.");
        return 0;
    }

    private int ShowBundles(string action, string name)
    {
        var catalog = _host.Bundles;
        if (action == "show")
        {
            var bundle = catalog.Get(name) ?? throw new KeyNotFoundException("Bundle not found. Use bundles list.");
            RememberBundle(bundle);
            return Print(bundle, BundleDetails(bundle, detail: true));
        }
        if (action == "reload")
        {
            var change = catalog.Reload();
            var issues = catalog.Issues;
            var text = new StringBuilder($"Loaded {change.Total} bundles.");
            foreach (var item in change.Added) text.Append($"\n  + /{item.Slug}   {item.Name}");
            foreach (var item in change.Removed) text.Append($"\n  - /{item.Slug}   {item.Name}");
            foreach (var issue in issues) text.Append("\n" + issue);
            if (_editor != null) SetBundleShortcuts(catalog.List());
            return Print(new { change.Added, change.Removed, change.Unchanged, change.Total, issues }, text.ToString());
        }

        var entries = catalog.List();
        SetBundleShortcuts(entries);
        var listing = new StringBuilder(entries.Count == 0
            ? "No skill bundles. Try hermes-dotnet bundles create NAME --skill SKILL."
            : $"Skill bundles   •   {entries.Count}");
        foreach (var item in entries)
            listing.Append("\n" + BundleDetails(item, detail: false));
        foreach (var issue in catalog.Issues) listing.Append("\n" + issue);
        if (entries.Count > 0) listing.Append("\nType /NAME [INSTRUCTIONS] in a private chat to review the full prompt.");
        return Print(new { bundles = entries, catalog.Issues }, listing.ToString());
    }

    private static string BundleDetails(SkillBundleInfo item, bool detail)
    {
        var text = new StringBuilder($"/{item.Slug}   {item.Name}");
        if (item.Description.Length > 0) text.Append("\n  " + item.Description);
        foreach (string guide in item.Skills) text.Append("\n  • " + guide);
        if (detail)
        {
            text.Append($"\nFile   {item.FileName}");
            if (item.Instruction.Length > 0) text.Append("\nInstructions\n" + item.Instruction);
        }
        return text.ToString();
    }
}
