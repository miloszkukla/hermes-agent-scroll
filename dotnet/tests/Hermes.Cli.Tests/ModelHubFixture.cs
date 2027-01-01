using System.Text.RegularExpressions;
using Hermes.Application;
using Hermes.Core;
using Hermes.LocalModels;

namespace Hermes.Cli.Tests;

internal sealed class ModelHubFixture : StringWriter, IModelHubFixture
{
    internal const string Repo = "example/Tiny-GGUF";
    internal const string Standalone = "Q4/Tiny-Q4.gguf";
    internal const string Split = "Q8/Tiny-00001-of-00002.gguf";
    internal const string Query = "tiny gguf";
    internal const string Hidden = "untrusted-private-example";
    internal static readonly string Revision = new('c', 40);
    internal static readonly string Assembled = new('f', 64);
    private readonly string _root = Directory.CreateTempSubdirectory("hermes-hub-cli-").FullName;
    private readonly Queue<ConsoleKeyInfo> _batch = [];

    public bool Foreground { get; set; } = true;
    public (int Width, int Height) Size { get; set; } = (180, 55);
    internal string? Fault { get; init; }
    internal Func<int, string, string>? Answer { get; set; }
    internal Action? DuringDownload { get; set; }
    internal IReadOnlyList<HubHit> Hits { get; init; } = [new(Repo, 12345, 37)];
    internal HubRepository Snapshot { get; init; } = new(Repo, Revision, [Build(1), Build(2)]);
    internal List<string> Calls { get; } = [];
    internal List<string> Approved { get; } = [];
    internal HubBuild? Selected { get; private set; }
    internal int Publications { get; private set; }
    internal int Challenges { get; private set; }
    internal int Pages { get; private set; }
    internal bool ProviderAttempted { get; private set; }
    internal ApprovalHandler? LastApproval { get; private set; }
    internal string Target(string digest, long bytes) => Path.Combine(_root, "profiles", "demo", "models", $"model-{digest}-{bytes}.gguf");

    internal static HubBuild Build(int parts)
    {
        var entries = Enumerable.Range(1, parts).Select(i => new HubMember(
            parts == 1 ? Standalone : FormattableString.Invariant($"Q8/Tiny-{i:D5}-of-{parts:D5}.gguf"),
            i * 1024, i.ToString("x64")));
        return new(Repo, Revision, "Tiny", entries, "About 4 GiB RAM. This is only an estimate.");
    }

    internal void Buffer(string input)
    {
        foreach (char c in input)
            _batch.Enqueue(new(c, c switch
            {
                '\r' => ConsoleKey.Enter, '\u001b' => ConsoleKey.Escape, '\b' => ConsoleKey.Backspace, _ => 0
            }, false, false, false));
    }

    public override void WriteLine(string? value)
    {
        var challenge = Regex.Match(value ?? "", @"^Type ((HUB|NEXT) [A-F0-9]{6}) to ");
        if (!challenge.Success)
        {
            base.WriteLine(value);
            return;
        }
        string expected = challenge.Groups[1].Value;
        if (expected.StartsWith("NEXT ", StringComparison.Ordinal)) Pages++;
        Challenges++;
        string answer = Answer?.Invoke(Challenges, expected) ?? expected;
        if (answer != "wait") Buffer(answer + "\r");
    }

    internal async Task<CliResult> RunAsync(string[] args, bool attended = true, CancellationTokenSource? cancel = null)
    {
        using var errors = new StringReader("");
        using var output = new StringWriter();
        var app = new CliApplication(errors, output, this, attended,
            _ => { ProviderAttempted = true; throw new InvalidOperationException(Hidden); })
        {
            InputKeys = new(() => _batch.Dequeue(), () => _batch.Count > 0),
            ModelHubFixture = this
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, cancel?.Token ?? default);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        int code = await app.RunAsync(["--home", _root, "--profile", "demo", "local", .. args], limit.Token);
        return new(code, output.ToString(), ToString());
    }

