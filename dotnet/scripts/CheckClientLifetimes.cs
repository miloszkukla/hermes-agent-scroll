#!/usr/bin/env dotnet
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
#:project ../src/Hermes.Application/Hermes.Application.csproj
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;

if (args is ["--help"])
{
    Console.WriteLine("dotnet run --file scripts/CheckClientLifetimes.cs   (Linux with util-linux setsid)");
    return;
}
if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/setsid"))
    throw new PlatformNotSupportedException("This check requires Linux and /usr/bin/setsid.");

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
var token = deadline.Token;
try
{
    if (args is ["--child", "owner" or "observer", "orderly" or "crash"])
    {
        var here = new DirectoryInfo(Environment.CurrentDirectory);
        Check(here.Name == args[1] && here.Parent!.Name.StartsWith("hermes-life-", StringComparison.Ordinal) &&
            Environment.GetEnvironmentVariable("HOME") == Path.Join(here.FullName, "home") &&
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") == Path.Join(here.FullName, "run") &&
            Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == Path.Join(here.FullName, "tmp"),
            "Expected an isolated fixture process.");
        var profile = new Profile(here.Parent!.FullName, "synthetic");
        if (args[1] == "owner") await Own(profile);
        else await Observe(profile, args[2]);
        return;
    }
    Check(args.Length == 0, "Run with no arguments or --help.");
    foreach (string mode in new[] { "orderly", "crash" })
    {
        var directory = Directory.CreateTempSubdirectory("hermes-life-");
        try
        {
            using var observer = Launch(directory.FullName, "observer", mode);
            try
            {
                await observer.WaitForExitAsync(token);
                Check(observer.ExitCode == 0, $"The {mode} observer failed.");
            }
            finally { await Reap(observer); }
        }
        finally { directory.Delete(recursive: true); }
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(token.IsCancellationRequested ? "Client lifetime check timed out or cancelled." : error.Message);
    Environment.ExitCode = 1;
}

static Process Launch(string root, string role, string mode)
{
    var path = Path.Join(root, role);
    var start = new ProcessStartInfo("/usr/bin/setsid")
    {
        WorkingDirectory = path,
        UseShellExecute = false,
        RedirectStandardInput = role == "owner",
        RedirectStandardOutput = role == "owner"
    };
    var executable = Environment.ProcessPath!;
    start.ArgumentList.Add(executable);
    if (Path.GetFileName(executable) == "dotnet") start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (string value in new[] { "--child", role, mode }) start.ArgumentList.Add(value);
    start.Environment.Clear();
    foreach (string key in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64" })
        if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
    start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
    foreach (string name in new[] { "home", "run", "tmp" })
        Directory.CreateDirectory(Path.Join(path, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    start.Environment["HOME"] = Path.Join(path, "home");
    start.Environment["XDG_RUNTIME_DIR"] = Path.Join(path, "run");
    foreach (string key in new[] { "TMPDIR", "TMP", "TEMP" }) start.Environment[key] = Path.Join(path, "tmp");
    return Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {role}.");
}

static async Task Reap(Process process)
{
    if (!process.HasExited) process.Kill(entireProcessTree: true);
    await process.WaitForExitAsync();
}

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

static Task<bool> Approve(ApprovalRequest request, CancellationToken token) => Task.FromResult(true);

async Task<SideJobHandle> Start(AgentHost host, string chat) =>
    await host.StartSideJobAsync(chat, SideJobKind.Background, "Synthetic background", Approve, token)
        ?? throw new InvalidOperationException("The synthetic job was not approved.");

async Task Own(Profile profile)
{
    async Task Expect(string command) =>
        Check(await Console.In.ReadLineAsync(token) == command, $"Expected owner command {command}.");

    var provider = new Fixture(owner: true);
    using var host = new AgentHost(profile, _ => provider);
    host.Configure(new() { Model = "synthetic" });
    host.SetWriteMode(host.GetWriteMode("memory"), true);
    var chat = host.CreateChat(workspace: Directory.CreateDirectory(Path.Join(profile.Root, "project")).FullName).Id;
    await host.SendAsync(chat, "Stage", new(Approve: Approve), cancellationToken: token);
    var review = host.ReviewWrite("memory", host.PendingWrites("memory").Single().Id);
    var turn = host.SendAsync(chat, "Delegate", new(Approve: Approve), cancellationToken: token);
    if (await Task.WhenAny(provider.WorkerEntered.Task, turn).WaitAsync(token) == turn)
    {
        await turn;
        throw new InvalidOperationException("The parent turn ended before its worker reached the provider.");
    }
    var first = await Start(host, chat);
    var second = await Start(host, chat);
    var started = await Task.WhenAny(provider.BothEntered.Task, first.Completion, second.Completion).WaitAsync(token);
    Check(started == provider.BothEntered.Task, "A side job ended before both providers started.");
    Console.WriteLine(JsonSerializer.Serialize(new Work(chat, host.Workers(chat).Single().Id, first.Id, second.Id, review.Item.Id)));

    await Expect("publish");
    // Keep the durable claim live between admission and the first change to the library.
    var leases = Directory.CreateDirectory(Path.Join(profile.Home, "leases"));
    Task<WriteStatus> applying;
    using (File.Open(Path.Join(leases.FullName, "library.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
    {
        applying = host.DecideWriteAsync(review, true, token);
        Check(host.ReviewWrite("memory", review.Item.Id).Item.Status == WriteStatus.Applying, "No live claim.");
        Console.WriteLine("publishing");
        await Expect("release");
    }
    Check(await applying == WriteStatus.Applied, "Publication failed.");
    provider.ReleaseWorker.TrySetResult();
    await turn.WaitAsync(token);
    Console.WriteLine("published");
    Check((await first.Completion.WaitAsync(token)).Status == SideJobStatus.Cancelled, "First job was not cancelled.");
    await provider.Cancelled.Task.WaitAsync(token);
    Console.WriteLine("cancelled");
    await Expect("close");
    host.Dispose();
    Check((await second.Completion.WaitAsync(token)).Status == SideJobStatus.Cancelled, "Host shutdown lost the second job.");
    Check(provider.Live == 2, "Fixture providers should still be blocking.");
    Console.WriteLine("closed");
    await Expect("exit");
}

async Task Observe(Profile profile, string mode)
{
    using var owner = Launch(profile.Root, "owner", mode);
    try
    {
        async Task<string> Read() => await owner.StandardOutput.ReadLineAsync(token)
            ?? throw new InvalidOperationException("Owner exited unexpectedly.");
        async Task Expect(string state) => Check(await Read() == state, $"Expected owner state {state}.");
        var work = JsonSerializer.Deserialize<Work>(await Read())!;
        var provider = new Fixture(owner: false);
        using var peer = new AgentHost(profile, _ => provider);
        async Task CheckFull(SideJobStatus first, SideJobStatus second)
        {
            Check(peer.Store.SideJob(work.Chat, work.First)?.Status == first &&
                peer.Store.SideJob(work.Chat, work.Second)?.Status == second, "Stop receipts were not visible to the observer.");
            try
            {
                await Start(peer, work.Chat);
                throw new InvalidOperationException("Another process oversubscribed the chat.");
            }
            catch (SideJobBusyException) { }
            Check(provider.Calls == 0, "A rejected job reached the provider.");
        }
        Check(peer.ReviewWrite("memory", work.Proposal).Item.Status == WriteStatus.Pending, "Missing pending proposal.");
        await owner.StandardInput.WriteLineAsync("publish");
        await Expect("publishing");
        var worker = peer.WorkerOutcome(work.Chat, work.Worker)?.Status;
        var jobs = peer.Store.SideJobs(work.Chat);
        var live = peer.ReviewWrite("memory", work.Proposal);
        Console.WriteLine($"{mode} live worker={worker} side={string.Join(',', jobs.Select(x => x.Status))} library={live.Item.Status}");
        Check(worker == WorkerStatus.Running && jobs.Count == 2 && jobs.All(x => x.Status == SideJobStatus.Running)
            && live.Item.Status == WriteStatus.Applying && !live.CanApply && !live.CanDiscard,
            "The observer did not recognize the other process's live work.");

        bool crash = mode == "crash";
        if (crash)
        {
            owner.Kill();
            await owner.WaitForExitAsync(token);
        }
        else
        {
            await owner.StandardInput.WriteLineAsync("release");
            await Expect("published");
            await CheckFull(SideJobStatus.Running, SideJobStatus.Running);
            Check(peer.TryStopSideJob(work.Chat, work.First), "Remote cancellation failed.");
            Check(!peer.TryStopSideJob(work.Chat, work.First), "Duplicate cancellation succeeded.");
            await Expect("cancelled");
            await CheckFull(SideJobStatus.Cancelled, SideJobStatus.Running);
            await owner.StandardInput.WriteLineAsync("close");
            await Expect("closed");
            await CheckFull(SideJobStatus.Cancelled, SideJobStatus.Cancelled);
            await owner.StandardInput.WriteLineAsync("exit");
            await owner.WaitForExitAsync(token);
            Check(owner.ExitCode == 0, "The owner did not exit cleanly.");
        }

        void CheckRecovery(AgentHost host)
        {
            var receipts = host.Store.SideJobs(work.Chat);
            Check(receipts.Count == 2 && receipts.All(x => x.Status == (crash ? SideJobStatus.Interrupted : SideJobStatus.Cancelled))
                && receipts.Any(x => x.Id == work.First) && receipts.Any(x => x.Id == work.Second), "Wrong side receipts.");
            Check(host.WorkerOutcome(work.Chat, work.Worker)?.Status == (crash ? WorkerStatus.Interrupted : WorkerStatus.Completed),
                "Wrong worker outcome.");
            if (crash)
            {
                var review = host.ReviewWrite("memory", work.Proposal);
                Check(review.Item.Status == WriteStatus.Interrupted && !review.CanApply && review.CanDiscard,
                    "Interrupted publication must be dismissible only.");
                Check(host.Library.Memory.Read("memory").Count == 0, "The interrupted write was replayed.");
            }
            else
            {
                Check(host.PendingWrites("memory").Count == 0 && host.Library.Memory.Read("memory").Single() == Fixture.Note,
                    "The proposal should have been published exactly once.");
            }
            Check(provider.Calls == 0, "Recovery replayed inference.");
        }
        CheckRecovery(peer);
        peer.Dispose();
        using var reopened = new AgentHost(profile, _ => provider);
        CheckRecovery(reopened);
        var first = await Start(reopened, work.Chat);
        var second = await Start(reopened, work.Chat);
        provider.ReleaseReplacements.TrySetResult();
        var results = await Task.WhenAll(first.Completion, second.Completion).WaitAsync(token);
        Check(results.All(x => x.Status == SideJobStatus.Completed) && provider.Calls == 2,
            "Capacity did not return after exit or recovery replayed inference.");
        Console.WriteLine($"{mode} passed with capacity restored and no replay.");
    }
    finally { await Reap(owner); }
}

sealed record Work(string Chat, string Worker, string First, string Second, string Proposal);

sealed class Fixture(bool owner) : IChatProvider
{
    public const string Note = "Check CanaryLedger before packaging the release.";
    public readonly TaskCompletionSource WorkerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ReleaseWorker = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource BothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ReleaseReplacements = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Live, Calls;

    public async Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition> tools,
        Action<string> text, Action<TokenUsage>? usage = null, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        if (!owner) await ReleaseReplacements.Task.WaitAsync(cancellationToken);
        if (!owner || messages[^1].Role == "tool") return new("assistant", "Synthetic answer");
        switch (messages[^1].Content.Trim())
        {
            case "Stage":
                var add = JsonSerializer.Serialize(new { action = "add", target = "memory", content = Note });
                return new("assistant", "", [new ToolCall("proposal", "memory", add)]);
            case "Delegate":
                return new("assistant", "", [new ToolCall("worker", "delegate_task", """{"tasks":[{"goal":"Inspect alpha"}]}""")]);
            case "Inspect alpha":
                WorkerEntered.TrySetResult();
                await ReleaseWorker.Task.WaitAsync(cancellationToken);
                return new("assistant", "Worker completed");
        }
        if (!messages[^1].Content.Contains("Synthetic background", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture request.");
        using var observe = cancellationToken.Register(() => Cancelled.TrySetResult());
        if (Interlocked.Increment(ref Live) == 2) BothEntered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite); } // Deliberately ignore cancellation until process exit.
        finally { Interlocked.Decrement(ref Live); }
        throw new InvalidOperationException("A blocked provider returned unexpectedly.");
    }
}
