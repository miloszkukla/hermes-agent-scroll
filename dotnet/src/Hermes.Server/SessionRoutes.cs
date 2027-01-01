using Hermes.Application;
using Hermes.Core;
using Hermes.SessionServer;
using Hermes.Storage;

namespace Hermes.Server;

internal static class SessionRoutes
{
    internal static void Map(WebApplication app, AgentHost host, ApiSessionRegistry registry, TurnService turns)
    {
        app.MapGet("/api/sessions", context =>
        {
            int limit = context.Number("limit", 50, 1, 200);
            int offset = context.Number("offset", 0, 0, int.MaxValue);
            string title = context.Request.Query["title"].ToString();
            string source = context.Request.Query["source"].ToString();
            var matches = registry.List(context.Flag("archived"), int.MaxValue)
                .Where(x => x.Workspace == null && source is "" or "api_server" &&
                    x.Title.Contains(title, StringComparison.OrdinalIgnoreCase))
                .Skip(offset).Take(limit + 1).ToArray();
            return context.Response.WriteAsJsonAsync(new
            {
                @object = "list", data = matches.Take(limit).Select(Project), limit, offset,
                has_more = matches.Length > limit
            });
        });

        app.MapPost("/api/sessions", async context =>
        {
            var body = await context.BodyAsync(optional: true);
            body.AllowOnly("title", "model", "system_prompt");
            string? instructions = body.String("system_prompt", 1_000_000);
            if (body.String("model") is { } model && model != HermesApi.Model && model != host.Settings.Model)
                throw new ApiError("Only the configured model is available.");
            var session = registry.Create(body.String("title"));
            try
            {
                turns.SetInstructions(session.Id, instructions ?? "");
            }
            catch
            {
                registry.Delete(session.Id);
                throw;
            }
            context.Response.StatusCode = 201;
            await SendAsync(context, session);
        });

        app.MapGet("/api/sessions/{id}", context => SendAsync(context, turns.Session(context.Route())));
        app.MapPost("/api/sessions/{id}/model", async context =>
        {
            var chat = turns.Session(context.Route());
            var body = await context.BodyAsync();
            body.AllowOnly("model", "provider", "require_model_lock");
            string? model = body.String("model");
            string configured = host.Settings.Model;
            if (string.IsNullOrWhiteSpace(configured) || (model != HermesApi.Model && model != configured) ||
                body.String("provider") is not (null or "hermes"))
                throw new ApiError("Only the configured model is available.");
            registry.Update(chat.Id, null, null, null, model: configured);
            await context.Response.WriteAsJsonAsync(new
            {
                @object = "hermes.session.model_lock", session_id = chat.Id,
                runtime = new { provider = "hermes", model = HermesApi.Model, route_source = "global", model_lock = "accepted" }
            });
        });
        app.MapPatch("/api/sessions/{id}", async context =>
        {
            var chat = turns.Session(context.Route());
            var body = await context.BodyAsync();
            body.AllowOnly("title", "pinned", "archived");
            string? title = body.String("title");
            bool? pinned = body.Boolean("pinned");
            bool? archived = body.Boolean("archived");
            if (title == null && pinned == null && archived == null) throw new ApiError("No changes were supplied.");
            await SendAsync(context, registry.Update(chat.Id, title, pinned, archived));
        });
        app.MapDelete("/api/sessions/{id}", context =>
        {
            string id = context.Route();
            turns.DeleteSession(id);
            return context.Response.WriteAsJsonAsync(new { @object = "hermes.session.deleted", id, deleted = true });
        });
        app.MapPost("/api/sessions/{id}/fork", async context =>
        {
            var chat = turns.Session(context.Route());
            var body = await context.BodyAsync(optional: true);
            body.AllowOnly("title", "through_message_id");
            long? through = null;
            if (!body.Field("through_message_id").Empty())
            {
                var field = body.Field("through_message_id");
                if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long messageId) || messageId <= 0 ||
                    !Visible(host.Store.Messages(chat.Id)).Any(m => m.Sequence == messageId))
                    throw new ApiError("Invalid message boundary.");
                through = messageId;
            }
            string? title = body.String("title");
            if (title?.EnumerateRunes().Count() > 100) throw new ApiError("The title is too long.");
            var fork = registry.Branch(chat.Id, through, title);
            context.Response.StatusCode = 201;
            await SendAsync(context, fork);
        });

        app.MapGet("/api/sessions/{id}/messages", context =>
        {
            string id = turns.Session(context.Route()).Id;
            int limit = context.Number("limit", 500, 1, 500);
            int offset = context.Number("offset", 0, 0, int.MaxValue);
            bool images = context.Flag("inline_images");
            string order = context.Request.Query["order"].ToString();
            if (order == "") order = context.Request.Query.ContainsKey("limit") ? "oldest" : "latest";
            if (order is not ("oldest" or "latest")) throw new ApiError("Order must be oldest or latest.");
            var rows = context.Flag("include_compacted") ? host.Store.Messages(id) : host.Store.VisibleActiveMessages(id);
            var all = Visible(rows);
            var page = (order == "latest" ? all.Reverse() : all).Skip(offset).Take(limit + 1).ToArray();
            var data = page.Take(limit);
            if (order == "latest") data = data.Reverse();
            return context.Response.WriteAsJsonAsync(new
            {
                @object = "list", session_id = id, data = data.Select(m => Message(m, id, images)),
                pagination = new { limit, offset, order, returned = Math.Min(page.Length, limit), has_more = page.Length > limit }
            });
        });
        app.MapGet("/api/sessions/{id}/messages/{mid}", context =>
        {
            string id = turns.Session(context.Route()).Id;
            if (!long.TryParse(context.Route("mid"), out long sequence)) throw ApiError.Missing("Message");
            var row = Visible(host.Store.Messages(id)).FirstOrDefault(m => m.Sequence == sequence)
                ?? throw ApiError.Missing("Message");
            return context.Response.WriteAsJsonAsync(new
            {
                @object = "hermes.message", session_id = id, data = Message(row, id, context.Flag("inline_images"))
            });
        });
    }

    private static Task SendAsync(HttpContext context, SessionInfo session)
    {
        context.Response.Headers["X-Hermes-Session-Id"] = session.Id;
        return context.Response.WriteAsJsonAsync(new { @object = "hermes.session", session = Project(session) });
    }

    private static object Project(SessionInfo chat) => new
    {
        chat.Id, source = "api_server", model = HermesApi.Model, chat.Title,
        started_at = chat.CreatedAt.ToUnixTimeSeconds(), last_active = chat.UpdatedAt.ToUnixTimeSeconds(),
        message_count = chat.MessageCount, input_tokens = chat.InputTokens, output_tokens = chat.OutputTokens,
        parent_session_id = chat.ParentId, chat.Pinned, chat.Archived
    };

    private static IEnumerable<ChatMessage> Visible(IReadOnlyList<ChatMessage> rows) =>
        rows.Where(m => m.Role is "user" or "assistant");

    private static object Message(ChatMessage message, string session, bool inline) => new
    {
        id = message.Sequence, session_id = session, message.Role, message.Content, is_error = message.IsError,
        timestamp = message.Timestamp?.ToUnixTimeSeconds(),
        attachments = message.Attachments?.Select(a => new
        {
            a.Name, media_type = a.MediaType,
            data = inline && a.MediaType.StartsWith("image/", StringComparison.Ordinal) ?
                $"data:{a.MediaType};base64,{a.DataBase64}" : null
        })
    };
}
