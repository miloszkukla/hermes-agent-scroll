using System.Net;
using static Hermes.Server.Tests.ApiFixture;

namespace Hermes.Server.Tests;

public sealed class JobTests
{
    [Fact]
    public async Task IsolatedJobsPersistAndRunInChatMode()
    {
        await using var api = new ApiFixture();
        var personal = api.Host.Routines.Create(new("Personal", "private", "in 2h"));
        await api.StartAsync();
        const string route = "/api/jobs";
        await api.SendAsync(HttpMethod.Get, route + "/" + personal.Id, expected: HttpStatusCode.NotFound);
        var created = await api.SendAsync(HttpMethod.Post, route, new
        {
            name = "Morning", prompt = "news", schedule = "every 2h", timezone = "Europe/Warsaw", repeat = 5, paused = true
        });
        var job = created.GetProperty("job");
        Assert.Equal("paused", job.GetProperty("state").GetString());
        string id = job.GetProperty("id").GetString()!;
        string path = route + "/" + id;
        var list = await api.SendAsync(HttpMethod.Get, route);
        Assert.Empty(list.GetProperty("jobs").EnumerateArray());
        var disabled = await api.SendAsync(HttpMethod.Get, route + "?include_disabled=true");
        Assert.Equal(id, Assert.Single(disabled.GetProperty("jobs").EnumerateArray()).GetProperty("id").GetString());
        Assert.DoesNotContain("private", disabled.GetRawText());
        var enabled = await api.SendAsync(HttpMethod.Patch, path, new { prompt = "weather", enabled = true });
        Assert.True(enabled.GetProperty("job").GetProperty("enabled").GetBoolean());
        await api.SendAsync(HttpMethod.Post, path + "/pause");
        await api.SendAsync(HttpMethod.Post, path + "/resume");
        var result = await api.SendAsync(HttpMethod.Post, path + "/run");
        Assert.Equal("succeeded", result.GetProperty("run").GetProperty("status").GetString());
        Assert.Equal("hello weather", result.GetProperty("run").GetProperty("output").GetString());
        Assert.Equal(job.GetProperty("next_run_at").GetString(), result.GetProperty("job").GetProperty("next_run_at").GetString());
        Assert.Empty(Assert.Single(api.Provider.ToolLists));
        Assert.DoesNotContain("profile-private", Assert.Single(api.Provider.Calls)[0].Content);
        await api.SendAsync(HttpMethod.Post, path + "/pause");
        await api.StopAsync();
        await api.StartAsync();
        var history = await api.SendAsync(HttpMethod.Get, path + "/history");
        var run = Assert.Single(history.GetProperty("runs").EnumerateArray());
        Assert.True(run.GetProperty("manual").GetBoolean());
        Assert.Equal("hello weather", run.GetProperty("output").GetString());
        await api.SendAsync(HttpMethod.Delete, path);
        await api.SendAsync(HttpMethod.Get, path, expected: HttpStatusCode.NotFound);
        Assert.Equal(personal, Assert.Single(api.Host.Routines.List()));
    }

