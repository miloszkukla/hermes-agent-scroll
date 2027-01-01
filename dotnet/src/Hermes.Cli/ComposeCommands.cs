using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Gateway;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    internal PromptComposer Composer { get; init; } = new();

    private async Task ComposePromptAsync(Conversation chat, string action, string seed, CancellationToken token)
    {
        if (!CanReviewLocalInput || !Interactive || !LocalTerminal || _editor?.RestoredSteering == true)
            throw new InvalidOperationException($"Use {action} at an interactive chat prompt.");
        if (chat.ReferenceDraft != null || chat.Held != null || chat.Rewind != null)
            throw new InvalidOperationException("Finish your unsent /draft or type a replacement before opening the editor.");

        var saved = Current();
        var model = chat.Model ?? saved?.Model ?? _host.Settings.Model;
        string? text = await ComposeAsync(seed, $"Local chat • {model}", chat.Files, !string.IsNullOrEmpty(chat.Skill), token);
        if (text == null) return;
        CheckCurrent();

        // Keep the result off the command line, including on refusal or pause. An accepted
        // reference must have the same one-use review as a directly typed private message.
        ReviewedWorkspaceInput? review = null;
        if (WorkspaceReferences.HasReferences(text))
        {
            if (!chat.SelectedWorkspace || chat.Workspace == null)
                throw new InvalidOperationException("Select a local folder with /workspace DIR before referencing files.");
            string? prefix = string.IsNullOrEmpty(chat.Skill) ? null : chat.Skill + "\n\n";
            review = await _host.ReviewWorkspaceInputAsync(chat.Session?.Id, text, chat.Workspace, chat.Model,
                ApproveReferencesAsync, token, prefix);
            if (review == null)
            {
                diagnostics.WriteLine("Workspace preview declined. Nothing sent.");
                return;
            }
            CheckCurrent();
            // A pause between review and admission must restore a literal edit requiring fresh approval.
            chat.Rewind = new(null, text);
        }
        await SubmitConversationAsync(chat, text, token, review: review, typedLine: review == null ? text : null);

        SessionInfo? Current()
        {
            _host.Pause.EnsureRunning();
            if (chat.Session == null) return null;
            var current = _host.Store.Get(chat.Session.Id);
            if (current == null || current.Archived || current.ApiManaged)
                throw new InvalidOperationException("The selected conversation is unavailable.");
            if (_host.Store.QueuedInputs(current.Id).Count != 0)
                throw new InvalidOperationException("Review the pending queue with /q before composing another message.");
            return current;
        }

        void CheckCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (Current() != saved)
                throw new InvalidOperationException("The conversation or saved draft changed while composing. Nothing sent.");
        }
    }

    private async Task<string?> ComposeGatewayAsync(GatewayClient client, ConnectedQueue queue, string seed,
        List<ChatAttachment> files, CancellationToken token)
    {
        try
        {
            if (!Interactive || !LocalTerminal || _editor?.RestoredSteering == true)
                throw new InvalidOperationException("Use /prompt at an interactive gateway prompt.");
            var mount = queue.Mount;
            var before = await IdleAsync();
            string? text = await ComposeAsync(seed, $"Gateway chat • {mount.Id} • {mount.Model ?? "owner model"}",
                files, false, token, gateway: true);
            if (text == null) return null;
            if (await IdleAsync() != before)
                throw new InvalidOperationException("The gateway conversation changed while composing. Nothing sent.");
            return text;

            async Task<long> IdleAsync()
            {
                var current = await client.ReadQueueAsync(mount.Id, token);
                queue.Observe(current);
                if (queue.Busy) throw new InvalidOperationException("Review active or pending messages with /q first.");
                return current.ExecutionGeneration;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
        {
            diagnostics.WriteLine(ex is InvalidOperationException or ArgumentException
                ? SafeError(ex) : "The gateway is unavailable. Nothing sent.");
            return null;
        }
    }

    private async Task<string?> ComposeAsync(string seed, string destination, List<ChatAttachment> files, bool skill,
        CancellationToken token, bool gateway = false)
    {
        string[] secrets = TerminalSecrets();
        if (HasLiveInvitation(seed) || SecretRedactor.Redact(seed, secrets) != seed)
            throw new ArgumentException("Remove sensitive text from the editor seed.");
        using var edit = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_turnLock)
        {
            if (_turn != null) throw new InvalidOperationException("Wait for the current turn before composing.");
            _turn = edit;
        }
        try
        {
            DiscardTerminalInput(edit.Token);
            var prompt = await Composer.EditAsync(seed, Review, edit.Token);
            edit.Token.ThrowIfCancellationRequested();
            if (prompt == null) diagnostics.WriteLine("Composition cancelled. Nothing sent.");
            return prompt;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            diagnostics.WriteLine("Editor interrupted. Nothing sent.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidDataException or System.Text.DecoderFallbackException)
        {
            diagnostics.WriteLine("Cannot open or verify the editor file. Check VISUAL or EDITOR, private permissions and UTF-8 within 64 KiB. Nothing sent.");
            return null;
        }
        finally { lock (_turnLock) _turn = null; }

        Task<bool> Review(string text, CancellationToken ct)
        {
            if (HasLiveInvitation(text) || SecretRedactor.Redact(text, secrets) != text)
                throw new InvalidOperationException("Remove sensitive text before sending the prompt. Nothing sent.");
            if (gateway && (WorkspaceReferences.HasReferences(text) || AttachedContext.IsExpanded(text)))
                throw new InvalidOperationException("Review workspace references in a private local chat. Nothing sent.");
            string details = TerminalText.Visible(destination, secrets, 300);
            foreach (var file in files)
                details += "\nAttached • " + TerminalText.Visible(file.Name, secrets, 200);
            if (skill) details += "\nIncludes staged skill instructions.";
            details += "\n\n  │ " + text.Replace("\n", "\n  │ ");
            return ApproveTerminalSelectionAsync(new("compose", "Send one message with this text?", details), ct);
        }
    }
}
