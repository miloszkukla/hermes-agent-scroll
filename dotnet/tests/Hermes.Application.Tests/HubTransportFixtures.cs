using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Hermes.Application.Tests;

public sealed partial class HubTransportTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Repository = "Fixture/Small-Model";
    private const string FileName = "standalone/Tiny_v1.0.gguf";
    private static readonly string Commit = new('a', 40);
    private static readonly byte[] Bytes = "fixture payload"u8.ToArray();
    private const string Host = "huggingface.co";
    private const string Storage = "us.aws.cdn.hf.co";
    private static readonly string Bucket = new('0', 24);
    private static readonly string ObjectId = new('c', 64);
    private static readonly string PathPrefix = $"https://{Storage}/xet-bridge-us/{Bucket}/{ObjectId}";
    private static readonly string Delivery = PathPrefix + "?Hash-Algorithm=sha256&user_id=fixture&X-Xet-Cas-Uid=fixture" +
        "&response-content-disposition=inline%3B+filename%2A%3DUTF-8%27%27a%2db.gguf%3B+filename%3D%22a-b.gguf%22" +
        "&xip=fixture&Expires=2000000000&Policy=" + new string('b', 1000) + "&Signature=opaque-fixture&Key-Pair-Id=fixture";

    private static HubMember Part(byte[]? data = null, string path = FileName) =>
        new(path, (data ?? Bytes).Length, Convert.ToHexStringLower(SHA256.HashData(data ?? Bytes)));

    private static HubBuild Build(params HubMember[] members) =>
        new(Repository, Commit, "Tiny", members.Length == 0 ? [Part()] : members, "Unknown");

    private static HttpResponseMessage Body(byte[] bytes, string media = "application/octet-stream") =>
        Body(new MemoryStream(bytes, writable: false), bytes.Length, media);

    private static HttpResponseMessage Body(Stream stream, long? length, string media = "application/octet-stream")
    {
        HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(media);
        if (length.HasValue) response.Content.Headers.ContentLength = length;
        return response;
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status = HttpStatusCode.Found,
        string? address = null, HubMember? part = null)
    {
        part ??= Part();
        HttpResponseMessage response = new(status);
        response.Headers.TryAddWithoutValidation("X-Repo-Commit", Commit);
        response.Headers.TryAddWithoutValidation("X-Linked-Etag", '"' + part.Sha256 + '"');
        response.Headers.TryAddWithoutValidation("X-Linked-Size", part.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("Location", address ?? Delivery);
        response.Headers.TryAddWithoutValidation("Set-Cookie", "fixture=never-send");
        return response;
    }

    private static void Allowed() { }
    private static Task Copy(HubTransport transport, Stream output, HubBuild? build = null,
        Action? authorize = null, Action<long>? progress = null)
    {
        build ??= Build();
        return transport.CopyAsync(build, build.Members[0], output, authorize ?? Allowed, progress ?? (_ => { }),
            Token);
    }

    private sealed record Seen(HttpMethod Method, string Url, string[] HeaderNames, string Media,
        bool NoCompression, bool NoReuse, Version Version, HttpVersionPolicy Policy, bool Empty, string Agent);

    private sealed class Fixture(Func<int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal readonly List<Seen> Calls = [];

        internal Fixture(params HttpResponseMessage[] responses) : this((index, _) => Task.FromResult(responses[index])) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls.Add(new(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Select(h => h.Key).ToArray(),
                request.Headers.Accept.ToString(), request.Headers.AcceptEncoding.ToString() == "identity",
                request.Headers.ConnectionClose == true, request.Version, request.VersionPolicy, request.Content == null,
                request.Headers.UserAgent.ToString()));
            return send(Calls.Count - 1, token);
        }
    }

    private sealed class Chunks(byte[] data, int size = 8, Action<int>? after = null) : MemoryStream(data, writable: false)
    {
        internal int Reads;
        internal bool Disposed;
        internal int Largest;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Largest = Math.Max(Largest, buffer.Length);
            int read = Read(buffer.Span[..Math.Min(buffer.Length, size)]);
            Reads++;
            after?.Invoke(Reads);
            return ValueTask.FromResult(read);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }
    }
}
