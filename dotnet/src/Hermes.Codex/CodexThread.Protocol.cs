using System.Text.Json;

namespace Hermes.Codex;

internal sealed partial class CodexThread
{
    private static string AcknowledgedThread(JsonElement result, string model)
    {
        Require(Is(result, "model", model) && Is(result, "modelProvider", "openai") && Is(result, "cwd", "/work") &&
            Is(result, "approvalPolicy", "never") && Is(result, "approvalsReviewer", "user") &&
            Has(result, "isolatedDynamicTools", JsonValueKind.True) &&
            Empty(result, "runtimeWorkspaceRoots") && Empty(result, "instructionSources") &&
            Missing(result, "serviceTier") && Missing(result, "error"));
        Require(!result.TryGetProperty("multiAgentMode", out _) || Is(result, "multiAgentMode", "explicitRequestOnly"));
        Require(!result.TryGetProperty("disabledPluginIds", out _) || Empty(result, "disabledPluginIds"));
        var policy = Object(result, "sandbox");
        Require(Is(policy, "type", "readOnly") && Has(policy, "networkAccess", JsonValueKind.False));
        foreach (var field in policy.EnumerateObject()) Require(field.Name is "type" or "networkAccess");
        Require(Missing(result, "activePermissionProfile"));

        // A server adding new startup policy fields needs explicit support before we trust the result.
        foreach (var field in result.EnumerateObject())
            Require(field.Name is "activePermissionProfile" or "approvalPolicy" or "approvalsReviewer" or "cwd" or
                "disabledPluginIds" or "instructionSources" or "isolatedDynamicTools" or "model" or "modelProvider" or
                "multiAgentMode" or "reasoningEffort" or "runtimeWorkspaceRoots" or "sandbox" or "serviceTier" or "thread");
        return CheckThread(Object(result, "thread"), model);
    }

    private static string CheckThread(JsonElement thread, string model)
    {
        string id = Id(thread, "id");
        Require(Is(thread, "model", model) && Is(thread, "modelProvider", "openai") && Is(thread, "cwd", "/work") &&
            Has(thread, "ephemeral", JsonValueKind.True) && Empty(thread, "environments") && Empty(thread, "turns") &&
            Idle(Object(thread, "status")));
        Require(!thread.TryGetProperty("preview", out _) || Is(thread, "preview", ""));
        Require(!thread.TryGetProperty("sessionId", out _) || Is(thread, "sessionId", id));
        Require(!thread.TryGetProperty("canAcceptDirectInput", out _) || Has(thread, "canAcceptDirectInput", JsonValueKind.True));
        Require(!thread.TryGetProperty("source", out var source) ||
            source.ValueKind == JsonValueKind.String && source.GetString() is "appServer" or "vscode" or "cli");

        foreach (var field in thread.EnumerateObject())
        {
            switch (field.Name)
            {
                case "agentNickname" or "agentRole" or "attachedToThreadId" or "forkedFromId" or "parentThreadId" or
                    "extra" or "gitInfo" or "name" or "path" or "projectId" or "threadSource":
                    Require(field.Value.ValueKind == JsonValueKind.Null);
                    break;
                case "daybreakEnabled" or "daybreakProgramPropagationEnrolled":
                    Require(field.Value.ValueKind is JsonValueKind.False or JsonValueKind.Null);
                    break;
                case "canAcceptDirectInput" or "cliVersion" or "createdAt" or "cwd" or "environments" or "ephemeral" or
                    "historyMode" or "id" or "model" or "modelProvider" or "originator" or "preview" or "reasoningEffort" or
                    "recencyAt" or "section" or "sectionEnteredAt" or "sessionId" or "source" or "status" or "turns" or "updatedAt":
                    break;
                default:
                    throw new InvalidDataException();
            }
        }
        return id;
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    private static bool Idle(JsonElement status) =>
        Is(status, "type", "idle") && (!status.TryGetProperty("activeFlags", out _) || Empty(status, "activeFlags"));

    private static bool Has(JsonElement obj, string name, JsonValueKind kind) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == kind;

    private static bool Is(JsonElement obj, string name, string expected) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);

    private static bool Empty(JsonElement obj, string name) =>
        Has(obj, name, JsonValueKind.Array) && obj.GetProperty(name).GetArrayLength() == 0;

    private static bool Missing(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null);

    private static JsonElement Object(JsonElement obj, string name)
    {
        Require(Has(obj, name, JsonValueKind.Object));
        return obj.GetProperty(name);
    }

    private static string Id(JsonElement obj, string name)
    {
        string id = obj.GetProperty(name).GetString() ?? "";
        Require(id.Length is > 0 and <= 256 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'));
        return id;
    }
}
