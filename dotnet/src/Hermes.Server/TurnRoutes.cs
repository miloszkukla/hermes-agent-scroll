namespace Hermes.Server;

internal static class TurnRoutes
{
    internal static void Map(WebApplication app, TurnService turns, Action ensureRunning)
    {
        app.MapPost("/v1/chat/completions", context => SubmitAsync(context, turns, TurnKind.Chat));
        app.MapPost("/api/sessions/{id}/chat", context => SubmitAsync(context, turns, TurnKind.Session));
        app.MapPost("/api/sessions/{id}/chat/stream", context => SubmitAsync(context, turns, TurnKind.Session, true));
        app.MapPost("/v1/responses", context => SubmitAsync(context, turns, TurnKind.Response));
        app.MapGet("/v1/responses/{id}", context =>
            context.Response.WriteAsJsonAsync(Response(turns.Find(context.Route(), TurnKind.Response).Snapshot())));
        app.MapDelete("/v1/responses/{id}", context =>
        {
            string id = context.Route();
            turns.DeleteResponse(id);
            return context.Response.WriteAsJsonAsync(new { id, @object = "response.deleted", deleted = true });
        });
        app.MapPost("/v1/runs", context => SubmitAsync(context, turns, TurnKind.Run));
        app.MapGet("/v1/runs/{id}", context =>
            context.Response.WriteAsJsonAsync(Run(turns.Find(context.Route(), TurnKind.Run).Snapshot())));
        app.MapGet("/v1/runs/{id}/events", context =>
            new TurnStream(context, turns.Find(context.Route(), TurnKind.Run), asRun: true).SendAsync());
        app.MapPost("/v1/runs/{id}/steer", async context =>
        {
            string? key = context.Header("Idempotency-Key", 255);
            if (key?.Contains(' ') == true) throw new ApiError("Invalid Idempotency-Key header.");
            var input = SteerText(await context.BodyAsync());
            var turn = turns.Find(context.Route(), TurnKind.Run);
            if (turns.Steer(turn, input, key, ensureRunning)) context.Response.Headers["Idempotency-Replayed"] = "true";
            await context.Response.WriteAsJsonAsync(new
            {
                @object = "hermes.run.steer", run_id = turn.Initial.Id, accepted = true
            });
        });
        app.MapPost("/v1/runs/{id}/stop", context =>
            context.Response.WriteAsJsonAsync(Run(turns.Stop(context.Route(), withdraw: false))));
        app.MapPost("/v1/runs/{id}/cancel", context =>
            context.Response.WriteAsJsonAsync(Run(turns.Stop(context.Route(), withdraw: true))));
    }

    private static string SteerText(JsonElement body)
    {
        const int limit = 262144;
        static ApiError Invalid() => new("Provide one non-empty text input, message or text field.", 400, "invalid_steer_input");
        body.AllowOnly("input", "message", "text");
        var fields = body.EnumerateObject().ToArray();
        if (fields.Length != 1) throw Invalid();
        var field = fields[0];
        string? text;
        if (field.Value.ValueKind == JsonValueKind.Array)
        {
            var builder = new System.Text.StringBuilder();
            foreach (var part in field.Value.EnumerateArray())
            {
                if (part.String("type") is not ("text" or "input_text")) throw Invalid();
                part.AllowOnly("type", "text");
                builder.Append(part.String("text", limit - builder.Length) ?? throw Invalid());
            }
            text = builder.ToString();
        }
        else text = body.String(field.Name, limit);
        return string.IsNullOrWhiteSpace(text) ? throw Invalid() : text.Trim();
    }

    private static async Task SubmitAsync(HttpContext context, TurnService turns, TurnKind kind, bool stream = false)
    {
        var input = await TurnInput.ReadAsync(context, kind, stream);
        var (turn, replayed) = turns.Start(input, context.RequestAborted);
        var response = context.Response;
        response.Headers["X-Hermes-Session-Id"] = turn.Initial.Session;
        if (kind == TurnKind.Run || (kind == TurnKind.Session && input.Stream))
            response.Headers["X-Hermes-Run-Id"] = turn.Initial.Id;
        if (context.Request.Headers.TryGetValue("X-Hermes-Session-Key", out var key))
            response.Headers["X-Hermes-Session-Key"] = key;
        if (replayed) response.Headers["Idempotency-Replayed"] = "true";

        if (kind == TurnKind.Run)
        {
            response.StatusCode = 202;
            var admitted = turn.Initial;
            var receipt = new Dictionary<string, object?>
            {
                ["run_id"] = admitted.Id, ["status"] = replayed ? turn.Snapshot().PublicStatus : "started",
                ["session_id"] = admitted.Session, ["replayed"] = replayed
            };
            if (admitted.Delivery != null) receipt["delivery"] = admitted.Delivery;
            await response.WriteAsJsonAsync(receipt);
            return;
        }
        if (input.Stream)
        {
            await new TurnStream(context, turn).SendAsync(input.Prompt.Content);
            return;
        }

        var state = await turn.Completion.WaitAsync(context.RequestAborted);
        if (state.Status != "completed")
            throw new ApiError(state.Error ?? "The turn failed.", 502, state.Status, "server_error");
        object result = kind switch
        {
            TurnKind.Chat => new
            {
                state.Id, @object = "chat.completion", state.Created, state.Model,
                choices = new[] { new { index = 0, message = Message(state), finish_reason = "stop" } },
                usage = state.ChatUsage
            },
            TurnKind.Response => Response(state),
            _ => new
            {
                @object = "hermes.session.chat.completion", state.Status, session_id = state.Session,
                message = Message(state), usage = state.Usage, runtime = Runtime(state)
            }
        };
        await response.WriteAsJsonAsync(result, context.RequestAborted);
    }

    internal static object Message(TurnState state) => new { role = "assistant", content = state.Text };
    internal static object Runtime(TurnState state) => new { state.Model, route_source = "global" };

    internal static object Output(TurnState state) => new
    {
        id = state.MessageId, type = "message", role = "assistant", state.Status,
        content = state.Status == "in_progress" ? Array.Empty<object>() :
            [new { type = "output_text", text = state.Text, annotations = Array.Empty<object>() }]
    };

    internal static object Response(TurnState state) => new
    {
        state.Id, @object = "response", created_at = state.Created, state.Status, state.Model,
        output = state.Status == "in_progress" ? Array.Empty<object>() : [Output(state)],
        output_text = state.Text, usage = state.Usage,
        error = state.Error is null ? null : new { message = state.Error, code = state.Status }
    };

    internal static void AddDisposition(Dictionary<string, object?> fields, TurnState state)
    {
        if (state.Delivery != null) fields["delivery"] = state.Delivery;
        if (state.Reason != null) fields["reason"] = state.Reason;
        if (state.SteerEvidence != null) fields["steer_evidence"] = state.SteerEvidence;
    }

    private static object Run(TurnState state)
    {
        var fields = new Dictionary<string, object?>
        {
            ["object"] = "hermes.run", ["run_id"] = state.Id, ["session_id"] = state.Session,
            ["status"] = state.PublicStatus, ["created_at"] = state.Created, ["model"] = state.Model,
            ["output"] = state.Text, ["error"] = state.Error, ["usage"] = state.Usage, ["runtime"] = Runtime(state)
        };
        AddDisposition(fields, state);
        return fields;
    }
}
