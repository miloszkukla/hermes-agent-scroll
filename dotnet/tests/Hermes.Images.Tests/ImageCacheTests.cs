using System.Text;
using SkiaSharp;

namespace Hermes.Images.Tests;

public sealed class ImageCacheTests : ImageFixture
{
    private static string Id(int index) => $"cache/generated/images/image-{index:x32}.png";
    private string PathFor(int index) => Path.Join(Home, Id(index));

    [Fact]
    public void EmptyGalleryDoesNotCreateStorageAndLimitsAreEnforced()
    {
        using var store = Generator();
        Assert.Empty(store.List());
        Assert.False(store.Delete(Id(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.List(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.List(513));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task ReopeningTheGalleryShowsOnlyCanonicalIdsNewestFirstAndDeleteIsScoped()
    {
        Directory.CreateDirectory(Folder);
        var pixel = Convert.FromBase64String(Pixel);
        for (var index = 1; index <= 3; index++)
        {
            await File.WriteAllBytesAsync(PathFor(index), pixel, Token);
            File.SetLastWriteTimeUtc(PathFor(index), new DateTime(2026, 1, index, 0, 0, 0, DateTimeKind.Utc));
        }
        var other = Path.Join(Folder, "other.png");
        await File.WriteAllBytesAsync(other, pixel, Token);
        using var gallery = Generator();
        Assert.Equal([Id(3), Id(2)], gallery.List(2));
        Assert.Equal([Id(3), Id(2), Id(1)], gallery.List());
        var attachment = gallery.Read(Id(2));
        Assert.Equal(Path.GetFileName(Id(2)), attachment.Name);
        Assert.Equal("image/png", attachment.MediaType);

        using var otherProfile = new ImageGenerator(Path.Join(Root, "other"), new FixtureHandler());
        Assert.Empty(otherProfile.List());
        Assert.False(otherProfile.Delete(Id(2)));
        Assert.True(File.Exists(PathFor(2)));
        Assert.True(gallery.Delete(Id(2)));
        Assert.False(gallery.Delete(Id(2)));
        Assert.False(File.Exists(PathFor(2)));
        Assert.True(File.Exists(other));
        Assert.Equal([Id(3), Id(1)], gallery.List());
    }

    [Theory]
    [InlineData("")]
    [InlineData("image-00000000000000000000000000000001.png")]
    [InlineData("cache/generated/images/other.png")]
    [InlineData("cache/generated/images/image-00000000000000000000000000000001.png/../../preferences.json")]
    [InlineData("cache/generated/images/image-00000000000000000000000000000001.png\n")]
    [InlineData("cache/generated/images/image-0000000000000000000000000000000A.png")]
    [InlineData("cache/generated/images/..\\other.png")]
    [InlineData("https://images.example.invalid/external.png")]
    public void ArbitraryLocalFilesAndLinksCannotBecomeGalleryIdentifiers(string path)
    {
        using var gallery = Generator();
        Assert.Throws<ArgumentException>(() => gallery.Read(path));
        Assert.Throws<ArgumentException>(() => gallery.Delete(path));
        Assert.Throws<ArgumentException>(() => gallery.Delete(PathFor(1)));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task InvalidStoredFileCannotBePreviewedButCanBeRemovedByItsOperator()
    {
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(PathFor(1), "<html>untrusted</html>", Token);
        using var gallery = Generator();
        Assert.Throws<InvalidDataException>(() => gallery.Read(Id(1)));
        Assert.True(gallery.Delete(Id(1)));
    }

    [Fact]
    public async Task LinkedFilesAndDirectoriesCannotRedirectReadsWritesOrDeletes()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Folder);
        var outside = Path.Join(Root, "private.png");
        await File.WriteAllBytesAsync(outside, Convert.FromBase64String(Pixel), Token);
        File.CreateSymbolicLink(PathFor(1), outside);
        using var gallery = Generator();
        Assert.Empty(gallery.List());
        Assert.Throws<UnauthorizedAccessException>(() => gallery.Read(Id(1)));
        Assert.Throws<UnauthorizedAccessException>(() => gallery.Delete(Id(1)));
        Assert.True(File.Exists(outside));
        Directory.Delete(Folder, recursive: true);
        Directory.CreateSymbolicLink(Folder, Root);
        Assert.Throws<UnauthorizedAccessException>(() => gallery.List());
        Assert.Throws<UnauthorizedAccessException>(() => gallery.Read(Id(1)));
        Assert.Throws<UnauthorizedAccessException>(() => gallery.Delete(Id(1)));
        Assert.True(File.Exists(outside));
    }

    [Theory]
    [InlineData("before", 0, 0)]
    [InlineData("approval", 1, 0)]
    [InlineData("response", 1, 1)]
    public async Task RechecksTheStorageBoundaryAcrossApprovalAndTransport(string when, int approvals, int requests)
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Join(Root, "outside"));
        void Redirect()
        {
            Directory.CreateDirectory(Home);
            Directory.CreateSymbolicLink(Path.Join(Home, "cache"), outside.FullName);
        }
        if (when == "before") Redirect();
        var count = 0;
        var handler = new FixtureHandler((_, _) =>
        {
            if (when == "response") Redirect();
            return Task.FromResult(Success());
        });
        using var generator = Generator(handler);
        var result = await generator.ExecuteAsync(Options, Command(), (_, _) =>
        {
            count++;
            if (when == "approval") Redirect();
            return Task.FromResult(true);
        }, Token);
        Assert.True(result.IsError);
        Assert.Equal(approvals, count);
        Assert.Equal(requests, handler.Calls);
        Assert.Empty(outside.EnumerateFileSystemInfos());
        Assert.DoesNotContain(Home, result.Content);
    }

    [Fact]
    public void OversizedEncodedImagesAreRejectedBeforeNativeDecoding()
    {
        var pixel = Convert.FromBase64String(Pixel);
        Array.Resize(ref pixel, 8 * 1024 * 1024 + 1);
        Assert.Throws<InvalidDataException>(() => ImagePayload.Decode(pixel, Token));
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public async Task OtherSupportedEncodingsOfTheSyntheticPixelAreStoredAsPng(SKEncodedImageFormat format)
    {
        using var pixel = SKBitmap.Decode(Convert.FromBase64String(Pixel));
        using var encoded = pixel.Encode(format, 90);
        var base64 = Convert.ToBase64String(encoded.AsSpan());
        var fixture = new FixtureHandler((_, _) => Task.FromResult(Success(base64)));
        using var generator = Generator(fixture);
        var result = Result(await generator.ExecuteAsync(Options, Command(), Allow, Token));
        var image = generator.Read(result.GetProperty("image").GetString()!);
        Assert.Equal("image/png", image.MediaType);
        Assert.StartsWith("iVBORw0KGgo", image.DataBase64);
    }

    [Fact]
    public async Task IncomingUnrelatedBytesAreStrippedAndNeverWrittenToTheGallery()
    {
        var bytes = Convert.FromBase64String(Pixel).Concat("private trailing bytes"u8.ToArray()).ToArray();
        using var generator = Generator(new FixtureHandler((_, _) => Task.FromResult(Success(Convert.ToBase64String(bytes)))));
        var result = Result(await generator.ExecuteAsync(Options, Command(), Allow, Token));
        var image = result.GetProperty("image").GetString()!;
        var stored = await File.ReadAllBytesAsync(Path.Join(Home, image), Token);
        Assert.DoesNotContain("private trailing bytes", Encoding.ASCII.GetString(stored));
        Assert.Single(Directory.EnumerateFiles(Folder));
        Assert.Equal(stored.Length, result.GetProperty("bytes").GetInt32());
        Assert.Equal("image/png", generator.Read(image).MediaType);
    }

    [Fact]
    public async Task FullCacheDoesNotEvictFilesOrStartAnotherPaidRequest()
    {
        Directory.CreateDirectory(Folder);
        var data = Convert.FromBase64String(Pixel);
        for (var index = 0; index < 512; index++)
            File.WriteAllBytes(PathFor(index), data);
        var fixture = new FixtureHandler();
        using var gallery = Generator(fixture);
        Assert.Equal(64, gallery.List().Count);
        Assert.Equal(512, gallery.List(512).Count);
        var result = await gallery.ExecuteAsync(Options, Command(), Allow, Token);
        Assert.True(result.IsError);
        Assert.Contains("cache is full", result.Content);
        Assert.Equal(0, fixture.Calls);
        Assert.True(File.Exists(PathFor(0)));
        Assert.True(gallery.Delete(Id(0)));
        Result(await gallery.ExecuteAsync(Options, Command(), Allow, Token));
        Assert.Equal(1, fixture.Calls);
        Assert.Equal(512, gallery.List(512).Count);
    }

    [Fact]
    public async Task ConcurrentCallsEachNeedApprovalAndCreateDistinctNamesWithoutOverlap()
    {
        var approvals = 0;
        var active = 0;
        var fixture = new FixtureHandler(async (_, token) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Delay(20, token);
            Interlocked.Decrement(ref active);
            return Success();
        });
        using var gallery = Generator(fixture);
        var calls = Enumerable.Range(0, 4).Select(index => gallery.ExecuteAsync(Options, Command(), (_, _) =>
        {
            Interlocked.Increment(ref approvals);
            return Task.FromResult(true);
        }, Token));
        var results = await Task.WhenAll(calls);
        Assert.Equal(4, approvals);
        Assert.Equal(4, fixture.Calls);
        Assert.Equal(4, results.Select(r => Result(r).GetProperty("image").GetString()).Distinct().Count());
        Assert.Equal(4, gallery.List().Count);
        Assert.DoesNotContain(Directory.EnumerateFiles(Folder), file => Path.GetFileName(file).StartsWith('.'));
    }
}
