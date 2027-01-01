using Hermes.Application;
using Hermes.Core;
using Hermes.Gateway;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static async Task<GatewaySnapshot> OpenExactAsync(GatewayClient client, string id, CancellationToken token)
    {
        if (!TerminalText.ValidId(id)) throw new ArgumentException("Supply an exact gateway session ID.");
        var selected = await client.ResumeAsync(id, token);
        if (selected.Id != id)
            throw new InvalidDataException("The gateway returned another session. Check the exact ID before continuing.");
        return selected;
    }

    private async Task<GatewaySnapshot> StartGatewayChatAsync(GatewayClient client, bool hasInput, CancellationToken token)
    {
        if (_args.Get("name") is { } name)
            return await client.CreateNamedAsync(name, token, source: "cli");
        if (_args.ContinueLatest || _args.Get("resume") == "latest")
            return await client.ResumeLatestAsync(workspace: _args.Get("workspace"), cancellationToken: token);
        if (_args.Get("continue") is { } title)
        {
            bool create = _args.Has("create-if-missing");
            if (create && !client.SupportsExclusiveCreate && hasInput)
                throw new InvalidOperationException("This gateway cannot verify named creation. Open it interactively, then submit by exact ID.");
            var named = await client.OpenNamedAsync(title, create, token, source: "cli");
            if (create && named.NamedCreated == null)
            {
                if (hasInput || !LocalTerminal)
                    throw new InvalidOperationException("The gateway did not verify named creation. No prompt was sent.");
                diagnostics.WriteLine("The owner may have reopened an existing conversation. Check the ID and history before sending.");
            }
            return named;
        }
        if (_args.Get("resume") is { } id) return await OpenExactAsync(client, id, token);
        return await client.CreateAsync(_args.Get("workspace"), _args.Get("model"), cancellationToken: token, source: "cli");
    }

    private static string DisplayGateway(GatewaySnapshot snapshot, ChatMessage row) =>
        row.Role == "user" && row.Sequence > 0 && snapshot.InterruptedSequences.Contains(row.Sequence)
            ? "[interrupted] " + Display(row) : Display(row);

    private void GatewayChatHeading(GatewaySnapshot snapshot, ConnectedQueue queue)
    {
        string[] secrets = TerminalSecrets();
        diagnostics.WriteLine($"Gateway • {TerminalText.Visible(snapshot.Title, secrets, 256)}   " +
            $"{TerminalText.Visible(snapshot.Id, secrets, 256)}   /agents for workers   /quit to exit");
        if (queue.Busy) diagnostics.WriteLine("This chat is active or has pending work. Review /q before taking action.");
        foreach (var row in snapshot.Messages.Where(m => m.Role is "assistant" or "user" or "tool"))
            output.WriteLine(Clean(DisplayGateway(snapshot, row)));
        ShowUnknownAdmissions(snapshot.Pending, secrets);
    }

    private async Task<GatewaySnapshot?> ResumeGatewayChatAsync(GatewayClient client, string action, string argument,
        CancellationToken token)
    {
        var request = ResumeRequest.Parse(action, argument);
        if (!request.Wrapped && request.Target == "latest") return await client.ResumeLatestAsync(cancellationToken: token);
        if (request.Target is { } target) return await client.OpenNamedAsync(target, cancellationToken: token);
        GatewaySessionCursor? cursor = null;
        var selected = await PickChatAsync<GatewaySession>(request, "Gateway chats", async () =>
        {
            var page = await client.BrowseAsync(request.Search, PageSize, cursor, token);
            cursor = page.NextCursor;
            var rows = page.Sessions.Select(item => new ChatOption<GatewaySession>(item, item.Id, item.Title,
                item.LastActiveAt, item.MessageCount, item.Model, item.IsPinned, item.IsRunning)).ToArray();
            return new(rows, page.More);
        }, token);
        return selected == null ? null : await client.OpenSessionAsync(selected, token);
    }

    private async Task<GatewaySnapshot?> GatewaySelectionAsync(GatewayClient client, GatewaySnapshot current,
        TerminalSideQuestions questions, string action, string argument, bool hasImages, CancellationToken token)
    {
        if (!LocalTerminal || _editor?.RestoredSteering == true)
            throw new InvalidOperationException("Select gateway chats in an interactive terminal.");
        if (action is "/title" or "/rename")
        {
            if (argument.Length != 0)
            {
                var title = SessionSelector.ValidateTitle(argument);
                await client.RenameAsync(client.PrepareRename(current.Id), title, token);
                current = current with { Title = title };
            }
            var secrets = TerminalSecrets();
            output.WriteLine($"{TerminalText.Visible(current.Id, secrets, 256)}   {TerminalText.Visible(current.Title, secrets, 256)}");
            return current;
        }
        if (hasImages)
            throw new InvalidOperationException("Send the pending images before changing gateway chats.");
        if (questions.Ready != null)
            throw new InvalidOperationException("Finish or stop pending side work before changing gateway chats.");

        GatewaySnapshot? selected;
        if (action is "/resume" or "/continue")
            selected = await ResumeGatewayChatAsync(client, action, argument, token);
        else if (action is "/branch" or "/fork")
        {
            string? name = SessionSelector.BranchTitle(argument);
            string id = await client.BranchAsync(client.PrepareBranch(current.Id), name, token);
            if (id == current.Id) throw new InvalidDataException("The gateway did not confirm a distinct branch.");
            diagnostics.WriteLine("Branch created   " + TerminalText.Visible(id, TerminalSecrets(), 256));
            selected = await OpenExactAsync(client, id, token);
        }
        else
            selected = argument.Length == 0
                ? await client.CreateAsync(_args.Get("workspace"), _args.Get("model"), cancellationToken: token, source: "cli")
                : await client.CreateNamedAsync(argument, token, source: "cli");

        if (selected == null) return null;
        if (selected.Id != current.Id)
        {
            // Release the old subscription only after the new owner has accepted and identified the target.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await client.DetachAsync(current.Id, timeout.Token); }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                diagnostics.WriteLine("The previous subscription might remain connected until this terminal closes.");
            }
            questions.Cancel();
            questions.Jobs.Detach();
            _gatewayWatch = false;
            _reviewedWorkers.Clear();
        }
        return selected;
    }
}
