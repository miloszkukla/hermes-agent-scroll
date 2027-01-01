using System.Security.Cryptography;
using System.Text;
using Hermes.Core;
using Hermes.LocalModels;
using Hermes.LocalModels.Tests;

namespace Hermes.Application.Tests;

public sealed partial class HubAssemblyTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private readonly string _home = Directory.CreateTempSubdirectory("hermes-hub-assembly-").FullName;
    private string Library => Path.Join(_home, "models");
    private static readonly ApprovalHandler Allow = (_, _) => Task.FromResult(true);

    private sealed class Reporter(Action<ModelStageProgress> action) : IProgress<ModelStageProgress>
    {
        public void Report(ModelStageProgress value) => action(value);
    }

    private sealed class Transfer(byte[][] payloads) : IHubTransport
    {
        internal readonly List<HubMember> Members = [];
        internal readonly List<Stream> Sinks = [];
        internal Action<int>? Started { get; set; }
        internal Action<int>? Halfway { get; set; }
        internal TaskCompletionSource? Stall { get; init; }

        public Task<byte[]> SearchAsync(string query, Action authorize, CancellationToken token) => throw new NotSupportedException();
        public Task<byte[]> InspectAsync(string repository, Action authorize, CancellationToken token) => throw new NotSupportedException();

        public async Task CopyAsync(HubBuild build, HubMember member, Stream output, Action authorize, Action<long> progress,
            CancellationToken token, Action? checkRequest = null)
        {
            checkRequest?.Invoke();
            int index = Members.Count;
            Assert.Same(build.Members[index], member);
            Assert.False(output.CanSeek);
            Assert.False(output.CanRead);
            Assert.True(output.CanWrite);
            Assert.IsNotType<FileStream>(output);
            Members.Add(member);
            Sinks.Add(output);
            authorize();
            Started?.Invoke(index);
            var bytes = payloads[index];
            int half = bytes.Length / 2;
            await output.WriteAsync(bytes.AsMemory(0, half), token);
            progress(half);
            Halfway?.Invoke(index);
            if (Stall != null) await Stall.Task;
            authorize();
            output.Write(bytes, half, bytes.Length - half);
            progress(bytes.Length);
        }
    }

    private static HubBuild Build(byte[][] parts) => new("Hermes/synthetic", new string('a', 40), "Small", parts.Select((p, i) =>
        new HubMember(FormattableString.Invariant($"subset/weights-{i + 1:D5}-of-{parts.Length:D5}.gguf"), p.Length, Digest(p))),
        "Synthetic estimate");

    private ModelStore Store(Action? authorize = null, Func<string, long?>? free = null) =>
        new(_home, value => value, authorize ?? (() => { }), free ?? (_ => 1L << 35));

    private void EmptyProfile()
    {
        Assert.Empty(Directory.GetFiles(_home, "*", SearchOption.AllDirectories));
        Assert.Empty(Store().List(Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SecondApprovalIdentifiesEveryDownloadedMemberAndTheExactPrivateArtifact(bool metadataOnlyFirst)
    {
        if (!ModelStore.HubSplitSupported) return;
        byte[][] data = GgufFixture.Split(metadataOnlyFirst);
        byte[] expected = GgufFixture.Combined();
        var build = Build(data);
        using var folder = new ModelFolder(_home);
        var target = folder.Target(Digest(expected), expected.Length);
        var transport = new Transfer(data);
        var seen = new List<ModelStageProgress>();
        var decisions = 0;
        var model = await Store().PublishHubSplitAsync(folder, build, transport, (request, _) =>
        {
            decisions++;
            Assert.Equal("local_merge", request.ToolName);
            Assert.Contains(HubNames.Manifest(build), request.Details);
            Assert.Contains(target, request.Details);
            Assert.Contains(Digest(expected), request.Details);
            Assert.Contains($"{expected.Length} bytes", request.Details);
            Assert.Contains($"{build.Bytes + expected.Length} bytes", request.Details);
            Assert.Contains("Estimated RAM", request.Details);
            Assert.Contains("private temporary", request.Details);
            Assert.DoesNotContain("Synthetic split", request.Details);
            Assert.True(Encoding.UTF8.GetByteCount(request.Details) <= 32768);
            Assert.True(request.Details.Split('\n').Length <= 128);
            Assert.Equal(build.Members, transport.Members);
            Assert.False(Directory.Exists(Library));
            Assert.Equal(["Downloading parts", "Verifying parts", "Planning output"], seen.Select(p => p.Phase).Distinct());
            Assert.All(transport.Sinks, sink => Assert.Throws<ObjectDisposedException>(() => sink.WriteByte(0)));
            if (OperatingSystem.IsLinux()) Assert.Empty(Directory.GetFileSystemEntries(_home));
            return Task.FromResult(true);
        }, new Reporter(seen.Add), Token);
        Assert.NotNull(model);
        Assert.Equal(1, decisions);
        Assert.Equal(target, model.ModelPath);
        Assert.Equal(expected, await File.ReadAllBytesAsync(target, Token));
        Assert.Equal(target, Assert.Single(Directory.GetFiles(_home, "*", SearchOption.AllDirectories)));
        Assert.Equal(model.Model, Assert.Single(Store().List(Token)).Model);
        Assert.Equal(["Downloading parts", "Verifying parts", "Planning output", "Rechecking parts",
            "Assembling model", "Verifying model"], seen.Select(p => p.Phase).Distinct());
        foreach (var phase in seen.GroupBy(p => p.Phase))
        {
            var bytes = phase.Key.EndsWith("parts", StringComparison.Ordinal) ? build.Bytes : expected.Length;
            Assert.Equal(0, phase.First().CompletedBytes);
            Assert.Equal(bytes, phase.Last().CompletedBytes);
            Assert.All(phase, report => Assert.Equal(bytes, report.TotalBytes));
        }
        folder.Verify();
    }

    [Fact]
    public async Task DeclineNeverCreatesEvenAnEmptyLibraryOrLeavesAReusableSource()
    {
        if (!ModelStore.HubSplitSupported) return;
        byte[][] data = GgufFixture.Split();
        var transport = new Transfer(data);
        using var folder = new ModelFolder(_home);
        Assert.Null(await Store().PublishHubSplitAsync(folder, Build(data), transport, (_, _) =>
            Task.FromResult(false), null, Token));
        Assert.Empty(Directory.GetFileSystemEntries(_home));
        Assert.All(transport.Sinks, sink => Assert.Throws<ObjectDisposedException>(() => sink.WriteByte(9)));
        folder.Verify();
    }

    [Theory]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("wrong-digest")]
    [InlineData("malformed")]
    [InlineData("wrong-order")]
    public async Task UntrustedTransferCannotSupplyDifferentOrInvalidParts(string mutation)
    {
        if (!ModelStore.HubSplitSupported) return;
        var data = GgufFixture.Split();
        if (mutation == "malformed") data[0][0] ^= 0x40;
        if (mutation == "wrong-order") Array.Reverse(data);
        var build = Build(data);
        if (mutation == "short") data[1] = data[1][..^1];
        if (mutation == "long") data[1] = [.. data[1], 0];
        if (mutation == "wrong-digest") data[1][^1] ^= 1;
        var transport = new Transfer(data);
        using var folder = new ModelFolder(_home);
        bool reviewed = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => Store().PublishHubSplitAsync(folder, build, transport,
            (_, _) => { reviewed = true; return Task.FromResult(true); }, null, Token));
        Assert.False(reviewed);
        Assert.All(transport.Sinks, stream => Assert.False(stream.CanWrite));
        Assert.Empty(Directory.GetFileSystemEntries(_home));
    }

    [Fact]
    public async Task AlreadyPresentOutputIsNeverOverwrittenOrReviewedAgain()
    {
        if (!ModelStore.HubSplitSupported) return;
        var input = GgufFixture.Split();
        using var folder = new ModelFolder(_home);
        var first = await Store().PublishHubSplitAsync(folder, Build(input), new Transfer(input), Allow, null, Token);
        Assert.NotNull(first);
        bool askedAgain = false;
        await Assert.ThrowsAsync<IOException>(() => Store().PublishHubSplitAsync(folder, Build(input), new Transfer(input),
            (_, _) => { askedAgain = true; return Task.FromResult(true); }, null, Token));
        Assert.False(askedAgain);
        Assert.Equal(GgufFixture.Combined(), await File.ReadAllBytesAsync(first.ModelPath, Token));
        Assert.Equal(first.ModelPath, Assert.Single(Directory.GetFiles(_home, "*", SearchOption.AllDirectories)));
    }

    public void Dispose() => Directory.Delete(_home, recursive: true);
}
