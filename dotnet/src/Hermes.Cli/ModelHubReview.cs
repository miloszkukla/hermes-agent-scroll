using System.Text;
using Hermes.Application;
using Hermes.Core;

namespace Hermes.Cli;

// A callback belongs to one lookup or installation. A split installation must
// review the exact same manifest again when the host knows the assembled digest.
internal sealed class ModelHubReview(ModelHubScreen screen, Profile profile, Func<string, bool> safe,
    string required, string first, HubBuild? build = null)
{
    private const int Pending = -1, Declined = -2, Closed = -3;
    private int _step;
    internal string? Destination { get; private set; }

    internal async Task<T?> RunAsync<T>(Func<ApprovalHandler, Task<T?>> run) where T : class
    {
        try
        {
            var result = await run(ReviewAsync);
            screen.Check();
            int expected = result == null ? Declined : build?.Split == true ? 2 : 1;
            if (Interlocked.Exchange(ref _step, Closed) != expected) throw new InvalidOperationException();
            return result;
        }
        finally { Interlocked.Exchange(ref _step, Closed); }
    }

    private async Task<bool> ReviewAsync(ApprovalRequest request, CancellationToken token)
    {
        int step = Interlocked.Exchange(ref _step, Pending);
        try
        {
            token.ThrowIfCancellationRequested();
            screen.Check();
            string? expected = step switch { 0 => first, 1 when build?.Split == true => "local_merge", _ => null };
            if (expected == null || request.ToolName != expected || string.IsNullOrWhiteSpace(request.Description) ||
                string.IsNullOrWhiteSpace(request.Details) ||
                Encoding.UTF8.GetByteCount(request.Details) > 32 * 1024 || request.Details.Count(c => c == '\n') >= 128 ||
                request.Description.Length > 512 || !ModelHubScreen.Visible(request.Description))
                throw new InvalidOperationException();
            var details = request.Details.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (!ModelHubScreen.Visible(details, lines: true) ||
                !("\n" + details + "\n").Contains("\n" + required + "\n", StringComparison.Ordinal))
                throw new InvalidOperationException();
            string text = $"{request.Description}\n\n{details}";
            if (build == null)
            {
                if (!details.StartsWith($"Profile   {profile.Name}\n", StringComparison.Ordinal))
                    throw new InvalidOperationException();
            }
            else
            {
                const string label = "Destination   ";
                Destination = details.Split('\n').Single(line => line.StartsWith(label, StringComparison.Ordinal))[label.Length..];
                string folder = Path.Join(profile.Home, "models");
                if (build.Split && step == 0)
                {
                    if (Destination != folder) throw new InvalidOperationException();
                }
                else
                {
                    string leaf = Path.GetFileName(Destination);
                    if (Destination != Path.Join(folder, leaf) || !ModelFolder.TryManagedName(leaf, out string digest, out long bytes) ||
                        !build.Split && (bytes != build.Bytes || digest != build.Members[0].Sha256))
                        throw new InvalidOperationException();
                }
                text = $"Profile   {profile.Name}\n{text}";
            }
            if (!safe(text)) throw new InvalidOperationException();
            bool accepted = await screen.ConfirmAsync(text, token);
            token.ThrowIfCancellationRequested();
            screen.Check();
            if (!safe(text) || Interlocked.CompareExchange(ref _step, accepted ? step + 1 : Declined, Pending) != Pending)
                throw new InvalidOperationException();
            return accepted;
        }
        catch
        {
            Interlocked.Exchange(ref _step, Closed);
            throw;
        }
    }
}
