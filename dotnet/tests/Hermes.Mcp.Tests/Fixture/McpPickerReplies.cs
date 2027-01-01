using System.Text.Json;

namespace Hermes.Mcp.Fixture;

public static partial class FakeServer
{
    private static async Task<bool> PickerReplyAsync(JsonElement request, string mode)
    {
        if (!request.TryGetProperty("id", out var id)) return false;
        request.TryGetProperty("params", out var args);
        Task Write(object message) => Console.Out.WriteLineAsync(JsonSerializer.Serialize(message));
        Task Result(object result) => Write(new { jsonrpc = "2.0", id, result });
        switch (request.GetProperty("method").GetString())
        {
            case "initialize":
                await Result(new
                {
                    protocolVersion = args.GetProperty("protocolVersion").GetString(),
                    capabilities = new { tools = new { listChanged = true }, logging = new { } },
                    serverInfo = new { name = "fixture", version = "1" }
                });
                return true;
            case "tools/list":
                object Tool(string name) => new
                {
                    name, description = "picker-private-description", inputSchema = new { type = "object" }
                };
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("cursor", out var cursor) &&
                    cursor.ValueKind == JsonValueKind.String)
                {
                    await Result(new { tools = new[] { Tool("details") } });
                    return true;
                }
                await Write(new
                {
                    jsonrpc = "2.0", method = "notifications/message",
                    @params = new { level = "warning", data = "picker-private-notice" }
                });
                if (mode == "change")
                    await Write(new { jsonrpc = "2.0", method = "notifications/tools/list_changed", @params = new { } });
                await Result(new { tools = new[] { Tool("echo-value") }, nextCursor = "second" });
                return true;
            default:
                return false;
        }
    }
}
