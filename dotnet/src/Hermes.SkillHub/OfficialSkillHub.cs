using System.Net;
using Hermes.Tools;

namespace Hermes.SkillHub;

/// <summary>Local catalog browsing with explicitly requested official metadata and package downloads.</summary>
public sealed partial class OfficialSkillHub : IDisposable
{
    internal const string Repository = "NousResearch/hermes-agent";
    public const string CatalogRevision = "3adeaf6889d7de273a430f43b72c1df0ed474d2e";
    private const string External = "This catalog entry refers to an external source. Only files in the official repository can be previewed.";
    private const string Present = "A profile skill with this name is already installed.";
    private static readonly Lazy<HubSkill[]> Bundled = new(LoadBundled);
    private readonly object _identity = new();
    private readonly HttpClient _client;
    private readonly SkillCatalog _skills;
    private readonly string? _cache;
    private readonly CancellationTokenSource _lifetime = new();
    private HubSkill[] _entries;
    private bool _disposed;

    public OfficialSkillHub(SkillCatalog skills, string? profileHome = null) : this(skills, new SocketsHttpHandler
    {
        UseCookies = false,
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        MaxResponseHeadersLength = 32,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ActivityHeadersPropagator = null
    }, profileHome) { }

    internal OfficialSkillHub(SkillCatalog skills, HttpMessageHandler transport, string? profileHome = null)
    {
        _skills = skills ?? throw new ArgumentNullException(nameof(skills));
        _cache = profileHome == null ? null : Path.Join(Path.GetFullPath(profileHome), "skillhub-catalog.json");
        _entries = LoadCached() ?? Bundled.Value;
        _client = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("HermesDotNet/1.0");
    }

    internal static string PathFor(string identifier) => "optional-skills/" + identifier["official/".Length..];

    public IReadOnlyList<HubSkill> Search(string? query = null, string? category = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var installed = _skills.List().Where(skill => !skill.IsBundled).Select(skill => skill.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = Volatile.Read(ref _entries).AsEnumerable();
        if (!string.IsNullOrWhiteSpace(category))
            entries = entries.Where(skill => skill.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            int Score(HubSkill skill) =>
                skill.Name.Equals(term, comparison) ? 0 : skill.Name.StartsWith(term, comparison) ? 1 :
                skill.Tags.Any(tag => tag.Equals(term, comparison)) ? 2 : skill.Name.Contains(term, comparison) ? 3 :
                skill.Identifier.Contains(term, comparison) || skill.Description.Contains(term, comparison) ||
                skill.Tags.Any(tag => tag.Contains(term, comparison)) ? 4 : -1;
            entries = entries.Select(skill => (skill, score: Score(skill))).Where(pair => pair.score >= 0)
                .OrderBy(pair => pair.score).Select(pair => pair.skill);
        }
        return entries.Select(skill => installed.Contains(skill.Name)
            ? skill with { Installed = true, CanPreview = false, UnavailableReason = Present } : skill).ToArray();
    }

    private HubSkill Resolve(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var id = identifier.Trim();
        var found = Search().Where(entry => entry.Identifier == id || entry.Identifier["official/".Length..] == id ||
            entry.Name == id).Take(2).ToArray();
        if (found.Length != 1)
            throw new ArgumentException("Choose a unique official identifier from the catalog.");
        if (!found[0].CanPreview)
            throw new InvalidOperationException(found[0].UnavailableReason);
        return found[0];
    }

    public async Task<int> RefreshAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var entries = await FetchCatalogAsync(operation.Token).ConfigureAwait(false);
        operation.Token.ThrowIfCancellationRequested();
        await CacheAsync(entries, operation.Token).ConfigureAwait(false);
        Volatile.Write(ref _entries, entries);
        return entries.Length;
    }

    public async Task<HubPreview> PreviewAsync(string identifier, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        operation.Token.ThrowIfCancellationRequested();
        var skill = Resolve(identifier);
        var (revision, package) = await DownloadAsync(skill, operation.Token).ConfigureAwait(false);
        return await WithPackageAsync(package, skill, plan =>
            Task.FromResult(new HubPreview(_identity, skill, revision, package, plan)), operation.Token).ConfigureAwait(false);
    }

    public async Task<bool> InstallAsync(HubPreview preview, Func<HubPreview, CancellationToken, Task<bool>> approve,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(approve);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var token = operation.Token;
        token.ThrowIfCancellationRequested();
        if (preview.Owner != _identity || !preview.Claim())
            throw new InvalidOperationException("Preview this skill again in the active profile before installing.");
        var approved = await approve(preview, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!approved)
            return false;
        return await WithPackageAsync(preview.Package, preview.Skill, async plan =>
        {
            if (plan.DestinationPath != preview.DestinationPath || plan.ShadowsBundled != preview.ShadowsBundled ||
                !plan.Files.SequenceEqual(preview.Files))
                throw new IOException("The skill or destination changed. Preview the package again.");
            await _skills.ApplyAsync(plan, token).ConfigureAwait(false);
            return true;
        }, token).ConfigureAwait(false);
    }

    private async Task<T> WithPackageAsync<T>(VerifiedPackage package, HubSkill skill, Func<SkillPackagePreview, Task<T>> action,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // The native importer accepts a local ZIP. Give it only the archive generated from verified bytes.
        var directory = Directory.CreateTempSubdirectory("hermes-hub-");
        var path = Path.Join(directory.FullName, "preview.skill");
        try
        {
            await WritePrivateAsync(path, package.Archive, token).ConfigureAwait(false);
            var plan = await Task.Run(() => _skills.PreviewOfficialImport(path, skill.Category, package.ReviewedExample, token), token)
                .ConfigureAwait(false);
            if (!package.Matches(plan) || plan.Category != skill.Category)
                throw new InvalidDataException("The selected skill does not match the verified package.");
            token.ThrowIfCancellationRequested();
            return await action(plan).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    private static async Task WritePrivateAsync(string path, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None, Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(data, token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _client.Dispose();
        _lifetime.Dispose();
    }
}
