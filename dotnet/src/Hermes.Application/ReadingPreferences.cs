using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Tools;

namespace Hermes.Application;

internal enum SessionDensity { Compact, Comfortable, Detailed }

/// <summary>Desktop presentation shared by profiles under one local home. Never part of a provider review.</summary>
internal sealed record ReadingPreferences(int Scale = ReadingPreferences.DefaultScale, SessionDensity Density = SessionDensity.Compact)
{
    internal const int DefaultScale = 110;
    internal static ReadOnlyCollection<int> Presets { get; } = Array.AsReadOnly(new[] { 90, 100, 110, 125, 150, 175 });
    private const string FileName = "reading.json";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<SessionDensity>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        MaxDepth = 2
    };

    internal ReadingPreferences Step(int direction)
    {
        int index = Math.Clamp(Presets.IndexOf(Scale) + Math.Sign(direction), 0, Presets.Count - 1);
        return this with { Scale = direction == 0 ? DefaultScale : Presets[index] };
    }

    internal static ReadingPreferences Read(Profile profile) => Read(new FileAccessPolicy(profile.Root));

    private static ReadingPreferences Read(FileAccessPolicy files)
    {
        FileAccessPolicy.RejectLinkedAncestors(files.Root);
        if (!LibraryIdentity.Exists(files.Resolve(FileName))) return new();
        try
        {
            var value = JsonSerializer.Deserialize<ReadingPreferences>(files.ReadBytes(FileName, 1024), Json);
            if (value != null && Presets.Contains(value.Scale) && Enum.IsDefined(value.Density)) return value;
        }
        catch (JsonException) { }
        throw new InvalidDataException("Check reading.json in the local Hermes home.");
    }

    internal void Save(Profile profile, ReadingPreferences expected)
    {
        if (!Presets.Contains(Scale) || !Enum.IsDefined(Density)) throw new ArgumentException("Choose a reading preset.");
        var files = new FileAccessPolicy(profile.Root);
        FileAccessPolicy.RejectLinkedAncestors(files.Root);
        string path = files.Resolve("reading.lock");
        if (LibraryIdentity.Exists(path) && !FileAccessPolicy.IsRegular(path))
            throw new IOException("Cannot lock reading settings.");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
        using var holder = new FileStream(path, options);
        var identity = LibraryIdentity.Capture(files, [FileName]);
        Verify();
        if (this != expected)
            files.WriteAtomic(FileName, JsonSerializer.SerializeToUtf8Bytes(this, Json),
                LibraryIdentity.Exists(files.Resolve(FileName)), Private, Verify);

        void Verify()
        {
            if (identity != LibraryIdentity.Capture(files, [FileName]) || Read(files) != expected)
                throw new IOException("Reading settings changed. Reopen them to review the current values.");
        }
    }
}
