using Hermes.Context;
using Hermes.SkillHub;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal Func<SkillCatalog, string, OfficialSkillHub> CreateSkillHub { get; init; } =
        (skills, home) => new OfficialSkillHub(skills, home);

    private async Task<int> SkillHubAsync(CancellationToken token)
    {
        if (_args.Has("apply") && _args.Action != "install")
            throw new ArgumentException("Use --apply only with skills install ID --revision SHA.");
        if (_args.Has("source") && _args.Get("source") is not ("all" or "official"))
            throw new ArgumentException("The native Skills Hub supports --source official.");
        using var hub = CreateSkillHub(_host.Library.Skills, _host.Profile.Home);
        switch (_args.Action)
        {
            case "browse" or "hub" or "search":
                return BrowseSkills(hub);
            case "refresh":
                if (_args.At(2) != null || _args.Has("dry-run"))
                    throw new ArgumentException("Use skills refresh to download catalog metadata or skills browse to read it offline.");
                int count = await hub.RefreshAsync(token);
                return Print(new { count }, $"Refreshed the official catalog with {count} skills.");
            default:
                return await ReviewSkillAsync(hub, token);
        }
    }

    private int BrowseSkills(OfficialSkillHub hub)
    {
        bool search = _args.Action == "search";
        if (!search && _args.At(2) != null)
            throw new ArgumentException("Use skills search QUERY to filter the catalog.");
        if (_args.Has("limit") && _args.Has("size"))
            throw new ArgumentException("Choose --size or --limit.");
        int page = _args.Number("page") ?? 1;
        int size = _args.Number("size") ?? _args.Number("limit") ?? (search ? 25 : 20);
        if (page == 0 || size == 0) throw new ArgumentException("Page and result counts start at one.");
        var catalog = hub.Search(search ? _args.Join(2) : null, _args.Get("category"));
        int offset = (int)Math.Min(catalog.Count, (page - 1L) * size);
        var skills = catalog.Skip(offset).Take(size).Select(skill => new
        {
            skill.Identifier, skill.Name, skill.Category, description = HubText(skill.Description), skill.Tags,
            skill.Installed, skill.CanPreview, skill.UnavailableReason
        }).ToArray();
        var rows = skills.Select(skill =>
            $"{skill.Identifier}  {(skill.Installed ? "[installed] " : "")}{(!skill.CanPreview ? "[index only] " : "")}{skill.description}");
        string heading = skills.Length == 0 ? "No skills on this page." :
            $"Official skills {offset + 1}–{offset + skills.Length} of {catalog.Count}";
        return Print(skills, string.Join('\n', rows.Prepend(heading)));
    }

    private async Task<int> ReviewSkillAsync(OfficialSkillHub hub, CancellationToken token)
    {
        string id = _args.Require(2, "Supply the identifier shown by skills search.");
        if (_args.At(3) != null || _args.Has("category") || _args.Has("name"))
            throw new ArgumentException("Supply only the official identifier. The package determines the name and category.");
        bool install = _args.Action == "install" && !_args.Has("dry-run");
        bool apply = _args.Has("apply");
        string? revision = _args.Get("revision");
        if (_args.Has("yes") || apply != (revision != null) ||
            revision != null && (revision.Length != 40 || !revision.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("For an unattended install, use --apply --revision with the full commit from skills inspect ID.");

        var preview = await hub.PreviewAsync(id, token);
        if (apply && !string.Equals(revision, preview.Revision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The official revision changed. Inspect the skill again before installing.");
        var files = preview.Files.Select(file => new
        {
            file.RelativePath, file.ByteCount, content = HubText(file.Content)
        }).ToArray();
        string overview = HubText(preview.Overview);
        string review = string.Join("\n\n", files.Select(file =>
            $"--- {file.RelativePath} ({file.ByteCount} bytes) ---\n{file.content}"));
        string details = $"{overview}\nRevision {preview.Revision}\n\n{review}";
        bool prompt = install && !apply && CanAsk && !(diagnostics == Console.Error && Console.IsErrorRedirected);
        bool applied = false;
        if (apply || prompt)
        {
            applied = await hub.InstallAsync(preview, async (candidate, ct) =>
            {
                if (candidate.Skill.Identifier != preview.Skill.Identifier || candidate.Revision != preview.Revision)
                    throw new InvalidOperationException("The skill changed during review.");
                if (apply) return true;
                diagnostics.WriteLine(Clean(details));
                return await ConfirmOnceAsync($"Install {candidate.Skill.Identifier} into this profile?", ct);
            }, token);
        }
        string message = applied ? $"Installed {preview.Skill.Identifier}." : prompt ? "Installation cancelled." :
            $"Preview only. To install this revision, run skills install {preview.Skill.Identifier} --apply --revision {preview.Revision}.";
        return Print(new
        {
            applied, preview.Skill.Identifier, preview.Skill.Name, preview.Skill.Category, preview.Revision,
            preview.SourceUrl, preview.DestinationPath, overview, preview.TotalBytes, preview.ShadowsBundled, files
        }, apply || prompt ? message : details + "\n\n" + message);
    }

    private static string HubText(string text) => Clean(SecretRedactor.Redact(text));
}
