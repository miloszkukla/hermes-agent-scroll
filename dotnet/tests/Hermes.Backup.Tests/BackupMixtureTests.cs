using System.IO.Compression;
using System.Text;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Theory]
    [InlineData("missing usage")]
    [InlineData("bad provenance")]
    [InlineData("incomplete schema")]
    public void Ambiguous_mixture_records_cannot_be_published_as_clean_receipts(string corruption)
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        string id = store.Create("Question").Id;
        var answer = store.Append(id, new("assistant", "regular reply"));
        var run = Guid.NewGuid().ToString("N");
        Execute(source.SessionsPath, corruption switch
        {
            "bad provenance" => $"INSERT INTO mixture_prompts VALUES({answer.Sequence})",
            "incomplete schema" => "DROP TABLE mixture_prompts",
            _ => $"""
                INSERT INTO mixture_runs VALUES('{run}','{id}',2,1,0,NULL);
                INSERT INTO mixture_requests VALUES('{run}',0,'','','first',1,0,NULL,NULL,NULL)
                """
        });
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(source, Archive, Token));
        Assert.False(File.Exists(Archive));
        Assert.Equal("regular reply", Assert.Single(store.Messages(id)).Content);
    }

    [Fact]
    public void Mixture_usage_and_provenance_round_trip_without_private_route_details_or_cross_profile_rows()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var id = store.Create("Mixture").Id;
        var rows = store.AppendBatch(id, [new("user", "/literal prompt"), new("assistant", "final answer")]);
        var now = DateTimeOffset.UtcNow;
        foreach (var model in new[] { "first", "second", "aggregate" })
            store.AddUsage(id, model == "first" ? 7 : 0, model == "first" ? 3 : 0, model, timestamp: now);
        using var other = new SessionStore(source.SessionsPath, "elsewhere");
        var hidden = other.Create("Different profile").Id;
        var run = Guid.NewGuid().ToString("N");
        string identity = new('a', 64);
        Execute(source.SessionsPath, $"""
            INSERT INTO mixture_runs VALUES('{run}','{id}',2,{now.UtcTicks},1,{now.UtcTicks});
            INSERT INTO mixture_runs VALUES('{Guid.NewGuid():N}','{hidden}',2,{now.UtcTicks},0,NULL);
            INSERT INTO mixture_requests VALUES
                ('{run}',0,'{identity}','https://private.invalid','first',{now.UtcTicks},1,7,3,0),
                ('{run}',1,'{identity}','https://private.invalid','second',{now.UtcTicks},1,NULL,NULL,NULL),
                ('{run}',2,'{identity}','https://private.invalid','aggregate',{now.UtcTicks},1,0,0,0);
            INSERT INTO mixture_prompts VALUES({rows[0].Sequence});
            """);
        var branch = store.Branch(id);
        ProfileBackup.Create(ProfileBackup.Preview(source, Archive, Token), Token);
        using (var zip = ZipFile.OpenRead(Archive))
        {
            using var file = zip.GetEntry("conversations.db")!.Open();
            using var bytes = new MemoryStream();
            file.CopyTo(bytes);
            string raw = Encoding.Latin1.GetString(bytes.ToArray());
            Assert.DoesNotContain("private.invalid", raw);
            Assert.DoesNotContain(identity, raw);
            Assert.DoesNotContain(hidden, raw);
        }
        var restored = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        using var copy = new SessionStore(restored.SessionsPath, restored.Name);
        var receipt = Assert.Single(copy.Mixtures(id));
        Assert.Equal(MixtureStatus.Completed, receipt.Status);
        Assert.Equal(3, receipt.Requests.Count);
        Assert.All(receipt.Requests, request =>
        {
            Assert.Empty(request.RouteId);
            Assert.Empty(request.Origin);
        });
        Assert.Null(receipt.Requests[1].Usage);
        Assert.Equal(new TokenUsage(0, 0), receipt.Requests[2].Usage);
        Assert.Equal(3, copy.Usage().Requests);
        Assert.Equal(1, copy.Usage().UnknownUsageRequests);
        Assert.Equal(new TokenUsage(7, 3), copy.Usage().Totals);
        Assert.True(copy.IsMixturePrompt(id, rows[0].Sequence));
        Assert.Equal("/moa -- /literal prompt", copy.SelectPrompt(branch.Id, -1, Token).EditText);
        Assert.Null(copy.Get(hidden));
        Assert.Empty(copy.Mixtures(branch.Id));
        Assert.Equal("https://private.invalid", Assert.Single(store.Mixtures(id)).Requests[0].Origin);
    }
}
