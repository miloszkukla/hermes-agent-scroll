using System.Net;

namespace Hermes.Application.Tests;

public sealed partial class HubTransportTests
{
    private const int Limit = 4 * 1024 * 1024;

    [Fact]
    public async Task LargeBinaryStreamsInBoundedChunksWithAbsoluteProgressAndNoRewind()
    {
        byte[] data = new byte[64 * 1024 * 3 + 17];
        new Random(73).NextBytes(data);
        using Chunks stream = new(data, int.MaxValue);
        using Fixture handler = new(Body(stream, data.Length));
        List<long> totals = [];
        using MemoryStream target = new();
        await Copy(new HubTransport(handler), target, Build(Part(data)), progress: bytes =>
        {
            Assert.Equal(target.Length, bytes);
            totals.Add(bytes);
        });
        Assert.Equal(new long[] { 65536, 131072, 196608, data.Length }, totals);
        Assert.Equal(65536, stream.Largest);
        Assert.Equal(5, stream.Reads);
        Assert.True(stream.Disposed);
        Assert.Equal(data, target.ToArray());
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NeverWriteAnyPartOfTheOverLimitChunk(bool first)
    {
        using Chunks stream = new([.. Bytes, 0x7f], first ? 100 : 8);
        using Fixture handler = new(Body(stream, Bytes.Length));
        using MemoryStream output = new();
        List<long> totals = [];
        await Assert.ThrowsAsync<InvalidDataException>(() => Copy(new HubTransport(handler), output, progress: totals.Add));
        Assert.Equal(first ? [] : Bytes[..8], output.ToArray());
        Assert.Equal(first ? [] : new long[] { 8 }, totals);
        Assert.Single(handler.Calls);
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong")]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("overflow")]
    [InlineData("whitespace")]
    [InlineData("multiple-types")]
    [InlineData("wrong-type")]
    [InlineData("no-type")]
    [InlineData("charset")]
    [InlineData("encoded")]
    [InlineData("range")]
    [InlineData("chunked")]
    [InlineData("trailer")]
    [InlineData("location")]
    public async Task AmbiguousBinaryFramingRejectedBeforeFirstRead(string kind)
    {
        using Chunks stream = new(Bytes);
        using var response = Body(stream, Bytes.Length);
        var headers = response.Content.Headers;
        switch (kind)
        {
            case "missing": headers.ContentLength = null; break;
            case "wrong": headers.ContentLength = Bytes.Length + 1; break;
            case "duplicate": headers.TryAddWithoutValidation("Content-Length", Bytes.Length.ToString()); break;
            case "negative": case "overflow": case "whitespace":
                headers.Remove("Content-Length");
                headers.TryAddWithoutValidation("Content-Length",
                    kind == "negative" ? "-1" : kind == "overflow" ? "99999999999999999999999" : "15 ");
                break;
            case "multiple-types": headers.TryAddWithoutValidation("Content-Type", "application/json"); break;
            case "wrong-type": headers.ContentType = new("text/html"); break;
            case "no-type": headers.ContentType = null; break;
            case "charset": headers.ContentType!.CharSet = "utf-8"; break;
            case "encoded": headers.ContentEncoding.Add("gzip"); break;
            case "range": headers.ContentRange = new(0, Bytes.Length - 1, Bytes.Length); break;
            case "chunked": response.Headers.TransferEncodingChunked = true; break;
            case "trailer": response.Headers.Trailer.Add("X-Linked-Size"); break;
            case "location": response.Headers.Location = new Uri(Delivery); break;
        }
        using Fixture handler = new(response);
        using MemoryStream output = new();
        await Assert.ThrowsAsync<InvalidDataException>(() => Copy(new HubTransport(handler), output));
        Assert.Equal(0, output.Length);
        Assert.Equal(0, stream.Reads);
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("short")]
    [InlineData("trailer")]
    public async Task CorruptOrIncompleteStreamsCannotReturnSuccess(string type)
    {
        var data = type == "short" ? Bytes[..^1] : Bytes.ToArray();
        if (type == "corrupt") data[0] ^= 1;
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        using var stream = new Chunks(data, after: count =>
        {
            if (type == "trailer" && count == 2) response.TrailingHeaders.TryAddWithoutValidation("X-Repo-Commit", Commit);
        });
        response.Content = new StreamContent(stream);
        response.Content.Headers.ContentType = new("application/octet-stream");
        response.Content.Headers.ContentLength = Bytes.Length;
        using Fixture handler = new(response);
        using MemoryStream output = new();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Copy(new HubTransport(handler), output));
        Assert.Equal(data, output.ToArray());
        if (type == "corrupt") Assert.Contains("SHA-256", error.Message);
        Assert.Single(handler.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MetadataMayHaveAKnownOrChunkedLengthAtTheBoundary(bool known)
    {
        var input = new byte[Limit];
        Array.Fill(input, (byte)' ');
        input[0] = (byte)'[';
        input[1] = (byte)']';
        using Chunks stream = new(input, int.MaxValue);
        using var response = Body(stream, known ? Limit : null, "application/json; charset=\"UTF-8\"");
        if (!known) response.Headers.TransferEncodingChunked = true;
        using Fixture handler = new(response);
        var bytes = await new HubTransport(handler).SearchAsync("public", Allowed, Token);
        Assert.True(bytes.AsSpan().SequenceEqual(input));
        Assert.Equal(65536, stream.Largest);
        Assert.True(stream.Disposed);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("chunked")]
    [InlineData("truncated")]
    [InlineData("wrong-size")]
    [InlineData("empty")]
    [InlineData("encoding")]
    [InlineData("charset")]
    [InlineData("html")]
    [InlineData("mime")]
    [InlineData("page")]
    [InlineData("conflict")]
    public async Task IncompleteOrOversizedMetadataNeverReachesTheParser(string kind)
    {
        byte[] input = kind switch { "chunked" => new byte[Limit + 1], "empty" => [], _ => "{}"u8.ToArray() };
        using Chunks stream = new(input, 65536);
        using var response = Body(stream, kind == "chunked" ? null : input.Length, "application/json");
        switch (kind)
        {
            case "size": response.Content.Headers.ContentLength = Limit + 1; break;
            case "chunked": response.Headers.TransferEncodingChunked = true; break;
            case "truncated": response.Content.Headers.ContentLength = input.Length + 1; break;
            case "wrong-size": response.Content.Headers.ContentLength = input.Length - 1; break;
            case "encoding": response.Content.Headers.ContentEncoding.Add("br"); break;
            case "charset": response.Content.Headers.ContentType!.CharSet = "utf-16"; break;
            case "html": response.Content.Headers.ContentType = new("text/html"); break;
            case "mime": response.Content.Headers.ContentType = null; break;
            case "page": response.Headers.TryAddWithoutValidation("Link", "<https://other.invalid/>; rel=next"); break;
            case "conflict": response.Headers.TransferEncodingChunked = true; break;
        }
        using Fixture handler = new(response);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HubTransport(handler).InspectAsync(Repository, Allowed, Token));
        Assert.Single(handler.Calls);
        if (kind == "chunked") Assert.Equal(65, stream.Reads);
        else if (kind is not ("truncated" or "wrong-size")) Assert.Equal(0, stream.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MetadataRequestsNeverRedirect(bool search)
    {
        using Fixture handler = new(Redirect(HttpStatusCode.TemporaryRedirect));
        HubTransport transport = new(handler);
        await Assert.ThrowsAsync<IOException>(() => search ?
            transport.SearchAsync("public", Allowed, Token) : transport.InspectAsync(Repository, Allowed, Token));
        Assert.Single(handler.Calls);
    }
}
