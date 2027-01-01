using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Theory]
    [InlineData("Hashing sources")]
    [InlineData("Planning output")]
    [InlineData("Rechecking sources")]
    [InlineData("Assembling model")]
    [InlineData("Verifying model")]
    public async Task ModelAssemblyCancellationInEveryPhaseLeavesOnlyOriginalParts(string phase)
    {
        var paths = AssemblyParts(true);
        var parts = GgufFixture.Split(true);
        bool reviewed = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new ObserveAssembly(item =>
        {
            if (item.Phase == phase && item.CompletedBytes == item.TotalBytes) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            reviewed = true;
            return Task.FromResult(true);
        }, progress, cancel.Token));
        Assert.Equal(phase is not ("Hashing sources" or "Planning output"), reviewed);
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        if (Directory.Exists(StagedFolder)) Assert.Empty(Directory.GetFileSystemEntries(StagedFolder));
        for (int i = 0; i < paths.Length; i++) Assert.Equal(parts[i], await File.ReadAllBytesAsync(paths[i], Token));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("review")]
    [InlineData("stream")]
    [InlineData("verify")]
    public async Task ModelAssemblyPauseStopsAtEveryAdmissionBoundaryWithoutACompletedFile(string when)
    {
        var paths = AssemblyParts();
        bool reviewed = false;
        if (when == "before") _host.Pause.Engage();
        var report = new ObserveAssembly(item =>
        {
            if (item.CompletedBytes > 0 && (when == "stream" && item.Phase == "Assembling model" ||
                when == "verify" && item.Phase == "Verifying model")) _host.Pause.Engage();
        });
        await Assert.ThrowsAsync<DispatchPausedException>(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            reviewed = true;
            if (when == "review") _host.Pause.Engage();
            return Task.FromResult(true);
        }, report, Token));
        Assert.Equal(when != "before", reviewed);
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
        if (Directory.Exists(StagedFolder)) Assert.Empty(Directory.GetFileSystemEntries(StagedFolder));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("before")]
    [InlineData("approved")]
    [InlineData("copying")]
    [InlineData("commit")]
    public async Task ModelAssemblyChecksTheExactOutputSpaceAndReserveThroughout(string shortAt)
    {
        var paths = AssemblyParts();
        long bytes = GgufFixture.Combined().Length;
        bool asked = false;
        bool shortNow = shortAt == "before";
        var store = new ModelStore(_profile.Home, _host.RedactCredentials, _host.Pause.EnsureRunning, _ =>
        {
            if (shortAt == "unknown") return null;
            if (shortNow && shortAt == "commit") return ModelStore.ReserveBytes - 1;
            return ModelStore.ReserveBytes + bytes - (shortNow ? 1 : 0);
        });
        var report = new ObserveAssembly(item =>
        {
            if (shortAt == "copying" && item.Phase == "Assembling model" ||
                shortAt == "commit" && item.Phase == "Verifying model") shortNow = true;
        });
        var ex = await Assert.ThrowsAsync<IOException>(() => store.MergeAsync(paths[0], (_, _) =>
        {
            asked = true;
            shortNow = shortAt == "approved";
            return Task.FromResult(true);
        }, report, Token));
        Assert.Contains("free space", ex.Message);
        Assert.Equal(shortAt is not ("unknown" or "before"), asked);
        Assert.Empty(store.List(Token));
        if (Directory.Exists(StagedFolder)) Assert.Empty(Directory.GetFileSystemEntries(StagedFolder));
    }

    [Theory]
    [InlineData("first")]
    [InlineData("last")]
    [InlineData("changed")]
    [InlineData("directory")]
    [InlineData("destination")]
    [InlineData("new-folder")]
    [InlineData("existing-target")]
    public async Task ModelAssemblyRejectsPostConsentReplacementsEvenForIdenticalData(string action)
    {
        var paths = AssemblyParts(true);
        string target = Path.Join(StagedFolder, ModelFileName(GgufFixture.Combined()));
        if (action is "destination" or "existing-target") PrivateModels();
        bool asked = false;
        var error = await Record.ExceptionAsync(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            asked = true;
            switch (action)
            {
                case "first" or "last":
                    string path = action == "first" ? paths[0] : paths[^1];
                    var stamp = File.GetLastWriteTimeUtc(path);
                    File.Move(path, path + ".old");
                    File.Copy(path + ".old", path);
                    File.SetLastWriteTimeUtc(path, stamp);
                    break;
                case "changed":
                    var part = File.ReadAllBytes(paths[1]);
                    part[^1]++;
                    File.WriteAllBytes(paths[1], part);
                    break;
                case "directory":
                    Directory.Move(_workspace, _workspace + ".old");
                    Directory.CreateDirectory(_workspace);
                    foreach (var original in paths) File.Copy(Path.Join(_workspace + ".old", Path.GetFileName(original)), original);
                    break;
                case "destination":
                    Directory.Move(StagedFolder, StagedFolder + ".old");
                    PrivateModels();
                    break;
                case "new-folder": PrivateModels(); break;
                case "existing-target": File.WriteAllText(target, "other file"); break;
            }
            return Task.FromResult(true);
        }, token: Token));
        Assert.True(asked);
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        if (action == "existing-target") Assert.Equal("other file", await File.ReadAllTextAsync(target, Token));
        else Assert.False(File.Exists(target));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
    }

    [Theory]
    [InlineData("preflight")]
    [InlineData("copy")]
    [InlineData("verification")]
    [InlineData("tamper")]
    [InlineData("replace-temporary")]
    [InlineData("race")]
    public async Task ModelAssemblyVerifiesEveryStreamAndKeepsTheDestinationExclusive(string action)
    {
        if (OperatingSystem.IsWindows() && action is "tamper" or "replace-temporary") return;
        var paths = AssemblyParts();
        string target = Path.Join(StagedFolder, ModelFileName(GgufFixture.Combined()));
        string phase = action switch
        {
            "preflight" => "Planning output",
            "copy" => "Assembling model",
            _ => "Verifying model"
        };
        bool started = false, reviewed = false;
        string? temporary = null;
        var report = new ObserveAssembly(item =>
        {
            if (started || item.Phase != phase || item.CompletedBytes == 0) return;
            started = true;
            Assert.False(File.Exists(target));
            if (phase != "Planning output")
            {
                temporary = Assert.Single(Directory.GetFiles(StagedFolder, "*.part"));
                Assert.Empty(new ModelStore(_profile.Home, _host.RedactCredentials, _host.Pause.EnsureRunning).List(Token));
            }
            switch (action)
            {
                case "preflight" or "copy" or "verification":
                    File.Move(paths[^1], paths[^1] + ".original");
                    File.Copy(paths[^1] + ".original", paths[^1]);
                    break;
                case "tamper":
                    using (var stream = new FileStream(temporary!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    {
                        stream.Position = stream.Length - 1;
                        stream.WriteByte(111);
                    }
                    break;
                case "replace-temporary":
                    File.Move(temporary!, temporary + ".outside");
                    File.WriteAllText(temporary!, "replacement");
                    break;
                case "race": File.WriteAllText(target, "operator-owned"); break;
            }
        });
        var error = await Record.ExceptionAsync(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            reviewed = true;
            return Task.FromResult(true);
        }, report, Token));
        Assert.True(started);
        Assert.Equal(action != "preflight", reviewed);
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        if (action == "race") Assert.Equal("operator-owned", await File.ReadAllTextAsync(target, Token));
        else Assert.False(File.Exists(target));
        if (action == "replace-temporary") Assert.Equal("replacement", await File.ReadAllTextAsync(temporary!, Token));
        else Assert.False(File.Exists(temporary));
        Assert.Empty(await _host.ListStagedModelsAsync(Token));
    }

    [Fact]
    public async Task ModelAssemblyChecksLargeWeightsWhileBytesAreStillInFlight()
    {
        var paths = AssemblyParts();
        var part = GgufFixture.Build([("split.no", (ushort)1), ("split.tensors.count", 2), ("split.count", (ushort)2)],
            [new("output.weight", 0, [1024, 4608])], dataBytes: 18 * 1024 * 1024);
        await File.WriteAllBytesAsync(paths[^1], part, Token);
        bool midway = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var progress = new ObserveAssembly(item =>
        {
            if (item.Phase != "Assembling model" || item.CompletedBytes <= 0 ||
                item.CompletedBytes >= item.TotalBytes) return;
            string temporary = Assert.Single(Directory.GetFiles(StagedFolder));
            Assert.EndsWith(".part", temporary);
            Assert.InRange(new FileInfo(temporary).Length, 1, item.TotalBytes - 1);
            midway = true;
            stop.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.MergeModelAsync(paths[0], Allow, progress, stop.Token));
        Assert.True(midway);
        Assert.Empty(Directory.GetFiles(StagedFolder));
        Assert.Equal(part, await File.ReadAllBytesAsync(paths[^1], Token));
    }

    [Fact]
    public async Task ModelAssemblyShutdownAbandonsALateApprovalAndReleasesEveryInput()
    {
        var profile = new Profile(_profile.Root, "shutdown");
        var paths = AssemblyParts(true);
        var reviewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<LocalModels.StagedModel?> pending;
        using (var host = new AgentHost(profile, _ => throw new InvalidOperationException()))
        {
            pending = host.MergeModelAsync(paths[0], (_, _) =>
            {
                reviewed.TrySetResult();
                return decision.Task;
            }, token: Token);
            await reviewed.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Token));
        decision.SetResult(true);
        Assert.False(Directory.Exists(Path.Join(profile.Home, "models")));
        foreach (var part in paths)
        {
            using var exclusive = File.Open(part, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(exclusive.Length > 0);
        }
    }

    [Fact]
    public async Task ModelAssemblyCompetingClientsPublishOnlyOneReviewedFile()
    {
        var paths = AssemblyParts();
        PrivateModels();
        var profile = new Profile(_profile.Root, _profile.Name);
        using var peer = new AgentHost(profile, _ => throw new InvalidOperationException());
        var reviewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int approvals = 0;
        async Task<Exception?> Start(AgentHost host)
        {
            return await Record.ExceptionAsync(() => host.MergeModelAsync(paths[0], (_, _) =>
            {
                if (Interlocked.Increment(ref approvals) == 2) reviewed.TrySetResult();
                return decision.Task;
            }, token: Token));
        }
        var submissions = Task.WhenAll(Start(_host), Start(peer));
        try { await reviewed.Task.WaitAsync(TimeSpan.FromSeconds(15), Token); }
        finally { decision.TrySetResult(true); }
        var outcomes = await submissions.WaitAsync(TimeSpan.FromSeconds(20), Token);
        Assert.Single(outcomes, error => error == null);
        Assert.Single(outcomes, error => error is IOException);
        var copy = Assert.Single(await _host.ListStagedModelsAsync(Token));
        Assert.Equal([copy.ModelPath], Directory.GetFiles(StagedFolder));
        Assert.Equal(GgufFixture.Combined(), await File.ReadAllBytesAsync(copy.ModelPath, Token));
    }

    [Fact]
    public async Task ModelAssemblyAppliesCurrentSecretPolicyAgainAfterApproval()
    {
        var paths = AssemblyParts(stem: "future-credential");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => _host.MergeModelAsync(paths[0], (_, _) =>
        {
            _host.Configure(_host.Settings, "future-credential");
            return Task.FromResult(true);
        }, token: Token));
        Assert.DoesNotContain("future-credential", error.Message);
        Assert.False(Directory.Exists(StagedFolder));
        Assert.Empty(_routes);
    }
}
