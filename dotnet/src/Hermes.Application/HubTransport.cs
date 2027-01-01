using System.Net;
using System.Security.Cryptography;

namespace Hermes.Application;

/// <summary>One anonymous, freshly authorized request per hop. The staging owner controls all files.</summary>
internal sealed partial class HubTransport : IHubTransport
{
    private const int MetadataLimit = 4 * 1024 * 1024;
    private const long ModelLimit = 1L << 40;
    private const string Hub = "huggingface.co", Delivery = "us.aws.cdn.hf.co";

    private readonly HttpMessageHandler? _fixture;
    private readonly TimeSpan _headers = TimeSpan.FromSeconds(30), _idle = TimeSpan.FromSeconds(45);
    private readonly TimeSpan _lookup = TimeSpan.FromMinutes(1), _transfer = TimeSpan.FromHours(12);

    internal HubTransport() { }

    // Only the offline test assembly supplies a handler. The caller owns its lifetime.
    internal HubTransport(HttpMessageHandler handler, TimeSpan? headers = null, TimeSpan? idle = null, TimeSpan? overall = null)
    {
        _fixture = handler ?? throw new ArgumentNullException(nameof(handler));
        if (headers.HasValue) _headers = headers.Value;
        if (idle.HasValue) _idle = idle.Value;
        if (overall.HasValue) _lookup = _transfer = overall.Value;
    }

    public Task<byte[]> SearchAsync(string query, Action authorize, CancellationToken token)
    {
        if (!HubNames.Query(query)) throw new ArgumentException("Enter a safe GGUF search term.");
        return MetadataAsync(new Uri($"https://{Hub}/api/models?search={Uri.EscapeDataString(query)}" +
            "&filter=gguf&sort=downloads&direction=-1&limit=20"), false, authorize, token);
    }

    public Task<byte[]> InspectAsync(string repository, Action authorize, CancellationToken token)
    {
        if (!HubNames.Repository(repository)) throw new ArgumentException("Choose a public model repository by owner and name.");
        return MetadataAsync(new Uri($"https://{Hub}/api/models/{repository}?blobs=true"), true, authorize, token);
    }

    private async Task<byte[]> MetadataAsync(Uri url, bool repository, Action authorize, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(_lookup);
        var ct = lifetime.Token;
        try
        {
            using var client = Client(authorize, ct);
            using var response = await SendAsync(client, url, "application/json", authorize, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) throw Unavailable();
            long? expected = CheckBody(response, metadata: true);
            if (expected is <= 0 or > MetadataLimit || repository && Header(response, "Link") != null)
                throw InvalidResponse();
            using MemoryStream data = new();
            await TransferAsync(response, data, expected, MetadataLimit, null, authorize, null, ct).ConfigureAwait(false);
            if (data.Length == 0) throw InvalidResponse();
            return data.ToArray();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw TimedOut(); }
    }

    public async Task CopyAsync(HubBuild build, HubMember member, Stream output, Action authorize, Action<long> progress,
        CancellationToken token, Action? checkRequest = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(progress);
        ValidateSelection(build, member);
        if (!output.CanWrite || output.CanSeek && output.Position != 0)
            throw new ArgumentException("The private staging stream must accept the file from the beginning.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(_transfer);
        var ct = lifetime.Token;
        void CheckRequest()
        {
            authorize();
            checkRequest?.Invoke();
        }
        try
        {
            var url = new Uri($"https://{Hub}/{build.Repository}/resolve/{build.Commit}/{member.Path}");
            for (int hop = 0; hop <= 1; hop++)
            {
                using var client = Client(CheckRequest, ct);
                using var response = await SendAsync(client, url, "application/octet-stream", CheckRequest, ct).ConfigureAwait(false);
                bool redirect = response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect;
                if (redirect && hop == 0)
                {
                    CheckIdentity(response, build, member, required: true);
                    url = DeliveryAddress(response);
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw Unavailable();
                CheckIdentity(response, build, member, required: false);
                if (CheckBody(response, metadata: false) != member.Bytes) throw InvalidResponse();
                await TransferAsync(response, output, member.Bytes, member.Bytes, member.Sha256, authorize, progress, ct)
                    .ConfigureAwait(false);
                return;
            }
            throw InvalidResponse();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw TimedOut(); }
    }

    private static void ValidateSelection(HubBuild build, HubMember member)
    {
        if (!HubNames.Repository(build.Repository) || !HubNames.Commit(build.Commit) ||
            build.Bytes is <= 0 or > ModelLimit || build.Members.Count is < 1 or > 32 ||
            !HubNames.ModelPath(build.FirstPath) || !build.Members.Any(part => ReferenceEquals(part, member)))
            throw InvalidSelection();

        string first = build.FirstPath;
        bool split = HubMetadata.LooksSplit(first[(first.LastIndexOf('/') + 1)..]);
        if (split != build.Split) throw InvalidSelection();
        for (int i = 0; i < build.Members.Count; i++)
        {
            var part = build.Members[i];
            if (!HubNames.Path(part.Path) || part.Bytes is <= 0 or > ModelLimit || !HubNames.Digest(part.Sha256))
                throw InvalidSelection();
            if (split && part.Path != FormattableString.Invariant($"{first[..^20]}-{i + 1:D5}-of-{build.Members.Count:D5}.gguf"))
                throw InvalidSelection();
        }
    }

    private async Task TransferAsync(HttpResponseMessage response, Stream output, long? expected, long maximum,
        string? sha256, Action authorize, Action<long>? progress, CancellationToken token)
    {
        Check(authorize, token);
        var input = await NetworkAsync(response.Content.ReadAsStreamAsync, _idle, token).ConfigureAwait(false);
        using var digest = sha256 == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Keep one private buffer. A cancelled read can finish after the caller has left.
        var buffer = new byte[64 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        long written = 0;
        while (true)
        {
            Check(authorize, token);
            int read;
            Task<int>? pendingRead = null;
            try
            {
                idle.CancelAfter(_idle);
                var pending = input.ReadAsync(buffer, idle.Token);
                if (pending.IsCompletedSuccessfully) read = pending.Result;
                else
                {
                    pendingRead = pending.AsTask();
                    read = await pendingRead.WaitAsync(idle.Token).ConfigureAwait(false);
                }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                idle.Token.ThrowIfCancellationRequested();
            }
            catch (Exception)
            {
                if (pendingRead != null) _ = DiscardAsync(pendingRead);
                token.ThrowIfCancellationRequested();
                if (idle.IsCancellationRequested) throw TimedOut();
                throw Unavailable();
            }
            Check(authorize, token);
            if (read == 0) break;
            if (read < 0 || read > buffer.Length || read > maximum - written || expected.HasValue && read > expected - written)
                throw InvalidResponse();
            digest?.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            written += read;
            progress?.Invoke(written);
        }
        if (expected.HasValue && written != expected || response.TrailingHeaders.Any()) throw InvalidResponse();
        if (digest != null && Convert.ToHexStringLower(digest.GetHashAndReset()) != sha256)
            throw new InvalidDataException("The received file does not match the reviewed SHA-256 digest.");
        Check(authorize, token);
    }

    private static void Check(Action authorize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        authorize();
        token.ThrowIfCancellationRequested();
    }

    private static ArgumentException InvalidSelection() => new("Choose an exact file from the reviewed build.");
    private static InvalidDataException InvalidResponse() => new("The model hub returned unexpected or incomplete data.");
    private static IOException Unavailable() => new("The anonymous public model request could not be completed.");
    private static TimeoutException TimedOut() => new("The public model request timed out.");
}
