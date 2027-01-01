using System.Globalization;
using Microsoft.AspNetCore.Http.Features;

namespace Hermes.Server;

internal sealed class TurnStream(HttpContext context, LiveTurn turn, bool asRun = false)
{
    private readonly TurnState _initial = turn.Initial with
    {
        Kind = asRun ? TurnKind.Run : turn.Initial.Kind,
        Status = "in_progress", Text = "", Error = null, Input = 0, Output = 0
    };
    private int _sequence;
    private CancellationToken Token => context.RequestAborted;

    internal async Task SendAsync(string? prompt = null)
    {
        int resume = 0;
        int header = 1;
        if (_initial.Kind == TurnKind.Run && context.Header("Last-Event-ID") is { } cursor)
        {
            if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out resume))
                throw new ApiError("Invalid Last-Event-ID.");
            if (turn.AtEnd(resume))
            {
                context.Response.StatusCode = 204;
                return;
            }
        }
        var response = context.Response;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["X-Accel-Buffering"] = "no";
        response.Headers["X-Hermes-Session-Id"] = _initial.Session;
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        switch (_initial.Kind)
        {
            case TurnKind.Chat:
                await ChatAsync(new { role = "assistant" });
                break;
            case TurnKind.Response:
                await EventAsync("response.created", new() { ["response"] = TurnRoutes.Response(_initial) });
                await EventAsync("response.output_item.added", new()
                {
                    ["output_index"] = 0, ["item"] = TurnRoutes.Output(_initial)
                });
                await EventAsync("response.content_part.added", Part(""));
                break;
            case TurnKind.Session:
                await EventAsync("run.started", new()
                {
                    ["user_message"] = new { role = "user", content = prompt }, ["runtime"] = TurnRoutes.Runtime(_initial)
                });
                await EventAsync("message.started", new()
                {
                    ["message"] = new { id = _initial.MessageId, role = "assistant" }
                });
                break;
            case TurnKind.Run:
                if (resume == 0)
                {
                    if (!_initial.WasQueued) await EventAsync("run.started", new(), 1);
                    else if (_initial.Delivery == "steered") await EventAsync("run.steered", new() { ["accepted"] = true }, 1);
                    else await EventAsync("run.queued", new(), 1);
                }
                else await WriteAsync(": resumed\n\n");
                if (turn.Promotion is { } promotion)
                {
                    while (!promotion.IsCompleted)
                    {
                        try { await promotion.WaitAsync(TimeSpan.FromSeconds(10), Token); }
                        catch (TimeoutException) { await WriteAsync(": keepalive\n\n"); }
                    }
                    if (await promotion)
                    {
                        header++;
                        if (resume < header) await EventAsync("run.started", new(), header);
                    }
                }
                break;
        }

        // Run event IDs encode text offsets and steering acknowledgements, so
        // reconnecting readers resume even if a different set of deltas coalesced.
        int offset = Math.Max(0, resume - header);
        while (true)
        {
            Token.ThrowIfCancellationRequested();
            var (chunk, changed, final, steered) = turn.Read(offset);
            if (steered)
            {
                offset++;
                await EventAsync("run.steered", new() { ["accepted"] = true }, _initial.Kind == TurnKind.Run ? offset + header : null);
                continue;
            }
            if (chunk.Length > 0)
            {
                offset += chunk.Length;
                switch (_initial.Kind)
                {
                    case TurnKind.Chat:
                        await ChatAsync(new { content = chunk });
                        break;
                    case TurnKind.Response:
                        await EventAsync("response.output_text.delta", new()
                        {
                            ["item_id"] = _initial.MessageId, ["output_index"] = 0, ["content_index"] = 0, ["delta"] = chunk
                        });
                        break;
                    case TurnKind.Session:
                        await EventAsync("assistant.delta", new() { ["delta"] = chunk });
                        break;
                    case TurnKind.Run:
                        await EventAsync("message.delta", new() { ["delta"] = chunk }, offset + header);
                        break;
                }
            }
            if (final != null)
            {
                if (resume < offset + header + 1) await FinishAsync(final with { Kind = _initial.Kind }, offset + header + 1);
                return;
            }
            try { await changed.WaitAsync(TimeSpan.FromSeconds(10), Token); }
            catch (TimeoutException) { await WriteAsync(": keepalive\n\n"); }
        }
    }

    private async Task FinishAsync(TurnState state, int end)
    {
        bool success = state.Status == "completed";
        switch (state.Kind)
        {
            case TurnKind.Chat:
                if (!success) await FrameAsync(new { error = new { message = state.Error, code = state.Status } });
                await ChatAsync(new { }, success ? "stop" : state.Status == "cancelled" ? "cancelled" : "error", state.ChatUsage);
                await WriteAsync("data: [DONE]\n\n");
                break;
            case TurnKind.Response:
                if (success)
                {
                    await EventAsync("response.output_text.done", new()
                    {
                        ["item_id"] = state.MessageId, ["output_index"] = 0, ["content_index"] = 0, ["text"] = state.Text
                    });
                    await EventAsync("response.content_part.done", Part(state.Text));
                    await EventAsync("response.output_item.done", new()
                    {
                        ["output_index"] = 0, ["item"] = TurnRoutes.Output(state)
                    });
                }
                await EventAsync("response." + state.Status, new() { ["response"] = TurnRoutes.Response(state) });
                break;
            case TurnKind.Run:
            case TurnKind.Session:
                if (state.Kind == TurnKind.Session && success)
                    await EventAsync("assistant.completed", new() { ["content"] = state.Text, ["runtime"] = TurnRoutes.Runtime(state) });
                var fields = new Dictionary<string, object?>
                {
                    ["output"] = state.Text, ["usage"] = state.Usage, ["runtime"] = TurnRoutes.Runtime(state),
                    ["error"] = state.Error, ["messages"] = new[] { TurnRoutes.Message(state) }
                };
                TurnRoutes.AddDisposition(fields, state);
                await EventAsync("run." + state.Status, fields, state.Kind == TurnKind.Run ? end : null);
                if (state.Kind == TurnKind.Session) await EventAsync("done", new());
                break;
        }
    }

    private Dictionary<string, object?> Part(string text) => new()
    {
        ["item_id"] = _initial.MessageId, ["output_index"] = 0, ["content_index"] = 0,
        ["part"] = new { type = "output_text", text, annotations = Array.Empty<object>() }
    };

    private Task ChatAsync(object delta, string? finish = null, object? usage = null) => FrameAsync(new
    {
        _initial.Id, @object = "chat.completion.chunk", _initial.Created, _initial.Model,
        choices = new[] { new { index = 0, delta, finish_reason = finish } }, usage
    });

    private Task EventAsync(string name, Dictionary<string, object?> fields, int? id = null)
    {
        if (_initial.Kind == TurnKind.Response)
        {
            fields["type"] = name;
            fields["sequence_number"] = _sequence++;
        }
        else
        {
            fields["event"] = name;
            fields["run_id"] = _initial.Id;
            fields["session_id"] = _initial.Session;
            fields["message_id"] = _initial.MessageId;
            fields["seq"] = id ?? ++_sequence;
            fields[_initial.Kind == TurnKind.Run ? "timestamp" : "ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        }
        return FrameAsync(fields, id == null ? $"event: {name}\n" : $"id: {id}\n");
    }

    private Task FrameAsync(object payload, string prefix = "") =>
        WriteAsync($"{prefix}data: {JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)}\n\n");

    private async Task WriteAsync(string frame)
    {
        await context.Response.WriteAsync(frame, Token);
        await context.Response.Body.FlushAsync(Token);
    }
}
