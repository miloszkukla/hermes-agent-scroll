using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Hermes.Application;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.LocalModels.Tests;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    // Exercise the real metadata parser, profile binding, one-shot reviews, transfer and
    // publication. Only the anonymous HTTPS boundary is replaced with in-memory bytes.
    private sealed class OfflineHub(bool split, bool tamper) : IHubTransport
    {
        private readonly byte[][] _payloads = split ? GgufFixture.Split() : [GgufFixture.Model(name: "Small public fixture")];
        internal List<string> Calls { get; } = [];
        internal string OutputHash => ModelDigest(split ? GgufFixture.Combined() : _payloads[0]);
        private string Name(int i) => split ? $"notes-Q4-0000{i + 1}-of-00002.gguf" : "notes-Q4.gguf";

        public Task<byte[]> SearchAsync(string query, Action authorize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            authorize();
            Calls.Add("search " + query);
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { id = HubName, @private = false, gated = false, disabled = false, downloads = 9, likes = 1 }
            }));
        }

        public Task<byte[]> InspectAsync(string repository, Action authorize, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            authorize();
            Calls.Add("inspect " + repository);
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = HubName, @private = false, gated = false, disabled = false, sha = HubCommit,
                siblings = _payloads.Select((data, i) => new
                {
                    rfilename = Name(i), size = data.Length, lfs = new { size = data.Length, sha256 = ModelDigest(data) }
                }).Reverse()
            }));
        }

        public async Task CopyAsync(HubBuild build, HubMember member, Stream output, Action authorize,
            Action<long> progress, CancellationToken token, Action? checkRequest = null)
        {
            token.ThrowIfCancellationRequested();
            authorize();
            checkRequest?.Invoke();
            Calls.Add(member.Path);
            var position = Enumerable.Range(0, _payloads.Length).Single(i => Name(i) == member.Path);
            var bytes = _payloads[position].ToArray();
            if (tamper) bytes[^1] ^= 1;
            await output.WriteAsync(bytes, token);
            progress(bytes.Length);
        }
    }

    private sealed class HubClock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        internal long Now { get; set; }
        public override long GetTimestamp() => Now;
    }

    [AvaloniaTheory]
    [InlineData("single")]
    [InlineData("split")]
    [InlineData("expired")]
    [InlineData("tampered")]
    public async Task DesktopModelHubWithRealHostChecksAgeHashesAndPublication(string mode)
    {
        var root = Directory.CreateTempSubdirectory("HermesHubDesktop-");
        bool split = mode == "split";
        var wire = new OfflineHub(split, mode == "tampered");
        var clock = new HubClock();
        var host = new AgentHost(new Profile(root.FullName), _ => throw new InvalidOperationException("No chat provider."))
        {
            HubConnection = () => wire, HubClock = clock
        };
        App.SetAppearance(host.Settings.Theme);
        var window = new MainWindow(host, new DesktopLaunch());
        try
        {
            window.Show();
            await UntilAsync(() => !string.IsNullOrEmpty(window.ChatCount.Text) || window.CurrentChat.HasWarning,
                "The empty test profile did not load.");
            Assert.Null(window.CurrentChat.Warning);
            Assert.Null(window.ModelHubActions);
            var original = host.Settings;
            var opening = window.ManageLocalModelAsync();
            var setup = await ModalAsync(window);
            Click(ButtonNamed(setup, "Model library…"));
            var library = await ChildEditorAsync(setup, "Model library");
            var hub = await OpenHubAsync(library);
            SetupInput(hub, HubInput).Text = HubQuery;
            Click(ButtonNamed(hub, "Search"));
            var search = await ChildEditorAsync(hub, "Review online search");
            Assert.Empty(wire.Calls);
            Click(search.Accept);
            await UntilAsync(() => HubShowsButton(hub, "Inspect") || hub.Error.IsVisible, "Search timed out.");
            Assert.False(hub.Error.IsVisible);
            await InspectHubAsync(hub, direct: false);
            Assert.Equal(new[] { "search " + HubQuery, "inspect " + HubName }, wire.Calls);
            Click(ButtonNamed(hub, "View files"));
            if (mode == "expired") clock.Now = 31 * 60 * 1000;
            Click(ButtonNamed(hub, "Review download"));
            bool unsupported = split && !ModelStore.HubSplitSupported;
            if (mode != "expired" && !unsupported)
            {
                var transfer = await ChildEditorAsync(hub, "Review GGUF download");
                Assert.True(VisibleLabel(transfer, HubCommit));
                Assert.True(VisibleLabel(transfer, "Destination"));
                Assert.True(VisibleLabel(transfer, "SHA-256"));
                Assert.Equal(2, wire.Calls.Count);
                Click(transfer.Accept);
            }
            if (mode is "tampered" or "expired" || unsupported)
            {
                await UntilAsync(() => hub.Error.IsVisible, "An invalid selection did not surface a failure.");
                Assert.Equal(mode == "tampered" ? 3 : 2, wire.Calls.Count);
                Assert.Empty(await host.ListStagedModelsAsync(Token));
                Click(hub.Cancel);
            }
            else
            {
                if (split)
                {
                    var second = await ChildEditorAsync(hub, "Review GGUF assembly");
                    Assert.True(VisibleLabel(second, wire.OutputHash));
                    Assert.Equal(new[] { "notes-Q4-00001-of-00002.gguf", "notes-Q4-00002-of-00002.gguf" }, wire.Calls.Skip(2));
                    Assert.Empty(await host.ListStagedModelsAsync(Token));
                    Click(second.Accept);
                }
                await UntilAsync(() => !hub.IsVisible && HubShowsButton(library, "Verify copy") || hub.Error.IsVisible,
                    "The native host did not publish the selected model.");
                Assert.False(hub.Error.IsVisible);
                var copy = Assert.Single(await host.ListStagedModelsAsync(Token));
                var verified = await host.VerifyStagedModelAsync(copy.ModelPath, token: Token);
                Assert.Equal(wire.OutputHash, verified.Sha256);
            }
            Click(library.Cancel);
            Click(setup.Cancel);
            await opening.WaitAsync(Token);
            Assert.Equal(original, host.Settings);
            Assert.Empty(host.Store.List());
        }
        finally
        {
            window.Close();
            await UntilAsync(() => !window.IsVisible, "The model browser did not stop.");
            root.Delete(true);
        }
    }
}
