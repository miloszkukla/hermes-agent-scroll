namespace Hermes.Server;

internal static class TurnRoutes
{
    internal static void Map(WebApplication app, TurnService turns)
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
        foreach (var action in new[] { "stop", "cancel" })
            app.MapPost("/v1/runs/{id}/" + action, context =>
            {
                var turn = turns.Find(context.Route(), TurnKind.Run);
                if (!turn.Completion.IsCompleted) turn.Cancel();
                return context.Response.WriteAsJsonAsync(new
                {
                    run_id = turn.Initial.Id,
                    status = turn.Completion.IsCompleted ? turn.Snapshot().Status : "stopping"
                });
            });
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
            await response.WriteAsJsonAsync(new
            {
                run_id = turn.Initial.Id, status = replayed ? turn.Snapshot().Status : "started",
                session_id = turn.Initial.Session, replayed
            });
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

    private static object Run(TurnState state) => new
    {
        @object = "hermes.run", run_id = state.Id, session_id = state.Session,
        status = state.Status == "in_progress" ? "running" : state.Status,
        created_at = state.Created, state.Model, output = state.Text, state.Error,
        usage = state.Usage, runtime = Runtime(state)
    };
}
