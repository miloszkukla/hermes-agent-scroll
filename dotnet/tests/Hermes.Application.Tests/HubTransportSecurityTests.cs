using System.Net;

namespace Hermes.Application.Tests;

public sealed partial class HubTransportTests
{
    [Fact]
    public async Task RecheckSensitiveTextBeforeTheSignedRequest()
    {
        using var handler = new Fixture(Redirect(), Body(Bytes));
        using var output = new MemoryStream();
        var build = Build();
        void CheckRequest()
        {
            if (handler.Calls.Count > 0) throw new InvalidOperationException("The selected text changed.");
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => new HubTransport(handler).CopyAsync(
            build, build.Members[0], output, Allowed, _ => { }, Token, CheckRequest));
        Assert.Single(handler.Calls);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task WordsContainingOfAreNotPartNumbers()
    {
        using var handler = new Fixture(Body(Bytes));
        using var output = new MemoryStream();
        var build = Build(Part(path: "Mixture-of-Experts-Q4.gguf"));
        await Copy(new HubTransport(handler), output, build);
        Assert.Equal(Bytes, output.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../bad")]
    [InlineData("owner/name?a")]
    [InlineData("root/path/to/file")]
    [InlineData("user#name")]
    [InlineData("url%20encoded")]
    [InlineData("https://huggingface.co/test")]
    [InlineData("hf_synthetic")]
    [InlineData("a\u202eb")]
    [InlineData("-option")]
    [InlineData("line\nnext")]
    public async Task InvalidUserInputCannotReachApprovalOrNetwork(string text)
    {
        int guards = 0;
        using Fixture handler = new();
        HubTransport transport = new(handler);
        void Count() => guards++;
        await Assert.ThrowsAsync<ArgumentException>(() => transport.SearchAsync(text, Count, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => transport.InspectAsync(text, Count, Token));
        Assert.Equal(0, guards);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("/absolute.gguf")]
    [InlineData("../escape.gguf")]
    [InlineData("sub/../path.gguf")]
    [InlineData("a/./file.gguf")]
    [InlineData("a//file.gguf")]
    [InlineData("a%2fother.gguf")]
    [InlineData("private\\data.gguf")]
    [InlineData("one.gguf?location=bad")]
    [InlineData("one.gguf#bad")]
    [InlineData("one.GGUF")]
    [InlineData("secrets.bin")]
    [InlineData("mmproj-a.gguf")]
    [InlineData("q-draft.gguf")]
    [InlineData("s-00002-of-00002.gguf")]
    [InlineData("s-00001-of-00002.gguf")]
    public async Task UnreviewableOrIncompletePathsNeverTransfer(string path)
    {
        using Fixture handler = new();
        using MemoryStream output = new();
        await Assert.ThrowsAsync<ArgumentException>(() => Copy(new HubTransport(handler), output, Build(Part(path: path))));
        Assert.Equal(0, output.Length);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task MemberMustBelongToAnIntactReviewedBuildWithExactLowercaseIdentifiers()
    {
        using Fixture handler = new();
        HubTransport transport = new(handler);
        using MemoryStream output = new();
        HubMember file = Part();
        var first = Part(path: "tiny-00001-of-00002.gguf");
        var second = Part(path: "tiny-00002-of-00002.gguf");
        HubBuild[] bad =
        [
            new(Repository, "main", "", [file], ""),
            new(Repository, Commit.ToUpperInvariant(), "", [file], ""),
            new("untrusted.invalid", Commit, "", [file], ""),
            Build(file with { Sha256 = ObjectId[..40] }),
            Build(file with { Sha256 = file.Sha256.ToUpperInvariant() }),
            Build(file with { Bytes = 0 }), Build(file with { Bytes = (1L << 40) + 1 }),
            Build(file, file), Build(first, file), Build(first, first), Build(second, first),
            Build(first, second with { Path = "another/" + second.Path }),
            Build(first, second with { Bytes = 1L << 40 })
        ];
        foreach (var build in bad)
            await Assert.ThrowsAsync<ArgumentException>(() => Copy(transport, output, build));
        var selected = Build(file);
        await Assert.ThrowsAsync<ArgumentException>(() => transport.CopyAsync(selected, file with { }, output,
            Allowed, _ => { }, Token));
        output.WriteByte(0);
        await Assert.ThrowsAsync<ArgumentException>(() => Copy(transport, output, selected));
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task EachReviewedSplitMemberGetsItsOwnExactUrlAndByteCounter(int index)
    {
        var build = Build(Part(path: "sub/Tiny-00001-of-00002.gguf"), Part(path: "sub/Tiny-00002-of-00002.gguf"));
        using Fixture handler = new(Body(Bytes));
        using MemoryStream output = new();
        List<long> totals = [];
        await new HubTransport(handler).CopyAsync(build, build.Members[index], output, Allowed, totals.Add, Token);
        Assert.Equal(Bytes, output.ToArray());
        var call = Assert.Single(handler.Calls);
        Assert.Equal($"https://{Host}/{Repository}/resolve/{Commit}/{build.Members[index].Path}", call.Url);
        Assert.Equal(Bytes.LongLength, Assert.Single(totals));
    }

    [Theory]
    [InlineData("https://us.aws.cdn.hf.co/", "http://us.aws.cdn.hf.co/")]
    [InlineData("https://us.aws.cdn.hf.co/", "//us.aws.cdn.hf.co/")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co:443")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co:8443")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co.")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co.evil.invalid")]
    [InlineData("us.aws.cdn.hf.co", "another.hf.co")]
    [InlineData("us.aws.cdn.hf.co", "127.0.0.1")]
    [InlineData("us.aws.cdn.hf.co", "[::1]")]
    [InlineData("us.aws.cdn.hf.co", "huggingface.co")]
    [InlineData("us.aws.cdn.hf.co", "user:password@us.aws.cdn.hf.co")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co@evil.invalid")]
    [InlineData("us.aws.cdn.hf.co", "us.aws.cdn.hf.co\\evil.invalid")]
    [InlineData("xet-bridge-us", "directory/../xet-bridge-us")]
    [InlineData("xet-bridge-us", "xet-bridge-us%2F..")]
    [InlineData("xet-bridge-us", "xet-bridge-eu")]
    [InlineData("xet-bridge-us/", "xet-bridge-us/A")]
    [InlineData("?Hash-", "a?Hash-")]
    [InlineData("?Hash-", "#Hash-")]
    [InlineData("&Signature=", "&Unknown=")]
    [InlineData("&Signature=", "&Policy=extra&Signature=")]
    [InlineData("&Signature=", "&Signature=%00")]
    [InlineData("&Signature=", "&Signature=%0a")]
    [InlineData("&Signature=", "&Signature=%5c")]
    [InlineData("&Signature=", "&Signature=%X")]
    [InlineData("&Signature=", "&Signature= ")]
    [InlineData("&Signature=", "&Signature=#")]
    [InlineData("&Signature=", "&Signature=?")]
    [InlineData("&Signature=", "&Signature=\u2067")]
    [InlineData("opaque-fixture", "")]
    [InlineData("&Key-Pair-Id=fixture", "")]
    public async Task InvalidDeliveryFieldsDoNotInitiateASecondRequest(string find, string replace)
    {
        string address = Delivery.Replace(find, replace, StringComparison.Ordinal);
        Assert.NotEqual(address, Delivery);
        await AssertNotFollowed(Redirect(address: address));
    }

    private static async Task AssertNotFollowed(HttpResponseMessage first)
    {
        using Fixture handler = new(first);
        using MemoryStream target = new();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => Copy(new HubTransport(handler), target));
        Assert.Single(handler.Calls);
        Assert.Empty(target.ToArray());
        Assert.DoesNotContain("opaque-fixture", failure.ToString());
    }

    [Fact]
    public async Task MissingMultipleOrOversizeDestinationsAreRejected()
    {
        var missing = Redirect();
        missing.Headers.Remove("Location");
        await AssertNotFollowed(missing);
        var duplicate = Redirect();
        duplicate.Headers.TryAddWithoutValidation("Location", Delivery);
        await AssertNotFollowed(duplicate);
        var trailer = Redirect();
        trailer.Headers.Trailer.Add("X-Repo-Commit");
        await AssertNotFollowed(trailer);
        await AssertNotFollowed(Redirect(address: PathPrefix));
        await AssertNotFollowed(Redirect(address: Delivery + new string('a', 8192)));
    }

    [Theory]
    [InlineData("X-Repo-Commit")]
    [InlineData("X-Linked-Etag")]
    [InlineData("X-Linked-Size")]
    public async Task RedirectsRequireOneIdentityAndOnlyConsistentClaimsOnTheFinalResponse(string header)
    {
        var absent = Redirect();
        absent.Headers.Remove(header);
        await AssertNotFollowed(absent);
        var ambiguous = Redirect();
        ambiguous.Headers.TryAddWithoutValidation(header, ambiguous.Headers.GetValues(header).Single());
        await AssertNotFollowed(ambiguous);
        var wrong = Redirect();
        wrong.Headers.Remove(header);
        wrong.Headers.TryAddWithoutValidation(header, "untrusted");
        await AssertNotFollowed(wrong);
        foreach (bool direct in new[] { true, false })
        {
            using Chunks stream = new(Bytes);
            using var final = Body(stream, Bytes.Length);
            final.Headers.TryAddWithoutValidation(header, "untrusted");
            using Fixture handler = direct ? new(final) : new(Redirect(), final);
            using MemoryStream output = new();
            await Assert.ThrowsAsync<InvalidDataException>(() => Copy(new HubTransport(handler), output));
            Assert.Equal(0, stream.Reads);
            Assert.Equal(0, output.Length);
            Assert.Equal(direct ? 1 : 2, handler.Calls.Count);
        }
    }

    [Theory]
    [InlineData(301)]
    [InlineData(303)]
    [InlineData(308)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(206)]
    [InlineData(204)]
    public async Task NoOtherStatusRedirectOrRetryAndNoErrorBodyConsumption(int status)
    {
        using Chunks poison = new("private fixture response"u8.ToArray());
        using var rejected = Redirect((HttpStatusCode)status);
        rejected.Content = new StreamContent(poison);
        rejected.ReasonPhrase = "private fixture reason";
        rejected.Headers.TryAddWithoutValidation("Retry-After", "1");
        using Fixture handler = new(rejected);
        using MemoryStream target = new();
        var error = await Assert.ThrowsAsync<IOException>(() => Copy(new HubTransport(handler), target));
        Assert.DoesNotContain("private fixture", error.ToString());
        Assert.DoesNotContain("opaque-fixture", error.ToString());
        Assert.Single(handler.Calls);
        Assert.Equal(0, poison.Reads);
        Assert.Equal(0, target.Length);
    }

    [Fact]
    public async Task ASecondRedirectIsNeverFollowed()
    {
        using Fixture handler = new(Redirect(), Redirect());
        using MemoryStream target = new();
        await Assert.ThrowsAsync<IOException>(() => Copy(new HubTransport(handler), target));
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal(0, target.Length);
    }
}
