using System.Text.RegularExpressions;
using Hermes.Core;
using Hermes.Tools;

namespace Hermes.Images;

internal sealed partial class ImageCache(string profileHome)
{
    internal const string Folder = "cache/generated/images";
    private const int MaximumFiles = 512;
    private const long MaximumBytes = 512L * 1024 * 1024;
    private readonly FileAccessPolicy _profile = new(profileHome);

    [GeneratedRegex(@"\Aimage-[0-9a-f]{32}\.png\z", RegexOptions.CultureInvariant)]
    private static partial Regex Filename();

    private string DirectoryPath()
    {
        FileAccessPolicy.RejectLinkedAncestors(_profile.Root);
        var path = _profile.Resolve(Folder);
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (File.Exists(dir.FullName))
                throw new IOException("The profile image cache is blocked by a file.");
        return path;
    }

    private string Resolve(string image)
    {
        if (string.IsNullOrEmpty(image) || !image.StartsWith(Folder + "/", StringComparison.Ordinal) ||
            !Filename().IsMatch(image[(Folder.Length + 1)..]))
            throw new ArgumentException("Choose an image identifier from the current profile.");
        DirectoryPath();
        return _profile.Resolve(image);
    }

    private IEnumerable<FileInfo> Entries()
    {
        var folder = new DirectoryInfo(DirectoryPath());
        if (!folder.Exists) yield break;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in folder.EnumerateFiles("image-*.png", options))
            if (Filename().IsMatch(file.Name) && FileAccessPolicy.IsRegular(file.FullName))
                yield return file;
    }

    internal IReadOnlyList<string> List(int limit)
    {
        if (limit is < 1 or > MaximumFiles)
            throw new ArgumentOutOfRangeException(nameof(limit), $"Choose a gallery limit between 1 and {MaximumFiles}.");
        return Entries().Take(MaximumFiles + 1)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.Name, StringComparer.Ordinal)
            .Take(limit)
            .Select(file => Folder + "/" + file.Name).ToArray();
    }

    internal ChatAttachment Read(string image)
    {
        var path = Resolve(image);
        var bytes = _profile.ReadBytes(path, ImagePayload.MaxBytes);
        var validated = ImagePayload.Decode(bytes, CancellationToken.None, pngOnly: true);
        return new ChatAttachment(Path.GetFileName(path), "image/png", Convert.ToBase64String(validated.Png));
    }

    internal bool Delete(string image)
    {
        var path = Resolve(image);
        if (!File.Exists(path)) return false;
        if (!FileAccessPolicy.IsRegular(path))
            throw new IOException("Only regular image files without additional links can be deleted.");
        File.Delete(_profile.Resolve(path));
        return true;
    }

    internal void CheckSpace(int reserve = ImagePayload.MaxBytes)
    {
        var count = 0;
        long used = 0;
        foreach (var file in Entries())
        {
            if (++count >= MaximumFiles || file.Length > MaximumBytes - used - reserve)
                throw new ImageRequestException("The image cache is full. Remove saved images before generating another.");
            used += file.Length;
        }
    }

    internal async Task<string> SaveAsync(ImagePayload image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = DirectoryPath();
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var lease = await LibraryLease.AcquireAsync(_profile, token).ConfigureAwait(false);
        CheckSpace(image.Png.Length);
        var identifier = $"{Folder}/image-{Guid.NewGuid():N}.png";
        token.ThrowIfCancellationRequested();
        _profile.WriteAtomic(Resolve(identifier), image.Png, replace: false);
        return identifier;
    }
}
