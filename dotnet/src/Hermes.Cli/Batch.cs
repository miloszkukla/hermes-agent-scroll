using System.Text;
using System.Text.Json;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static (string? Id, string Prompt) ParseBatchItem(string line)
    {
        if (!line.TrimStart().StartsWith('{'))
            return (null, line);
        using var document = JsonDocument.Parse(line);
        var item = document.RootElement;
        string? Read(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        return (Read("id"), Read("prompt") ?? Read("query") ?? Read("input") ??
            throw new ArgumentException("Expected a JSON string field named prompt, query or input."));
    }

    private async Task<int> BatchAsync(CancellationToken token)
    {
        if (_args.Has("resume") || _args.Has("continue") || _args.Has("attach") || _args.Has("skills") ||
            _args.Has("query") || _args.Has("query-file") || _args.StreamJson)
            throw new ArgumentException("Batch takes independent prompts as text or JSON lines via --input.");
        string source = _args.Get("input") ?? _args.At(1) ?? "-";
        string destination = _args.Get("output") ?? "-";
        if (source != "-" && destination != "-" && Path.GetFullPath(source) == Path.GetFullPath(destination))
            throw new ArgumentException("Input and output must use different files.");
        using var sourceFile = source == "-" ? null : File.OpenText(source);
        var options = new FileStreamOptions { Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.Read };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var targetFile = destination == "-" ? null : new StreamWriter(destination, new UTF8Encoding(false), options);
        var reader = sourceFile ?? input;
        var writer = targetFile ?? output;
        int lineNumber = 0, failures = 0;
        var budget = RunBudget();
        var mode = _args.Has("read-only") || _args.Has("access") && _host.Settings.Access == AccessMode.ReadOnly
            ? AccessMode.ReadOnly : AccessMode.Chat;
        string? workspace = mode == AccessMode.Chat ? null : ChatWorkspace();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            string? id = null, session = null, error = null, answer = null;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (budget.HasValue)
                cancel.CancelAfter(budget.Value);
            try
            {
                (id, string prompt) = ParseBatchItem(line);
                if (HasLiveInvitation(id))
                {
                    id = null;
                    throw new ArgumentException(InvitationRefusal);
                }
                GuardWriteControl(prompt);
                ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
                _host.Pause.EnsureRunning();
                session = _host.CreateChat(workspace: workspace).Id;
                var reply = await _host.SendAsync(session, prompt, cancellationToken: cancel.Token,
                    unattended: true, accessOverride: mode, workspaceOnly: true, expectedWorkspace: workspace);
                answer = reply.Content;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                failures++;
                error = SafeError(ex);
            }
            await writer.WriteLineAsync(JsonSerializer.Serialize(new
            {
                line = lineNumber, id, session_id = session, text = answer, error
            }, Json));
            await writer.FlushAsync(token);
        }
        return failures == 0 ? 0 : 1;
    }
}
