using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Hermes.LocalModels.Fixture;

public static partial class FakeServer
{
    private static async Task ServeAsync(string model, string alias, string key, int port, string mode)
    {
        void Trace(string value) => File.AppendAllText(model + ".trace", value + "\n");
        using var listener = new HttpListener();
        string origin = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(origin);
        listener.Start();
        int completions = 0, checks = 0;
        while (true)
        {
            var context = await listener.GetContextAsync();
            var request = context.Request;
            using var response = context.Response;
            response.KeepAlive = false;
            response.ContentType = "application/json";
            void Reply(object payload, int status = 200)
            {
                response.StatusCode = status;
                response.Close(JsonSerializer.SerializeToUtf8Bytes(payload), false);
            }
            string? path = request.Url?.AbsolutePath;
            if (path == "/health")
            {
                Reply(new { status = "ok" });
                continue;
            }
            if (path == "/v1/redirected") Trace("redirected");
            if (mode == "warming" && checks++ < 2)
            {
                Trace("loading");
                Reply(new { error = "loading" }, 503);
                continue;
            }
            if (mode == "redirect")
            {
                response.Redirect(origin + "v1/redirected");
                continue;
            }
            if (mode == "wrong-key" || mode != "open" && request.Headers["Authorization"] != "Bearer " + key)
            {
                Trace("denied");
                Reply(new { error = key }, 401);
                continue;
            }
            if (path == "/v1/models")
            {
                Trace("models");
                response.SetCookie(new Cookie("private", "never-replay", "/"));
                Reply(new { data = new[] { new { id = mode == "wrong-model" ? "unrelated" : alias } } });
                continue;
            }
            if (path != "/v1/chat/completions")
            {
                Reply(new { error = "unexpected path" }, 404);
                continue;
            }
            if (request.Headers["Cookie"] != null) Trace("cookie");
            using var json = await JsonDocument.ParseAsync(request.InputStream);
            var prompt = json.RootElement;
            bool stream = prompt.TryGetProperty("stream", out var flag) && flag.ValueKind == JsonValueKind.True;
            Trace(completions++ == 0 ? "probe" : "chat");
            if (completions > 1 && mode == "die") Environment.Exit(7);
            if (completions > 1 && mode == "error-key")
            {
                Reply(new { error = new { message = key } }, 503);
                continue;
            }
            if (mode == "block") await Task.Delay(Timeout.Infinite);
            if (mode == "redirect-chat")
            {
                response.Redirect(origin + "v1/redirected");
                continue;
            }
            if (mode == "reject" || prompt.GetProperty("model").GetString() != alias)
            {
                Reply(new { error = key }, 503);
                continue;
            }
            if (stream)
            {
                response.ContentType = "text/event-stream";
                const string events = """
                    data: {"choices":[{"index":0,"delta":{"role":"assistant","content":"Fixture "},"finish_reason":null}]}

                    data: {"choices":[{"index":0,"delta":{"content":"ready"},"finish_reason":"stop"}]}

                    data: {"choices":[],"usage":{"prompt_tokens":7,"completion_tokens":2,"total_tokens":9}}

                    data: [DONE]

                    """;
                var data = completions > 1 && mode == "leak"
                    ? events.Replace("Fixture ", key[..(key.Length / 2)]).Replace("ready", key[(key.Length / 2)..])
                    : events;
                response.Close(Encoding.UTF8.GetBytes(data + "\n"), false);
                continue;
            }
            string answer = mode switch { "empty" => " \n ", "large" => new string('a', 256 * 1024), _ => "Fixture ready" };
            if (completions > 1 && mode == "leak") answer = key;
            Reply(new
            {
                model = alias,
                choices = new[] { new { index = 0, finish_reason = "stop", message = new { role = "assistant", content = answer } } },
                usage = new { prompt_tokens = 7, completion_tokens = 2, total_tokens = 9 }
            });
            if (mode == "replace")
            {
                listener.Close();
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add("--stranger");
                start.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(model);
                using var replacement = Process.Start(start)!;
                await Task.Delay(Timeout.Infinite);
            }
        }
    }
}
