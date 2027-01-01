using System.Globalization;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.LocalModels;
using static Hermes.LocalModels.LocalModelInspector;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private bool LocalTerminal => CanAsk &&
        (!ReferenceEquals(input, Console.In) || !Console.IsInputRedirected) &&
        (!ReferenceEquals(output, Console.Out) || !Console.IsOutputRedirected) &&
        (!ReferenceEquals(diagnostics, Console.Error) || !Console.IsErrorRedirected);

    private async Task<int> LocalModelsAsync(CancellationToken token)
    {
        if (_args.Action is "search" or "remote" or "download")
            return await ModelHubAsync(token);
        if (_args.Action is "catalog" or "list" or "stage")
            return await ModelCatalogAsync(token);
        if (_args.Action is "merge" or "verify")
            return await ModelAssemblyAsync(token);
        const string usage = "Use local catalog, local list, local stage FILE.gguf, local merge FIRST_PART, local verify FILE.gguf, local inspect FILE.gguf [--json] or local chat FILE.gguf --executable PATH. " + ModelHubUsage;
        if (_args.Action is not ("inspect" or "chat") || _args.At(3) != null)
            throw new ArgumentException(usage);
        bool inspect = _args.Action == "inspect";
        foreach (string key in _args.Keys)
        {
            if (key is "home" or "profile" or "context-window") continue;
            if (inspect ? key is "json" or "format" : key is "executable" or "output-tokens") continue;
            throw new ArgumentException($"Unsupported local {_args.Action} option --{key}.");
        }
        string model = LocalModelPath(_args.Require(2, usage));
        int? context = _args.Number("context-window");
        if (context is < LocalCapacity.MinimumContext)
            throw new ArgumentException("Choose a context window of at least 4096 tokens.");
        if (inspect)
        {
            if (_args.Get("format") is not (null or "text" or "json"))
                throw new ArgumentException("Choose text or JSON for local inspection.");
            return PrintLocalModel(await InspectAsync(model, context, token));
        }

        if (!LocalTerminal)
            throw new ArgumentException("Local chat needs an interactive terminal with input, output and diagnostics attached.");
        string server = _args.Get("executable") ?? throw new ArgumentException(usage);
        if (!Path.IsPathFullyQualified(server))
            throw new ArgumentException("Supply an absolute path to the trusted llama-server executable.");
        int? outputTokens = _args.Number("output-tokens");
        if (outputTokens is <= 0)
            throw new ArgumentException("Choose a positive output token limit.");

        var profile = new Profile(_args.Get("home"), _args.Get("profile") ?? "default");
        using var host = new AgentHost(profile, createProvider, reports, createPortal?.Invoke());
        _host = host;
        UseEditor();
        await using var local = await host.StartLocalModelAsync(model, server, ApproveLaunch, context, outputTokens, token);
        if (local == null)
        {
            diagnostics.WriteLine("Local launch declined.");
            return 0;
        }
        return await LocalChatAsync(local, token);

        async Task<bool> ApproveLaunch(ApprovalRequest request, CancellationToken ct)
        {
            diagnostics.WriteLine("Profile   " + Clean(profile.Name));
            if (!LocalTerminal || !await ApproveTerminalSelectionAsync(request, ct)) return false;
            diagnostics.WriteLine("Starting llama-server. Press Ctrl+C to cancel.");
            return true;
        }
    }

    private static string LocalModelPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Do not collapse parent segments before the host can check linked ancestors.
        if (path.Split(['/', '\\']).Contains("..") || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Choose a local model path without parent segments or network prefixes.");
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(path);
    }

    private static string ModelLabel(string label) => SecretRedactor.Redact(string.Concat(label.Where(c =>
        !char.IsControl(c) && char.GetUnicodeCategory(c) is not (UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))));

    private int PrintLocalModel(LocalModelInfo info)
    {
        var header = info.Header;
        var ram = info.Hardware;
        var fit = info.Fit;
        string model = ModelLabel(info.Model);
        string? name = header.Name == null ? null : ModelLabel(header.Name);
        string architecture = ModelLabel(header.Architecture);
        var report = new
        {
            model, info.ContextLength, info.OutputTokens,
            header = new
            {
                header.Role, header.Version, name, architecture, header.FileType, header.FileBytes,
                header.TensorBytes, header.TensorCount, header.ContextLength, header.BlockCount,
                header.EmbeddingLength, header.HeadCount, header.KvHeadCount, header.VocabularySize
            },
            info.Hardware, info.Fit
        };
        var text = new List<string>
        {
            $"Model   {name ?? model}   •   {architecture}   •   GGUF v{header.Version}   •   {header.Role}",
            $"Local model ID   {model}",
            $"File   {Size(header.FileBytes)}   •   {header.TensorCount:N0} tensors   •   {Size(header.TensorBytes)} of weights",
            $"Model context   {header.ContextLength?.ToString("N0") ?? "unknown"}",
            $"Selected context   {info.ContextLength:N0} tokens   •   output limit   {info.OutputTokens:N0}",
            $"CPU   {ram.Architecture}   •   {ram.LogicalProcessors} logical processors",
            $"Memory   {Size(ram.AvailableBytes)} available   •   budget   {Size(fit.BudgetBytes)}",
            $"Estimated use   {Size(fit.RequiredBytes)}   •   cache   {Size(fit.CacheBytes)}   •   overhead   {Size(fit.OverheadBytes)}",
            $"CPU estimate   {fit.State}   •   {fit.Detail}"
        };
        if (fit.SuggestedContext is { } suggested && suggested != info.ContextLength)
            text.Add($"Suggested context   {suggested:N0} tokens");
        return Print(report, string.Join('\n', text));
    }

    private async Task<int> LocalChatAsync(LocalModelSession local, CancellationToken token)
    {
        const string help = "Private local chat   /status   /usage   /context [all]   /pause [reason|off|status]   /draft   /q TEXT while idle   /stop interrupts this reply. /quit stops llama-server.";
        diagnostics.WriteLine(help);
        bool first = true;
        string? held = null;
        while (local.IsRunning && !local.Completion.IsCompleted)
        {
            // A stopped process must end the prompt even if the terminal is idle.
            using var prompt = CancellationTokenSource.CreateLinkedTokenSource(token);
            PrepareBar(local.SessionId, local.Model, local.ContextLength);
            var pending = PromptAsync(prompt.Token);
            if (await Task.WhenAny(pending, local.Completion) != pending)
                await prompt.CancelAsync();
            string? line;
            try { line = await pending; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { break; }
            token.ThrowIfCancellationRequested();
            if (!local.IsRunning || local.Completion.IsCompleted) break;
            if (line == null) return 0;
            if (string.IsNullOrWhiteSpace(line)) continue;
            bool controls = _editor?.LiteralInput != true;
            if (WriteControlReason(line, allowNavigation: controls) is { } refusal)
            {
                diagnostics.WriteLine(refusal);
                continue;
            }
            if (controls && line.Trim().Equals("/draft", StringComparison.OrdinalIgnoreCase) && held != null)
                line = held;
            else if (controls && QueueCommand.IsCommand(line))
            {
                if (LocalQueueCommand(line, held != null, active: false, out _) is not { } text) continue;
                line = text;
            }
            else if (controls && line.TrimStart().StartsWith('/'))
            {
                var (command, argument) = SplitCommand(line);
                if (TerminalNavigation(TerminalSurface.Local, command, argument)) continue;
                if (command is "/status" or "/usage" or "/context" or "/ctx")
                {
                    try
                    {
                        if (command is "/context" or "/ctx")
                            ShowContext(local.SessionId, ExpandedContext(argument), token);
                        else
                        {
                            if (argument.Length != 0) throw new ArgumentException(ReportArgumentsRefusal);
                            if (command == "/status")
                            {
                                output.WriteLine($"Model   {ModelLabel(local.Model)}   •   context   {local.ContextLength}   •   output limit   {local.OutputTokens}");
                                output.WriteLine("Chat only   •   no tools or provider fallback");
                            }
                            ShowSessionReport(local.SessionId, null, local.Model, command == "/status", token);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        diagnostics.WriteLine(SafeError(ex));
                    }
                    continue;
                }
                if (BackgroundCommand.IsCommand(command))
                {
                    diagnostics.WriteLine(LocalBackgroundUnavailable);
                    continue;
                }
                if (command == "/pause")
                {
                    try { PauseSlash(argument); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { diagnostics.WriteLine(SafeError(ex)); }
                    continue;
                }
                if (command is "/prompt" or "/compose")
                {
                    diagnostics.WriteLine(LocalComposeUnavailable);
                    continue;
                }
                if (command is "/plan" or "/init")
                {
                    diagnostics.WriteLine(LocalPlanUnavailable);
                    continue;
                }
                switch (line.Trim().ToLowerInvariant())
                {
                    case "/quit" or "/exit":
                        return 0;
                    case "/help" or "/?":
                        output.WriteLine(help);
                        output.WriteLine(TerminalCatalog.Help);
                        break;
                    case "/draft":
                        diagnostics.WriteLine("There is no held message.");
                        break;
                    default:
                        diagnostics.WriteLine("Command unavailable in local chat. " + help);
                        break;
                }
                continue;
            }
            held = null;
            bool stopped = false;
            int code = await RunTurnAsync(local.SessionId, local.Model, (callbacks, ct) =>
                LocalModelTurnAsync(local, line, callbacks, () => stopped = true, ct),
                first, token, onPaused: () => held = line);
            if (held != null)
            {
                diagnostics.WriteLine("Not sent. After resuming, use /draft to retry this input.");
                continue;
            }
            if (code == 130 && stopped && local.IsRunning) continue;
            if (code != 0) return code;
            first = false;
        }
        token.ThrowIfCancellationRequested();
        diagnostics.WriteLine("The selected local server stopped. No other provider was used.");
        return 1;
    }
}
