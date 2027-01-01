using System.Diagnostics;

namespace Hermes.Tools;

internal static class LibraryLease
{
    // Use the same inode across sessions and processes. Never hold the lease while waiting for a user.
    internal static async Task<FileStream> AcquireAsync(FileAccessPolicy profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var leases = profile.Resolve("leases");
        Directory.CreateDirectory(leases);
        var path = profile.Resolve(Path.Combine(leases, "library.lock"));
        if (File.Exists(path) && !FileAccessPolicy.IsRegular(path))
            throw new IOException("The profile's library lease is unavailable.");

        var time = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (time.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(20, token).ConfigureAwait(false);
            }
        }
    }
}
