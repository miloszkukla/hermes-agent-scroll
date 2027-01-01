using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Context;

namespace Hermes.Gateway.Tests;

public sealed class ContextBreakdownTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;

    // Wire shapes recorded from an isolated main-branch owner before and after a synthetic turn.
    const string Cold = """
        {"categories":[],"estimated_total":0,"context_max":0,"context_percent":0,"context_used":0,
         "context_estimated":false,"context_source":"provider_usage","model":"","prompt_cache":null}
        """;
    const string Warm = """
        {"categories":[
           {"color":"var(--context-usage-system)","id":"system_prompt","label":"System prompt","tokens":3172},
           {"color":"var(--context-usage-tools)","id":"tool_definitions","label":"Tool definitions","tokens":8393},
           {"color":"var(--context-usage-subagents)","id":"subagent_definitions","label":"Subagent definitions","tokens":1130},
           {"color":"var(--context-usage-conversation)","id":"conversation","label":"Conversation","tokens":62}],
         "estimated_total":12757,"context_max":64000,"context_percent":20,"context_used":12757,
         "context_source":"local_estimate","context_estimated":true,"model":"mock-model","prompt_cache":null,
         "prompt_cache_miss":{"scope":"main","observed":"unreported","requests":1,"expected":0,"surprises":0,
         "recached_tokens":0,"written_tokens":0,"writes_unknown":0,"last":null,"children":null}}
        """;

    static async Task<ContextBreakdown> Read(GatewayClient client, Peer peer, object report)
    {
        var call = client.ContextBreakdownAsync("chat", Token);
        var request = await peer.RequestAsync("session.context_breakdown");
        var parameter = Assert.Single(request.Params.EnumerateObject());
        Assert.Equal("session_id", parameter.Name);
        Assert.Equal("chat", parameter.Value.GetString());
        await peer.ResultAsync(request, report);
        return await call;
    }

    [Fact]
    public async Task CanonicalEmptyAndWarmResponsesUseLocalLabelsAndKeepProviderReadingsSeparate()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        var cold = await Read(client, peer, JsonNode.Parse(Cold)!);
        Assert.Empty(cold.Categories);
        Assert.Equal(0, cold.ContextMax);
        Assert.False(cold.HasBudgetDetails);
        var fixture = JsonNode.Parse(Warm)!;
        var warm = await Read(client, peer, fixture);
        Assert.Equal(12757, warm.EstimatedTotal);
        Assert.Equal(64000, warm.ContextMax);
        Assert.Equal(20, warm.ContextPercent);
        Assert.True(warm.ContextEstimated);
        Assert.False(warm.HasBudgetDetails);
        Assert.Equal(4, warm.Categories.Count);
        Assert.Equal(ContextBreakdown.Category("tool_definitions", 8393), warm.Categories[1]);
        fixture["context_used"] = 11000;
        fixture["context_percent"] = 17;
        fixture["context_source"] = "provider_usage_plus_estimate";
        fixture["model"] = "private-model";
        fixture["categories"]![0]!["label"] = "private-label";
        fixture["categories"]![0]!["color"] = "private-css";
        fixture["context_files"] = new JsonArray(new JsonObject { ["path"] = "/private-file" });
        var mixed = await Read(client, peer, fixture);
        Assert.Equal(12757, mixed.EstimatedTotal);
        Assert.Equal(11000, mixed.ContextUsed);
        Assert.Equal("provider_usage_plus_estimate", mixed.ContextSource);
        Assert.Equal(ContextBreakdown.Category("system_prompt", 3172), mixed.Categories[0]);
        Assert.DoesNotContain("private-", JsonSerializer.Serialize(mixed));
    }

    [Fact]
    public async Task InvalidOrMisdirectedReportsNeverReplaceAnAuthorizedReading()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        Action<JsonNode>[] corrupt =
        [
            j => j["session_id"] = "other", j => j["profile_id"] = "private-other",
            j => j["context_used"] = 64001, j => j["context_max"] = -1,
            j => j["context_percent"] = 101, j => j["context_percent"] = "0.5",
            j => j["estimated_total"] = 1, j => j["context_estimated"] = 1,
            j => j["context_source"] = "private-source", j => j["categories"] = null,
            j => j["categories"]![0]!["id"] = "private-id", j => j["categories"]![0]!["id"] = "conversation",
            j => j["categories"]![0]!["tokens"] = -1, j => j["categories"]![0]!["tokens"] = 2147483648L,
            j => { j["categories"]![0]!["tokens"] = int.MaxValue; j["estimated_total"] = int.MaxValue; },
            j => j["categories"]![0]!["label"] = new string('x', 257), j => j["budget"] = new JsonObject(),
            j => j["categories"] = JsonSerializer.SerializeToNode(Enumerable.Repeat(1, 1000))
        ];
        foreach (var defect in corrupt)
        {
            var input = JsonNode.Parse(Warm)!;
            defect(input);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => Read(client, peer, input));
            Assert.DoesNotContain("private-", error.Message);
        }
        var duplicate = JsonSerializer.Deserialize<JsonElement>(Cold.Replace("\"context_used\":0", "\"context_used\":1,\"context_used\":0"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(client, peer, duplicate));
        Assert.Equal(12757, (await Read(client, peer, JsonNode.Parse(Warm)!)).ContextUsed);
    }

    [Fact]
    public async Task BudgetDetailsRequireNegotiationAndAgreeWithTheMeterAndCategories()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var fixture = JsonNode.Parse(Warm)!;
        fixture["budget"] = JsonSerializer.SerializeToNode(new
        {
            output_reserve = 4096, input_window = 59904, headroom = 47147, threshold = 50000,
            tool_tokens = 9523, tool_count = 17, active_messages = 2, visible_messages = 2, compressions = 0,
            compacted_messages = 0, threshold_reached = false, over_budget = false,
            dynamic_tools_excluded = false, prompt_estimated = false
        });
        var initial = await server.ConnectAsync(client);
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(client, initial, fixture));
        var reconnect = client.ReconnectAsync("fresh-ticket", Token);
        var peer = await server.HandshakeAsync("fresh-ticket", contextBudget: true);
        await reconnect;
        var native = await Read(client, peer, fixture);
        Assert.True(native.HasBudgetDetails);
        Assert.Equal(47147, native.Headroom);
        Assert.Equal(9523, native.ToolTokens);
        Assert.Equal(19.9, native.ContextPercent);
        Action<JsonNode>[] corrupt =
        [
            j => j["output_reserve"] = int.MaxValue, j => j["headroom"] = 0,
            j => j["threshold"] = 0, j => j["threshold_reached"] = true, j => j["over_budget"] = true,
            j => j["tool_count"] = 99999, j => j["tool_tokens"] = 0, j => j["active_messages"] = -1,
            j => j["prompt_estimated"] = null, j => j["compacted_messages"] = "0"
        ];
        foreach (var defect in corrupt)
        {
            var input = fixture.DeepClone();
            defect(input["budget"]!);
            await Assert.ThrowsAsync<InvalidDataException>(() => Read(client, peer, input));
        }
    }

    [Fact]
    public async Task CancellationDiscardsLateContextRepliesAndPreservesTheConnection()
    {
        await using var server = await TestGateway.StartAsync();
        await using var client = new GatewayClient();
        var peer = await server.ConnectAsync(client);
        foreach (var id in new[] { "", " ", "id\n", new string('x', 257) })
            await Assert.ThrowsAsync<ArgumentException>(() => client.ContextBreakdownAsync(id, Token));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var call = client.ContextBreakdownAsync("chat", cancel.Token);
        var request = await peer.RequestAsync("session.context_breakdown");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await peer.ResultAsync(request, JsonNode.Parse(Warm)!);
        var current = await Read(client, peer, JsonNode.Parse(Cold)!);
        Assert.Empty(current.Categories);
        Assert.True(client.IsConnected);
    }
}