    private async Task<bool> RequestAsync(string name, string details, ApprovalHandler approval, CancellationToken token)
    {
        LastApproval = approval;
        if (Fault == "skip") return true;
        if (name is "local_hub_search" or "local_hub_inspect")
            details = "Profile   " + (Fault == "wrong-profile" ? Hidden : "demo") + "\n" + details;
        if (Fault == "windows") details = details.Replace("\n", "\r\n", StringComparison.Ordinal);
        if (Fault == "wrong-scope") details += "-different";
        if (Fault == "return") details += "\r" + Hidden;
        if (Fault == "lost-destination" && name == "local_download") details = details.Split("\nDestination")[0];
        if (Fault == "missing" && name == "local_download") details = Repo;
        if (Fault == "hidden") details += "\u001b[2J" + Hidden;
        if (Fault == "oversized") details += new string('x', 32 * 1024);
        if (Fault == "many-lines") details += new string('\n', 128);
        var request = new ApprovalRequest(Fault == "wrong" ? "other" : name, "Review this request?", details);
        bool consent = await approval(request, token);
        if (Fault == "twice") await approval(request, token);
        if (consent) Approved.Add(name);
        return consent;
    }

    public async Task<IReadOnlyList<HubHit>?> SearchAsync(string query, ApprovalHandler approval, CancellationToken token)
    {
        Calls.Add("search " + query);
        return await RequestAsync("local_hub_search", $"Search   {query}", approval, token) ? Hits : null;
    }

    public async Task<HubRepository?> InspectAsync(string repository, ApprovalHandler approval, CancellationToken token)
    {
        Calls.Add("inspect " + repository);
        if (!await RequestAsync("local_hub_inspect", $"Repository   {repository}", approval, token)) return null;
        if (Fault == "throw") throw new IOException("https://unexpected.invalid/?signed=" + Hidden);
        return Snapshot;
    }

    public async Task<StagedModel?> DownloadAsync(HubBuild build, ApprovalHandler approval,
        IProgress<ModelStageProgress> progress, CancellationToken token)
    {
        Calls.Add("download " + build.FirstPath);
        Selected = build;
        string digest = build.Split ? Assembled : build.Members[0].Sha256;
        long bytes = build.Split ? build.Bytes - 100 : build.Bytes;
        string target = Target(digest, bytes);
        string manifest = HubNames.Manifest(build) + "\nCheck the license and publisher.\n" + build.Fit;
        var destination = build.Split ? Path.GetDirectoryName(target) : target;
        if (Fault == "wrong-folder") destination = Path.Join(_root, Hidden);
        if (Fault == "wrong-file") destination = Target(new string('e', 64), bytes);
        if (!await RequestAsync("local_download", manifest + "\nDestination   " + destination, approval, token))
            return null;
        DuringDownload?.Invoke();
        token.ThrowIfCancellationRequested();
        string phase = build.Split ? "Downloading parts" : "Downloading model";
        progress.Report(new(phase, 1, build.Bytes));
        progress.Report(new(phase, 2, build.Bytes));
        progress.Report(new(phase, build.Bytes, build.Bytes));
        progress.Report(new(Hidden, build.Bytes, build.Bytes));
        if (build.Split && Fault != "missing-merge" &&
            !await RequestAsync("local_merge", manifest + "\nDestination   " + target + "\nSHA-256   " + digest, approval, token))
            return null;
        if (Fault == "post-transfer") throw new IOException(Hidden);
        if (Fault == "unexpected-path") target = Path.Join(_root, Hidden);
        if (Fault == "different-file") target = Target(new string('e', 64), bytes);
        Publications++;
        progress.Report(new("Verifying model", bytes, bytes));
        return new(Hidden, target, bytes, DateTimeOffset.UtcNow);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Directory.Exists(_root)) Directory.Delete(_root, true);
        base.Dispose(disposing);
    }
}
