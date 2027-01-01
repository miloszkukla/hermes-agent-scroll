using Hermes.Application;

namespace Hermes.Server;

internal static class Discovery
{
    internal static void Map(WebApplication app, AgentHost host, TurnService turns, ApiJobs jobs, bool webhooks)
    {
        const string model = HermesApi.Model;
        var started = DateTimeOffset.UtcNow;
        foreach (var path in new[] { "/health", "/v1/health" })
            app.MapGet(path, () => new { status = "ok", platform = "hermes-agent" });
        app.MapGet("/health/detailed", () => new
        {
            status = "ok", platform = "hermes-agent", model,
            model_configured = !string.IsNullOrWhiteSpace(host.Settings.Model),
            dispatch_paused = host.Pause.IsPaused,
            uptime_seconds = (long)(DateTimeOffset.UtcNow - started).TotalSeconds,
            active_runs = turns.Active, max_concurrent_runs = TurnService.MaximumActive,
            queued_runs = turns.PendingCount, max_pending_per_session = TurnService.MaximumPendingPerSession,
            scheduler = jobs.Scheduler.LastTickError == null ? "ok" : "degraded"
        });
        app.MapGet("/v1/models", () => new
        {
            @object = "list",
            data = new[] { new
            {
                id = model, @object = "model", created = started.ToUnixTimeSeconds(),
                owned_by = "hermes", permission = Array.Empty<object>(), root = model, parent = (string?)null
            } }
        });
        app.MapGet("/api/model/options", () => new
        {
            model, provider = "hermes",
            providers = new[] { new
            {
                slug = "hermes", name = "Hermes", is_current = true, is_user_defined = false,
                configured = !string.IsNullOrWhiteSpace(host.Settings.Model), models = new[] { model }
            } }
        });
        app.MapGet("/v1/capabilities", () => new
        {
            @object = "hermes.api_server.capabilities", platform = "hermes-agent", model,
            auth = new { type = "bearer", required = true },
            runtime = new { mode = "server_agent", tool_execution = "disabled", split_runtime = false },
            features = new
            {
                chat_completions = true, chat_completions_streaming = true, responses_api = true,
                responses_streaming = true, run_submission = true, run_status = true,
                run_events_sse = true, run_cancel = true, run_stop = true, run_if_busy = true,
                runs_idempotency = new { supported = true, durable = true, retention_seconds = 86400 },
                session_resources = true, session_chat = true, session_chat_streaming = true,
                session_fork = true, session_model_lock = true, model_options = true, skills_api = true,
                session_continuity_header = "X-Hermes-Session-Id", session_key_header = "X-Hermes-Session-Key",
                jobs = true, signed_webhooks = webhooks, image_input = host.Settings.Vision, external_tools = false, runtime_overrides = false,
                run_steer = true, run_approval_response = false, approval_events = false,
                tool_progress_events = false, reasoning_streaming = false, cors = false
            },
            endpoints = new
            {
                health = Get("/health"), health_detailed = Get("/health/detailed"),
                models = Get("/v1/models"), model_options = Get("/api/model/options"),
                chat_completions = Post("/v1/chat/completions"), responses = Post("/v1/responses"),
                runs = Post("/v1/runs"), run_status = Get("/v1/runs/{run_id}"),
                run_events = Get("/v1/runs/{run_id}/events"), run_stop = Post("/v1/runs/{run_id}/stop"),
                run_cancel = Post("/v1/runs/{run_id}/cancel"), run_steer = Post("/v1/runs/{run_id}/steer"),
                skills = Get("/v1/skills"), toolsets = Get("/v1/toolsets"),
                sessions = Get("/api/sessions"), session_create = Post("/api/sessions"),
                session = Get("/api/sessions/{session_id}"),
                session_update = new { method = "PATCH", path = "/api/sessions/{session_id}" },
                session_delete = new { method = "DELETE", path = "/api/sessions/{session_id}" },
                session_messages = Get("/api/sessions/{session_id}/messages"),
                session_fork = Post("/api/sessions/{session_id}/fork"),
                session_chat = Post("/api/sessions/{session_id}/chat"),
                session_chat_stream = Post("/api/sessions/{session_id}/chat/stream"),
                session_model_lock = Post("/api/sessions/{session_id}/model"),
                jobs = Get("/api/jobs"), attach = Post("/api/gateway/attach")
            }
        });
        app.MapGet("/v1/skills", () => new
        {
            @object = "list",
            data = host.Library.Skills.List().Where(skill => skill.IsBundled)
                .Select(skill => new { skill.Name, skill.Description, skill.Category })
        });
        app.MapGet("/v1/toolsets", () => new
        {
            @object = "list", platform = "api_server", data = Array.Empty<object>()
        });
    }

    private static object Get(string path) => new { method = "GET", path };
    private static object Post(string path) => new { method = "POST", path };
}
