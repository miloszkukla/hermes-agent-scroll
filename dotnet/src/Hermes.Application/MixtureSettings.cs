using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    public MixtureSettings Mixtures { get; }
}

/// <summary>One local decision tied to the exact preset, file revision and profile that were reviewed.</summary>
public sealed class MixtureSettingsReview
{
    internal MixtureSettingsReview(MixtureSettings owner, MixtureSettings.Source source, MixturePreset? next,
        ApprovalRequest approval)
    {
        Owner = owner;
        Source = source;
        Next = next;
        Approval = approval;
    }

    internal MixtureSettings Owner { get; }
    internal MixtureSettings.Source Source { get; }
    internal MixturePreset? Next { get; }
    internal int Used;
    public ApprovalRequest Approval { get; }
}

public sealed partial class MixtureSettings
{
    private const string FileName = "moa.json";
    private const int MaxBytes = 32 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private sealed record SettingsFile(int Version, MixturePreset Preset);
    internal sealed record Source(string Identity, string? Digest, MixturePreset? Preset);
    private sealed record Folder(FileAccessPolicy.FileStamp Stamp, (long, uint) Birth);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<ProviderKind>(allowIntegerValues: false) },
        MaxDepth = 5,
        WriteIndented = true
    };
    private readonly ConditionalWeakTable<MixturePreset, Source> _loaded = new();
    private readonly Profile _profile;
    private readonly FileAccessPolicy _files;
    private readonly Func<IEnumerable<string>> _known;
    private readonly Folder[]? _folders;

    internal MixtureSettings(Profile profile, Func<IEnumerable<string>> known)
    {
        _profile = profile;
        _files = new FileAccessPolicy(profile.Home);
        _known = known;
        // An unavailable optional feature must not prevent ordinary chat startup.
        try { _folders = Folders(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public MixturePreset? Read()
    {
        var source = Inspect();
        if (source.Preset != null) _loaded.Add(source.Preset, source);
        return source.Preset;
    }

    // Validate before holding a draft, even when a missing credential prevents the first review.
    public void ValidateQuestion(MixturePreset preset, string prompt)
    {
        EnsureCurrent(preset);
        MixtureBatch.ValidatePrompt(prompt, _known().Concat(CredentialValues(preset)).ToArray());
    }

    // Value equality alone cannot prove that the caller reviewed this profile's file.
    internal void EnsureCurrent(MixturePreset preset)
    {
        if (!_loaded.TryGetValue(preset, out var source) || source != Inspect()) throw Changed();
    }

    public MixtureSettingsReview Review(MixturePreset? preset)
    {
        var source = Inspect();
        if (preset != null) Check(preset, source.Preset);
        if (source.Preset == null && preset == null)
            throw new InvalidOperationException("This profile has no mixture preset to clear.");
        var details = new StringBuilder($"Profile   {_profile.Name}\nFile   {FileName}\n");
        Describe("Before", source.Preset);
        Describe("After", preset);
        details.Append("\nOnly route settings change. No requests will be made. The normal chat model stays the same.");
        var approval = new ApprovalRequest(preset == null ? "clear_moa" : "save_moa",
            preset == null ? "Clear this profile's mixture preset?" : "Save these routes for reviewed mixture requests?",
            details.ToString());
        return new(this, source, preset, approval);

        void Describe(string heading, MixturePreset? value)
        {
            details.Append('\n').Append(heading).Append('\n');
            if (value == null)
            {
                details.Append("(none)\n");
                return;
            }
            int index = 0;
            foreach (var route in value.Advisors()) DescribeRoute($"Advisor {++index}", route);
            DescribeRoute("Aggregator", value.Aggregator);
        }

        void DescribeRoute(string role, FallbackEndpoint route) =>
            details.Append($"{role}   {route.Protocol}   {route.BaseUrl}\n" +
                $"  Model   {route.Model}\n  Key variable   {(route.KeyVariable.Length == 0 ? "(none)" : route.KeyVariable)}\n");
    }

    public void Apply(MixtureSettingsReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!ReferenceEquals(review.Owner, this) || Interlocked.Exchange(ref review.Used, 1) != 0)
            throw Changed();
        Verify();
        string path = _files.Resolve("moa.lock");
        if (LibraryIdentity.Exists(path) && !FileAccessPolicy.IsRegular(path)) throw Changed();
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
        using var lease = new FileStream(path, options);
        Verify();
        if (review.Next == null)
        {
            File.Delete(_files.Resolve(FileName));
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new SettingsFile(1, review.Next), Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("This mixture preset is too large.");
        _files.WriteAtomic(FileName, bytes, review.Source.Preset != null, Private, Verify);

        void Verify()
        {
            if (review.Source != Inspect()) throw Changed();
            if (review.Next != null) Check(review.Next, review.Source.Preset);
        }
    }

    private Source Inspect()
    {
        CheckFolders();
        string identity = LibraryIdentity.Capture(_files, [FileName]);
        if (!LibraryIdentity.Exists(_files.Resolve(FileName))) return new(identity, null, null);
        byte[] bytes = _files.ReadBytes(FileName, MaxBytes);
        if (identity != LibraryIdentity.Capture(_files, [FileName])) throw Changed();
        CheckFolders();
        try
        {
            var file = JsonSerializer.Deserialize<SettingsFile>(bytes, Json);
            if (file is not { Version: 1, Preset: not null }) throw new JsonException();
            Check(file.Preset);
            return new(identity, Convert.ToHexString(SHA256.HashData(bytes)), file.Preset);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid or sensitive mixture settings. Check the profile's moa.json.");
        }
    }

    private void Check(MixturePreset preset, MixturePreset? previous = null)
    {
        Validate(preset);
        CheckSecrets(preset, _known());
        if (previous != null)
        {
            // A replacement may remove the only reference to an old credential variable.
            CheckSecrets(preset, CredentialValues(previous));
            CheckSecrets(previous, CredentialValues(preset));
        }
    }

    private Folder[] Folders()
    {
        FileAccessPolicy.RejectLinkedAncestors(_profile.Home);
        return new[] { _profile.Root, Path.Combine(_profile.Root, "profiles"), _profile.Home }
            .Select(path => new Folder(FileAccessPolicy.Stamp(path, directory: true), FileAccessPolicy.DirectoryBirth(path)))
            .ToArray();
    }

    private void CheckFolders()
    {
        if (_folders == null || !_folders.SequenceEqual(Folders())) throw Changed();
    }

    private static InvalidOperationException Changed() =>
        new("The mixture preset or profile changed. Read the current settings and review them again.");
}
