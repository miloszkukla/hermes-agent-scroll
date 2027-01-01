using System.Text.Json;
using Hermes.Core;
using Microsoft.Data.Sqlite;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public void SessionReportUsesRecordedCountersAndKeepsHistoricalAttributionUnknown()
    {
        var id = _host.Store.ImportJson("""
            {"id":"old","title":"private title","model":"historical","input_tokens":8,"output_tokens":7,"messages":[]}
            """).Id;
        File.WriteAllText(UsagePricing.FilePath(_profile), """
            {"models":{"historical":{"input":10000,"output":10000},"current":{"input":10,"output":10}}}
            """);
        var old = _host.InspectSession(id, null, null, Token);
        Assert.Equal(0, old.Requests);
        Assert.Equal(15m, old.Total);
        Assert.Equal("Unpriced", old.Cost);
        Assert.Contains(old.Notes, line => line.Contains("without request dates"));
        Assert.Null(Assert.Single(old.Models).Model);
        _host.Store.AddUsage(id, 500, 500, "current");
        var now = _host.InspectSession(id, null, null, Token);
        Assert.Equal(1, now.Requests);
        Assert.Equal(1015m, now.Total);
        Assert.Equal("~$0.01 · partial", now.Cost);
        Assert.DoesNotContain("private title", JsonSerializer.Serialize(now));
        Assert.Empty(_routes);
    }

    [Fact]
    public void SessionReportWithholdsPathsSecretsDraftsAndTranscriptAndSurvivesInvalidRates()
    {
        const string key = "temporary-provider-token";
        _host.ConfigureTemporary(_host.Settings, key);
        var store = _host.Store;
        var id = _host.CreateChat("sensitive subject").Id;
        store.Append(id, new("user", "sensitive conversation"));
        store.Append(id, new("assistant", "sensitive answer", Reasoning: "sensitive reasoning"));
        store.SaveDraft(id, "sensitive draft");
        store.AddUsage(id, 80, 10, key);
        store.AddTierUsage(id, "/sensitive/model.gguf", new TokenUsage(8, 2) { Tier = new("priority", null, true) });
        File.WriteAllText(UsagePricing.FilePath(_profile), "invalid private rates");
        var before = store.Get(id);
        var report = _host.InspectSession(id, null, key, Token);
        Assert.Equal("Unpriced", report.Cost);
        Assert.Contains(report.Notes, note => note.Contains("Cost unavailable"));
        Assert.Equal(1, report.UnknownRequests);
        Assert.Equal(100m, report.Total);
        Assert.True(report.Context?.ContextEstimated);
        string rendered = JsonSerializer.Serialize(report);
        foreach (string forbidden in new[] { "sensitive", key, _profile.Home, _host.Settings.BaseUrl, "invalid private rates" })
            Assert.DoesNotContain(forbidden, rendered);
        Assert.Equal(before, store.Get(id));
        Assert.Empty(_routes);
    }

    [Fact]
    public void SessionReportInactiveLocalModelNeverBorrowsACloudLimitOrPrice()
    {
        var id = _host.CreateChat("Local model").Id;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = _profile.SessionsPath, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE session_routes SET origin='Local GGUF · original-model' WHERE session_id=$id";
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        _host.Store.AddUsage(id, 1000, 1000, "local");
        File.WriteAllText(UsagePricing.FilePath(_profile), """{"models":{"local":{"input":1000,"output":1000}}}""");
        var report = _host.InspectSession(id, null, null, Token);
        Assert.Equal(2000m, report.Total);
        Assert.Equal("Unpriced", report.Cost);
        Assert.Null(report.Context);
        Assert.Throws<InvalidOperationException>(() => _host.PrivateContext(id, Token));
        Assert.Empty(_routes);
    }

    [Fact]
    public void SessionReportCancelledAndApiReadsRemainPrivate()
    {
        string id = _host.Store.Create("api", apiManaged: true).Id;
        Assert.Throws<KeyNotFoundException>(() => _host.InspectSession(id, null, null, Token));
        Assert.Throws<KeyNotFoundException>(() => _host.PrivateContext(id, Token));
        Assert.Throws<OperationCanceledException>(() => _host.InspectSession(null, _workspace, null, new(true)));
        Assert.Empty(_routes);
    }
}
