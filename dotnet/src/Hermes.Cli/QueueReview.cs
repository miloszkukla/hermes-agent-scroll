using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    // Private queues persist the messages only. This permission never leaves the active terminal.
    private sealed record QueuePermit(string Id, string? Model, string? Workspace, Preferences Settings,
        string Personality, string[] Order);

    private QueuePermit QueueDestination(Conversation chat, string id, string[] order)
    {
        var session = _host.Store.Get(id);
        var settings = _host.Settings;
        if (session == null || chat.Session?.Id != id || session.ApiManaged || session.Archived ||
            session.Workspace != chat.Workspace || session.Model != chat.Session.Model)
            throw new InvalidOperationException("Reopen the private chat to review its current model and workspace.");
        if (_host.ReviewProvider(id).NeedsConfirmation || chat.Model != null && chat.Model != (session.Model ?? settings.Model))
            throw new InvalidOperationException("Review the chat provider and pin a model with /model before sending queued messages.");
        return new(id, session.Model, session.Workspace, settings, chat.Personality, order);
    }

    private void VerifyQueue(Conversation chat, QueuePermit permit)
    {
        _host.Pause.EnsureRunning();
        var now = QueueDestination(chat, permit.Id, permit.Order);
        if (now with { Settings = now.Settings with { LastSession = permit.Settings.LastSession } } != permit ||
            !permit.Order.SequenceEqual(_host.Store.QueuedInputs(permit.Id).Select(row => row.Id)))
            throw new InvalidOperationException("The queue or chat configuration changed. Review it again with /q drain.");
    }

    private static string LiteralForReview(string value, string[] secrets)
    {
        if (SecretRedactor.Redact(value, secrets) != value)
            throw new InvalidOperationException("A queue entry contains sensitive text. Edit or remove it before reviewing this queue.");
        return JsonSerializer.Serialize(value);
    }

    private async Task<QueuePermit?> ReviewQueueAsync(Conversation chat, string id, string[] order, CancellationToken token)
    {
        _host.Pause.EnsureRunning();
        var permit = QueueDestination(chat, id, order);
        var secrets = TerminalSecrets();
        var details = new StringBuilder()
            .AppendLine($"Session   {LiteralForReview(id, secrets)}")
            .AppendLine($"Model   {LiteralForReview(permit.Model ?? permit.Settings.Model, secrets)}")
            .AppendLine($"Endpoint   {LiteralForReview(permit.Settings.BaseUrl, secrets)}   {permit.Settings.Protocol}")
            .AppendLine($"Workspace   {LiteralForReview(permit.Workspace ?? "(none)", secrets)}")
            .AppendLine($"Access   {permit.Settings.Access}   Personality   {LiteralForReview(permit.Personality, secrets)}")
            .AppendLine("Queued text and text files are quoted as JSON. Images are identified by their size and SHA-256.");
        for (int i = 0; i < order.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = _host.Store.QueuedMessage(id, order[i], order);
            GuardWriteControl(row.Content);
            details.AppendLine($"{i + 1}. {LiteralForReview(row.Content, secrets)}");
            CheckQueuePreviewSize(details);
            foreach (var file in row.Attachments ?? [])
            {
                token.ThrowIfCancellationRequested();
                var bytes = Convert.FromBase64String(file.DataBase64);
                details.AppendLine($"   File   {LiteralForReview(file.Name, secrets)}   {LiteralForReview(file.MediaType, secrets)}   {bytes.Length} bytes");
                if (file.MediaType == "text/plain" && bytes.Length <= Attachments.MaxTextBytes)
                    details.AppendLine("   " + LiteralForReview(new UTF8Encoding(false, true).GetString(bytes), secrets));
                else if (file.MediaType.StartsWith("image/", StringComparison.Ordinal) && Attachments.MediaType(bytes) == file.MediaType)
                    details.AppendLine($"   SHA-256   {Convert.ToHexString(SHA256.HashData(bytes))}");
                else throw new InvalidDataException("This queue has a file type the terminal cannot review.");
                CheckQueuePreviewSize(details);
            }
        }
        if (!await ConfirmQueueDrainAsync(order.Length, details, token)) return null;
        VerifyQueue(chat, permit);
        return permit;
    }

    private static void CheckQueuePreviewSize(StringBuilder details)
    {
        if (details.Length > 2 * 1024 * 1024)
            throw new InvalidOperationException("This queue exceeds the terminal preview limit. Review a smaller queue.");
    }

    private Task<bool> ConfirmQueueDrainAsync(int count, StringBuilder details, CancellationToken token)
    {
        CheckQueuePreviewSize(details);
        return ApproveTerminalSelectionAsync(new ApprovalRequest("queue_drain",
            $"Send these {count} messages in the displayed order?", details.ToString()), token);
    }

    private async Task<int> DrainPrivateQueueAsync(Conversation chat, CancellationToken token)
    {
        try
        {
            while (chat.Permit is { Order.Length: > 0 } permit)
            {
                token.ThrowIfCancellationRequested();
                VerifyQueue(chat, permit);
                var claim = new QueueClaim(permit.Order[0], permit.Model, permit.Workspace, permit.Order);
                var row = _host.Store.QueuedMessage(permit.Id, claim.InputId, claim.ExpectedOrder);
                GuardWriteControl(row.Content);
                // The host removes only this head, atomically with the user message. The in-turn
                // editor can hold the remaining permission, revoke it, or add another explicit /q.
                chat.SeenQueue = permit.Order[1..];
                chat.Permit = permit with { Order = chat.SeenQueue };
                diagnostics.WriteLine($"Sending queued message. {chat.SeenQueue.Length} remaining.");
                int code = await RunTurnAsync(permit.Id, permit.Model ?? permit.Settings.Model,
                    (callbacks, ct) => NativeTurnAsync(chat, permit.Id, row.Content, null, row.Attachments,
                        callbacks with { Personality = permit.Personality, OfferFallbacks = false }, ct, claim, permit.Settings),
                    chat.First, token);
                chat.First = false;
                if (code != 0) return code;
            }
            return 0;
        }
        finally { HoldPrivateQueue(chat); }
    }
}