    [Fact]
    public async Task ManualContextAndRearmLeaveTheStoredPromptUnchanged()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var created = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "Review", prompt = "Review the plan", schedule = "in 1h", paused = true
        });
        string path = "/api/jobs/" + created.GetProperty("job").GetProperty("id").GetString();
        var resumed = await api.SendAsync(HttpMethod.Post, path + "/resume", new { schedule = "in 2h" });
        var result = await api.SendAsync(HttpMethod.Post, path + "/run", new { prompt = "Include risks" });
        var stored = result.GetProperty("job");
        Assert.Equal("Review the plan", stored.GetProperty("prompt").GetString());
        Assert.Equal(0, stored.GetProperty("run_count").GetInt32());
        Assert.Equal(resumed.GetProperty("job").GetProperty("next_run_at").GetString(), stored.GetProperty("next_run_at").GetString());
        Assert.Contains("Include risks", result.GetProperty("run").GetProperty("output").GetString());
        var fresh = await api.SendAsync(HttpMethod.Post, path + "/run");
        Assert.Equal("hello Review the plan", fresh.GetProperty("run").GetProperty("output").GetString());
        await api.SendAsync(HttpMethod.Post, path + "/run", new { prompt = new string('a', 5001) }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ChangesCronPolicyAndClearsItWithoutLosingExplicitZero()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var created = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "Review", prompt = "Review", schedule = "in 1h", paused = true
        });
        string path = "/api/jobs/" + created.GetProperty("job").GetProperty("id").GetString();
        var changed = await api.SendAsync(HttpMethod.Patch, path, new
        {
            schedule = "@daily", jitter_seconds = 300, grace_minutes = 0, catch_up = false
        });
        var job = changed.GetProperty("job");
        Assert.Equal("null", job.GetProperty("repeat").GetRawText());
        Assert.Equal(300, job.GetProperty("jitter_seconds").GetInt32());
        Assert.Equal(0, job.GetProperty("grace_minutes").GetInt32());
        Assert.False(job.GetProperty("catch_up").GetBoolean());
        var cleared = await api.SendAsync(HttpMethod.Patch, path, new
        {
            jitter_seconds = 0, grace_minutes = (int?)null, catch_up = (bool?)null
        });
        foreach (var key in new[] { "jitter_seconds", "grace_minutes", "catch_up" })
            Assert.Equal("null", cleared.GetProperty("job").GetProperty(key).GetRawText());
        await api.SendAsync(HttpMethod.Patch, path, new { jitter_seconds = 3601 }, HttpStatusCode.BadRequest);
        await api.SendAsync(HttpMethod.Post, path + "/resume", new { schedule = "in 2h" }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ServerLoopRunsDueJobsAndAllowsCancellation()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        var result = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "One shot", prompt = "hold", schedule = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        });
        string path = "/api/jobs/" + result.GetProperty("job").GetProperty("id").GetString();
        await api.Provider.Paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        var state = await api.SendAsync(HttpMethod.Get, path);
        Assert.Equal("running", state.GetProperty("job").GetProperty("state").GetString());
        var cancelled = await api.SendAsync(HttpMethod.Post, path + "/cancel");
        Assert.True(cancelled.GetProperty("ok").GetBoolean());
        await api.Provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        await api.StopAsync();
        await api.StartAsync();
        var history = await api.SendAsync(HttpMethod.Get, path + "/history");
        var run = Assert.Single(history.GetProperty("runs").EnumerateArray());
        Assert.False(run.GetProperty("manual").GetBoolean());
        Assert.Equal("cancelled", run.GetProperty("status").GetString());
        Assert.Single(api.Provider.Calls);
    }

    [Fact]
    public async Task BusyHostQueuesClaimedJobWithoutCreatingExtraSessions()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        for (int i = 0; i < TurnService.MaximumActive; i++)
            await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "hold" }, HttpStatusCode.Accepted);
        await api.SendAsync(HttpMethod.Post, "/v1/runs", new { input = "excess" }, HttpStatusCode.TooManyRequests);
        var result = await api.SendAsync(HttpMethod.Post, "/api/jobs", new
        {
            name = "Queued job", prompt = "queued", schedule = "every 2h"
        });
        string path = "/api/jobs/" + result.GetProperty("job").GetProperty("id").GetString();
        var pending = api.SendAsync(HttpMethod.Post, path + "/run");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var status = await api.SendAsync(HttpMethod.Get, path);
                if (status.GetProperty("job").GetProperty("state").GetString() == "running") break;
                Assert.False(pending.IsCompleted);
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }
            Assert.Equal(TurnService.MaximumActive, api.Host.Store.List().Count);
            Assert.False(pending.IsCompleted);
        }
        finally { api.Provider.Release.TrySetResult(); }
        var run = await pending.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.Equal("hello queued", run.GetProperty("run").GetProperty("output").GetString());
        Assert.Equal(TurnService.MaximumActive + 1, api.Provider.Calls.Count);
    }

    [Fact]
    public async Task RejectsOutboundOrUntrustedExecutionRequests()
    {
        await using var api = new ApiFixture();
        await api.StartAsync();
        foreach (var input in new object[]
        {
            new { name = "", prompt = "x", schedule = "in 1h" },
            new { name = "x", prompt = "x", schedule = "in 1h", deliver = "external" },
            new { name = "x", prompt = "x", schedule = "in 1h", script = "untrusted" },
            new { name = "x", prompt = "x", schedule = "in 1h", workspace = "/tmp" },
            new { name = "x", prompt = "x", schedule = "in 1h", repeat = 0 },
            new { name = "x", prompt = "x", schedule = "in 1h", timezone = "Not/Here" },
            new { name = "x", prompt = "x", schedule = "invalid" },
            new { name = "x", prompt = new string('a', 5001), schedule = "in 1h" }
        })
            await api.SendAsync(HttpMethod.Post, "/api/jobs", input, HttpStatusCode.BadRequest);
        var jobs = await api.SendAsync(HttpMethod.Get, "/api/jobs?include_disabled=true");
        Assert.Empty(jobs.GetProperty("jobs").EnumerateArray());
        Assert.Empty(api.Provider.Calls);
    }
}
