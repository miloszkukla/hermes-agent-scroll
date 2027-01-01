using System.Text;

namespace Hermes.Storage.Tests;

public sealed partial class LibraryInboxTests
{
    [Theory]
    [InlineData("/tmp/notes.md")]
    [InlineData("C:/tmp/notes.md")]
    [InlineData("memories/../other/USER.md")]
    [InlineData("memories/./USER.md")]
    [InlineData("memories//USER.md")]
    [InlineData("memories/not-a-file/")]
    [InlineData("memories/note.md:stream")]
    [InlineData("memories\\file.md")]
    [InlineData("memories/hidden\0.md")]
    [InlineData("skills/name/SKILL.md")]
    public void AbsoluteOrAmbiguousPathsAndWrongAreasNeverReachDisk(string path)
    {
        var bytes = Plan("memory", new Image(path, null, "note"u8.ToArray()));
        var failure = Assert.Throws<InvalidDataException>(() => _store.StageLibraryItem(_id, "chat", _memory, bytes));
        Assert.DoesNotContain(path, failure.Message);
        Assert.Empty(_store.LibraryItems(includeSettled: true));
    }

    [Fact]
    public void PlanEnvelopeRejectsExtraArgumentsDuplicatePathsAndUnsupportedImages()
    {
        var json = Encoding.UTF8.GetString(Notes());
        byte[][] malformed =
        [
            [], "{}"u8.ToArray(), "{\"Area\":"u8.ToArray(), new byte[LibraryPayload.Maximum + 1],
            Encoding.UTF8.GetBytes(json.Replace("\"Area\":", "\"Area\":\"memory\",\"Area\":")),
            Encoding.UTF8.GetBytes(json.Replace("\"Teaching\":false", "\"Arguments\":\"do not journal\"")),
            Encoding.UTF8.GetBytes(json.Replace("\"memory\"", "\"skills\"")),
            Encoding.UTF8.GetBytes(json.Replace(new string('a', 64), "bad-identity")),
            Encoding.UTF8.GetBytes(json.Replace("\"user\"", "\"/profile/USER.md\"")),
            Plan("memory"), Plan("memory", new Image("memories/USER.md", null, null)),
            Plan("memory", new Image("memories/USER.md", null, [0xff, 0xfe, 0x41])),
            Plan("memory", new Image("memories/USER.md", [0], "note"u8.ToArray())),
            Plan("memory", new Image("memories/user.md", null, [1, 2, 3])),
            Plan("memory", new Image("memories/USER.md", null, [65]), new Image("memories/user.md", null, [66])),
            Plan("memory", new Image("memories/É.md", null, [65]), new Image("memories/E\u0301.md", null, [66]))
        ];
        foreach (var bytes in malformed)
            Assert.Throws<InvalidDataException>(() => _store.StageLibraryItem(_id, "chat", _memory, bytes));
        Assert.Empty(_store.LibraryItems(includeSettled: true));
    }

    private static byte[] Bundle(int count, int size, int last = -1)
    {
        var image = Encoding.UTF8.GetBytes(new string('x', size));
        var files = Enumerable.Range(0, count).Select(i => new Image($"skills/sample/{i}.md", null,
            i == count - 1 && last >= 0 ? Encoding.UTF8.GetBytes(new string('y', last)) : image)).ToArray();
        return Plan("skills", files);
    }

    [Fact]
    public void BothImagesEveryFileAndTheAggregateProfileBudgetAreBounded()
    {
        const int fileLimit = 256 * 1024;
        var mode = _store.SetLibraryMode(_store.GetLibraryMode("skills"), true);
        LibraryItem Add(byte[] bytes) => _store.StageLibraryItem(_id, "learn", mode, bytes);
        Assert.Throws<InvalidDataException>(() => Add(Bundle(65, 1)));
        Assert.Throws<InvalidDataException>(() => Add(Bundle(1, fileLimit + 1)));
        Assert.Throws<InvalidDataException>(() => Add(Bundle(5, fileLimit, 1)));
        var full = Encoding.UTF8.GetBytes(new string('a', fileLimit));
        Assert.Throws<InvalidDataException>(() => Add(Plan("skills",
            new Image("skills/sample/one.md", full, full), new Image("skills/sample/two.md", full, full),
            new Image("skills/sample/three.md", full, null))));
        var small = Add(Bundle(64, 1));
        var bytes = Bundle(4, fileLimit);
        int fit = (16 * 1024 * 1024 - small.Bytes) / bytes.Length;
        var entries = Enumerable.Range(0, fit).Select(_ => Add(bytes)).ToList();
        Assert.Throws<InvalidOperationException>(() => Add(bytes));
        Assert.Equal(fit + 1, _peer.LibraryItems().Count);
        Assert.Equal(bytes, _peer.ReadLibraryItem(entries[^1].Id)!.Payload.ToArray());
        _peer.RejectLibraryItem(_peer.ReadLibraryItem(entries[0].Id)!);
        Assert.Equal(bytes.Length, Add(bytes).Bytes);
        Assert.True(_store.LibraryItems().Sum(x => x.Bytes) <= 16 * 1024 * 1024);
    }

    [Fact]
    public void RetentionOnlyTrimsSettledMetadataAndAllActiveStatesCountAcrossAreas()
    {
        var mode = _store.SetLibraryMode(_store.GetLibraryMode("skills"), true);
        var first = Stage();
        var second = Stage();
        var third = Stage();
        using var abandoned = _store.ClaimLibraryItem(_store.ReadLibraryItem(first.Id)!);
        abandoned.Dispose();
        using var live = _store.ClaimLibraryItem(_store.ReadLibraryItem(second.Id)!);
        for (int i = 3; i < 64; i++) Stage();
        Assert.Equal(64, _peer.LibraryItems().Count);
        Assert.Equal(LibraryStatus.Interrupted, _peer.ReadLibraryItem(first.Id)!.Item.Status);
        Assert.Throws<InvalidOperationException>(() => _store.StageLibraryItem(_id, "learn", mode, Bundle(1, 1)));
        _peer.RejectLibraryItem(_peer.ReadLibraryItem(third.Id)!);
        using var other = new SessionStore(Database, "other");
        var otherItem = other.StageLibraryItem(other.Create().Id, "chat",
            other.SetLibraryMode(other.GetLibraryMode("memory"), true), Notes());
        other.RejectLibraryItem(other.ReadLibraryItem(otherItem.Id)!);
        for (int i = 0; i < 101; ++i)
        {
            var next = _store.StageLibraryItem(_id, "review", mode, Bundle(1, 1));
            _peer.RejectLibraryItem(_peer.ReadLibraryItem(next.Id)!);
        }
        Assert.Null(_peer.ReadLibraryItem(third.Id));
        Assert.Equal(63, _store.LibraryItems().Count);
        var all = _store.LibraryItems(includeSettled: true);
        Assert.Equal(163, all.Count);
        Assert.All(all.Skip(63), item =>
        {
            Assert.Equal(0, item.Bytes);
            Assert.Equal(LibraryStatus.Rejected, item.Status);
        });
        Assert.Equal(LibraryStatus.Interrupted, all[0].Status);
        Assert.Equal(LibraryStatus.Applying, all[1].Status);
        Assert.Single(other.LibraryItems(includeSettled: true));
        Assert.Equal(LibraryStatus.Applied, _store.FinishLibraryItem(live, LibraryStatus.Applied).Status);
    }
}
