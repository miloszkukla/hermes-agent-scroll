#!/usr/bin/env dotnet
#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

if (args.Length != 1 || args[0] == "--help")
{
    Console.WriteLine("dotnet run --file scripts/CheckGoalRecovery.cs -- path/to/hermes-dotnet   (Linux with util-linux script)");
    return args.Length == 1 ? 0 : 2;
}

var cli = Path.GetFullPath(args[0]);
if (!File.Exists(cli)) throw new FileNotFoundException("Choose a built CLI executable.", cli);
if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script"))
    throw new PlatformNotSupportedException("This check uses the Linux util-linux script command to provide a real terminal.");

using var cancelled = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancelled.Cancel(); };
try
{
    await CheckAsync(tool: true);
    await CheckAsync(tool: false);
    return 0;
}
catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { return 130; }

static void Require(bool ok, string detail)
{
    if (!ok) throw new InvalidDataException(detail);
}

async Task CheckAsync(bool tool)
{
    const string objective = "Check the release number in the synthetic report";
    const string report = "The synthetic report identifies release number 42.";
    const string command = "printf x >> action.marker && exec /bin/sleep 120";
    const string prompt = "you › ";
    string stage = tool ? "tool action" : "goal evaluation";
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
    deadline.CancelAfter(TimeSpan.FromMinutes(2));
    var token = deadline.Token;
    int calls = 0, expected = tool ? 1 : 2, reviewed = 0;
    string? session = null;
    var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
    await using var app = builder.Build();
    app.Run(async http =>
    {
        int number = Interlocked.Increment(ref calls);
        try
        {
            Require(http.Request.Path == "/v1/chat/completions" && http.Request.Method == "POST" &&
                !http.Request.Headers.ContainsKey("Authorization"), "Unexpected provider endpoint or credential.");
            using var body = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: token);
            var request = body.RootElement;
            Require(request.GetProperty("model").GetString() == "fixture", "Unexpected model.");
            var rows = request.GetProperty("messages").EnumerateArray().ToArray();
            bool judge = rows[0].GetProperty("content").GetString()!.StartsWith("Evaluate the user's standing goal", StringComparison.Ordinal);
            bool recovering = Volatile.Read(ref reviewed) == 1;
            int local = recovering ? number - expected : number;
            Require(local == (judge ? 2 : 1), $"Unexpected model call {number} during {stage}.");
            object message;
            string finish = "stop";
            if (judge)
            {
                Require(!request.TryGetProperty("tools", out _) && rows[^1].GetProperty("content").GetString()!.Contains(report),
                    "Expected a tool-free check of the committed report.");
                if (!recovering)
                {
                    Require(!tool, "The interrupted tool reached evaluation.");
                    // Keep the HTTP response open until the test kills the CLI, including its evaluator.
                    blocked.SetResult();
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, http.RequestAborted);
                    try { await Task.Delay(Timeout.Infinite, stop.Token); }
                    catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
                    {
                        disconnected.SetResult();
                    }
                    return;
                }
                var answer = new { verdict = "done", reason = "The release number is present.", evidence = new[] { report } };
                message = new { content = JsonSerializer.Serialize(answer) };
            }
            else
            {
                string input = rows[^1].GetProperty("content").GetString()!;
                Require(input.Contains(objective) && input.StartsWith(recovering ? "[Recovering your standing goal]" :
                    "[Starting your standing goal]", StringComparison.Ordinal), "Incorrect goal prompt.");
                if (recovering)
                {
                    Require(input.Contains("never repeat an action with unknown side effects"), "Missing recovery warning.");
                    if (tool)
                        Require(rows.Any(row => row.GetProperty("role").GetString() == "tool" &&
                            row.GetProperty("tool_call_id").GetString() == "test-action" &&
                            row.GetProperty("content").GetString()!.Contains("outcome is unknown")), "Missing interrupted tool receipt.");
                }
                if (tool && !recovering)
                {
                    var function = new { name = "terminal", arguments = JsonSerializer.Serialize(new { command }) };
                    message = new { tool_calls = new[] { new { id = "test-action", type = "function", function } } };
                    finish = "tool_calls";
                }
                else message = new { content = report };
            }
            await http.Response.WriteAsJsonAsync(new { choices = new[] { new { message, finish_reason = finish } } }, token);
        }
        catch (Exception error)
        {
            blocked.TrySetException(error);
            Console.Error.WriteLine(error.Message);
            http.Abort();
        }
    });
    await app.StartAsync(token);
    var folder = Directory.CreateTempSubdirectory("hermes-goal-");
    string root = Path.Combine(folder.FullName, "data");
    string workspace = folder.CreateSubdirectory("project").FullName;
    string marker = Path.Combine(workspace, "action.marker");
    try
    {
        await Run(null, "setup", "--provider", "custom", "--base-url", app.Urls.Single() + "/v1", "--model", "fixture", "--workspace", workspace);
        await Terminal(resume: false, approve: true);
        if (!tool) await disconnected.Task.WaitAsync(token);
        var first = await Status("Paused", 1);
        var second = await Status("Paused", 1);
        Require(first.GetRawText() == second.GetRawText(), "Reading goal status changed durable progress.");
        var history = JsonSerializer.Deserialize<JsonElement>(await Run(null, "sessions", "show", "latest", "--json"));
        var tail = history.GetProperty("messages").EnumerateArray().Last();
        Require(tail.GetProperty("role").GetString() == "assistant", "Unexpected receipt or missing assistant row.");
        if (tool)
            Require(tail.GetProperty("calls")[0].GetString() == "terminal" && !HasAnswer(first), "Expected an unfinished tool batch.");
        else
            Require(tail.GetProperty("content").GetString() == report && HasAnswer(first) &&
                first.GetProperty("lastAnswerSequence").GetInt64() == tail.GetProperty("sequence").GetInt64(), "Lost the committed report.");

        var redirected = await Run("/goal resume\n/quit\n", "chat", "--interactive", "--yes", "-r", "latest");
        Require(redirected.Contains("interactive terminal to review this goal"), "A pipe bypassed goal review.");
        await Terminal(resume: true, approve: false);
        await Status("Paused", 1);
        Require(calls == expected, "Inspection or a declined review sent another model request.");
        await Terminal(resume: true, approve: true);
        await Status("Done", 2);
        Require(calls == expected + 2, "A reviewed resume must perform exactly one turn and one evaluation.");
        Require(tool ? await File.ReadAllTextAsync(marker, token) == "x" : !File.Exists(marker), "A tool action was repeated.");
        Console.WriteLine($"PASS  Interrupted {stage}, retained one charge, reviewed resume, {calls} provider calls.");
    }
    catch (OperationCanceledException) when (!cancelled.IsCancellationRequested)
    {
        throw new TimeoutException($"Timed out while testing recovery during {stage}.");
    }
    finally
    {
        await deadline.CancelAsync();
        try { await app.StopAsync(); }
        finally { folder.Delete(recursive: true); }
    }

    static bool HasAnswer(JsonElement goal) =>
        goal.TryGetProperty("lastAnswerSequence", out var sequence) && sequence.ValueKind == JsonValueKind.Number;

    async Task<JsonElement> Status(string status, int turns)
    {
        var result = JsonSerializer.Deserialize<JsonElement>(await Run(null, "sessions", "goal", "latest", "--json"));
        var goal = result.GetProperty("goal");
        session ??= result.GetProperty("sessionId").GetString();
        Require(!string.IsNullOrEmpty(session) && goal.GetProperty("sessionId").GetString() == session &&
            !goal.TryGetProperty("runId", out _) && !goal.TryGetProperty("stepId", out _), "Invalid public goal identity.");
        Require(goal.GetProperty("status").GetString() == status && goal.GetProperty("turnsUsed").GetInt32() == turns &&
            goal.GetProperty("maxTurns").GetInt32() == 3 && goal.GetProperty("totalTurns").GetInt32() == turns,
            $"Incorrect progress after {stage}. Expected {status} at {turns}/3.");
        if (status == "Paused")
            Require(goal.GetProperty("reason").GetString()!.Contains("Interrupted") && calls == expected,
                "The interrupted charge was hidden or status issued a request.");
        return goal;
    }

    Process Start(bool pty, params string[] arguments)
    {
        var start = new ProcessStartInfo(pty ? "/usr/bin/script" : cli)
        {
            WorkingDirectory = workspace, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["HOME"] = start.Environment["TMPDIR"] = folder.FullName;
        start.Environment["LANG"] = "C.UTF-8";
        start.Environment["TERM"] = "dumb";
        start.Environment["DOTNET_ROOT"] = Path.GetFullPath("../../..", RuntimeEnvironment.GetRuntimeDirectory());
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
        if (pty)
        {
            start.Environment["CHECK_CLI"] = cli;
            start.Environment["CHECK_HOME"] = root;
        }
        else arguments = ["--home", root, .. arguments];
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
    }

    static async Task Stop(Process child)
    {
        if (child.HasExited) return;
        try { child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (child.HasExited) { return; }
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    async Task<string> Run(string? input, params string[] arguments)
    {
        using var child = Start(false, arguments);
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(token);
            var stderr = child.StandardError.ReadToEndAsync(token);
            if (input != null) await child.StandardInput.WriteAsync(input);
            child.StandardInput.Close();
            await child.WaitForExitAsync(token);
            Require(child.ExitCode == 0, $"CLI exited with {child.ExitCode}. {await stderr}");
            return input == null ? await stdout : await stdout + await stderr;
        }
        finally { await Stop(child); }
    }

    async Task Terminal(bool resume, bool approve)
    {
        // A pipe cannot approve a goal. Drive the real terminal prompt and deliberately include --yes.
        var launch = "exec \"$CHECK_CLI\" --home \"$CHECK_HOME\" chat --yes" + (resume ? " -r latest" : "");
        using var child = Start(true, "-qefc", launch, "/dev/null");
        var error = child.StandardError.ReadToEndAsync(token);
        try
        {
            await Until(prompt);
            await child.StandardInput.WriteLineAsync(resume ? "/goal resume" : "/goal --max-turns 3 " + objective);
            string review = await Until("Allow once?");
            Require(review.Contains(objective) && review.Contains(resume ? "Resume this goal?" : "Start this goal?"),
                "Expected a fresh review for the saved objective.");
            if (resume)
            {
                Require(review.Contains("Previously charged turns   1") && review.Contains("Review any interrupted effects") &&
                    review.Contains("Up to 2 agent turns") && calls == expected, "Missing charge or interruption in review.");
                if (approve) Volatile.Write(ref reviewed, 1);
            }
            await child.StandardInput.WriteLineAsync(approve ? "y" : "n");
            if (resume)
            {
                string outcome = await Until(prompt);
                Require(outcome.Contains(approve ? "Done" : "No turn started"), "Unexpected resume outcome. " + outcome);
                await child.StandardInput.WriteLineAsync("/quit");
                await child.WaitForExitAsync(token);
                Require(child.ExitCode == 0, "Terminal exited unexpectedly. " + await error);
                return;
            }

            if (tool)
            {
                string request = await Until("Allow once?");
                Require(request.Contains(command) && request.Contains(workspace), "Unexpected terminal operation.");
                await child.StandardInput.WriteLineAsync("y");
                while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                {
                    Require(!child.HasExited, "Terminal exited before the action.");
                    if (blocked.Task.IsFaulted) await blocked.Task;
                    await Task.Delay(25, token);
                }
            }
            else await blocked.Task.WaitAsync(token);
            await Status("Running", 1);
            Require(calls == expected && !child.HasExited, "The goal left the intended interruption point.");
            await Stop(child);
        }
        finally { await Stop(child); }

        async Task<string> Until(string expectedText)
        {
            var text = new StringBuilder();
            var buffer = new char[1024];
            while (text.Length < 64 * 1024)
            {
                int count = await child.StandardOutput.ReadAsync(buffer, token);
                if (count == 0) break;
                text.Append(buffer, 0, count);
                string seen = text.ToString();
                if (seen.Contains(expectedText)) return seen;
                if (seen.Contains(prompt) || seen.Contains("Allow once?")) break;
            }
            throw new InvalidDataException($"Missing terminal prompt {expectedText}. {text}");
        }
    }
}
