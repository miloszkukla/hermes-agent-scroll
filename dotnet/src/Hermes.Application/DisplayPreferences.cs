using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Tools;

namespace Hermes.Application;

public enum BusyIndicator { Ascii, Emoji, Kaomoji, Unicode }

/// <summary>Profile display choices. A missing timestamp choice leaves the client's default intact.</summary>
public sealed record DisplayPreferences(bool? Timestamps = null, BusyIndicator Indicator = BusyIndicator.Kaomoji,
    bool Battery = false)
{
    private const string FileName = "display.json";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<BusyIndicator>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        MaxDepth = 3
    };

    public static string MessageTime(DateTimeOffset? timestamp) =>
        timestamp is not { } value || value == default || value == DateTimeOffset.UnixEpoch ? "" :
            "[" + value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + "]";

    public static DisplayPreferences Read(Profile profile) => Read(new FileAccessPolicy(profile.Home));

    public static DisplayPreferences SetTimestamps(Profile profile, bool enabled) =>
        Change(profile, p => p with { Timestamps = enabled });

    public static DisplayPreferences SetIndicator(Profile profile, BusyIndicator style) =>
        Enum.IsDefined(style) ? Change(profile, p => p with { Indicator = style }) :
            throw new ArgumentOutOfRangeException(nameof(style));

    public static DisplayPreferences SetBattery(Profile profile, bool enabled) =>
        Change(profile, p => p with { Battery = enabled });

    private static DisplayPreferences Read(FileAccessPolicy files)
    {
        FileAccessPolicy.RejectLinkedAncestors(files.Root);
        if (!LibraryIdentity.Exists(files.Resolve(FileName))) return new();
        byte[] bytes = files.ReadBytes(FileName, 1024);
        try
        {
            var settings = JsonSerializer.Deserialize<DisplayPreferences>(bytes, Json);
            if (settings == null || !Enum.IsDefined(settings.Indicator)) throw new JsonException();
            return settings;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid display preferences in this profile’s display.json.");
        }
    }

    private static DisplayPreferences Change(Profile profile, Func<DisplayPreferences, DisplayPreferences> update)
    {
        var files = new FileAccessPolicy(profile.Home);
        FileAccessPolicy.RejectLinkedAncestors(files.Root);
        string path = files.Resolve("display.lock");
        if (LibraryIdentity.Exists(path) && !FileAccessPolicy.IsRegular(path))
            throw new IOException("Cannot lock display preferences.");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
        using var holder = new FileStream(path, options);
        var identity = LibraryIdentity.Capture(files, [FileName]);
        var previous = Read(files);
        var next = update(previous);
        if (next != previous)
            files.WriteAtomic(FileName, JsonSerializer.SerializeToUtf8Bytes(next, Json),
                LibraryIdentity.Exists(files.Resolve(FileName)), Private, Verify);
        return next;

        void Verify()
        {
            if (identity != LibraryIdentity.Capture(files, [FileName]) || Read(files) != previous)
                throw new IOException("Display preferences changed. Try again.");
        }
    }
}
