using System.Security.Cryptography;
using System.Text;
using Hermes.Application;
using Hermes.Core;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> ModelAssemblyAsync(CancellationToken token)
    {
        const string usage = "Use local merge FIRST_PART or local verify FILE.gguf [--json].";
        bool merge = _args.Action == "merge";
        if (_args.At(3) != null) throw new ArgumentException(usage);
        foreach (string key in _args.Keys)
        {
            if (key is "home" or "profile" || !merge && key is "json" or "format") continue;
            throw new ArgumentException($"Unsupported local {_args.Action} option --{key}.");
        }
        if (_args.Get("format") is not (null or "text" or "json") || _args.Has("json") && _args.Has("format"))
            throw new ArgumentException("Choose either --json or --format text|json.");
        string selected = _args.Require(2, usage);
        bool listed = !merge && ModelFolder.TryManagedName(selected, out _, out _);
        string path = listed ? selected : LocalModelPath(selected);
        if (merge && !LocalTerminal)
            throw new ArgumentException("Local assembly needs an interactive terminal with input, output and diagnostics attached.");

        token.ThrowIfCancellationRequested();
        string? home = _args.Get("home");
        string name = _args.Get("profile") ?? "default";
        var progress = LocalTerminal ? new AssemblyProgress(diagnostics) : null;
        if (!merge)
        {
            // Profile normally creates new directories. Verification must use an existing profile only.
            string root = home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesDotNet");
            if (!Profile.ValidName(name) || !Directory.Exists(Path.Combine(root, "profiles", name)))
                throw new ArgumentException("Choose an existing private profile and one of its staged models.");
            var profile = new Profile(root, name);
            if (listed) path = Path.Join(profile.Home, "models", selected);
            var verified = await AgentHost.VerifyStagedModelAsync(profile, path, progress, token);
            var file = verified.Copy;
            string fileName = Path.GetFileName(file.ModelPath);
            return Print(new { file.Model, fileName, file.FileBytes, verified.Sha256 },
                $"Verified   {file.Model}   {Size(file.FileBytes)}\n{fileName}\nSHA-256   {verified.Sha256}");
        }

        using var host = new AgentHost(new Profile(home, name), createProvider);
        _host = host;
        UseEditor();
        diagnostics.WriteLine("Checking the local GGUF parts. Press Ctrl+C to cancel.");
        var copy = await host.MergeModelAsync(path, Review, progress, token);
        if (copy == null)
            diagnostics.WriteLine("Model assembly declined.");
        else
            output.WriteLine($"Assembled {copy.Model}   {Size(copy.FileBytes)}\n{copy.ModelPath}");
        return 0;

        async Task<bool> Review(ApprovalRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string preview = $"Profile   {name}\n{request.Description}\n{request.Details}";
            if (!LocalTerminal || request.ToolName != "merge_model" || string.IsNullOrEmpty(request.Details) ||
                Encoding.UTF8.GetByteCount(request.Details) > 64 * 1024 ||
                preview.Any(c => c == '\t' || UnsafePreviewCharacter(c)) || host.RedactCredentials(preview) != preview)
                throw new InvalidOperationException("The whole assembly review must be visible without redaction or hidden characters.");
            PrintTerminalPreview(preview);
            DiscardTerminalInput(ct);
            string challenge = "MERGE " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));
            diagnostics.Write($"Type {challenge} to assemble, or press Enter to decline. ");
            diagnostics.Flush();
            string? answer = await ReadLineAsync(ct);
            ct.ThrowIfCancellationRequested();
            return LocalTerminal && answer == challenge;
        }
    }

    // Synchronous reporting keeps the projection and approval prompt in order even for tiny sets.
    private sealed class AssemblyProgress(TextWriter writer) : IProgress<ModelStageProgress>
    {
        private string? _phase;
        private int _step = -1;

        public void Report(ModelStageProgress value)
        {
            if (value.TotalBytes <= 0 || value.CompletedBytes < 0 || value.CompletedBytes > value.TotalBytes) return;
            int percent = (int)(100m * value.CompletedBytes / value.TotalBytes);
            int step = percent / 10;
            if (value.Phase == _phase && step <= _step) return;
            _phase = value.Phase;
            _step = step;
            writer.WriteLine($"{value.Phase}   {percent}%   {Size(value.CompletedBytes)} of {Size(value.TotalBytes)}");
            writer.Flush();
        }
    }
}
