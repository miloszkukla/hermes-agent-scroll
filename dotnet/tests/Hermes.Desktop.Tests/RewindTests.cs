using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Hermes.Application;
using Hermes.Context;
using Hermes.Core;
using Hermes.Desktop.Views;
using Hermes.Gateway;

namespace Hermes.Desktop.Tests;

public sealed partial class WindowTests
{
    private static Button PromptOption(Sheet dialog, int number)
    {
        dialog.UpdateLayout();
        return dialog.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == $"Select prompt {number}");
    }

    [AvaloniaFact]
    public Task RewindPickerFindsUnloadedPromptsAndCancelsWithoutCreatingAChat() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat("Project pitch").Id;
            for (int i = 1; i <= 57; i++)
                host.Store.AppendBatch(id, [new("user", $"Outline revision {i}"), new("assistant", $"Reply {i}")]);
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            Assert.DoesNotContain(chat.Items, item => item.Text == "Outline revision 2");
            chat.Draft = "keep my unsent notes";
            var picking = window.RewindAsync(chat, new(null, false));
            var dialog = await ModalAsync(window);
            Frame(dialog, "prompt-history");
            Click(ButtonNamed(dialog, "Older prompts"));
            var older = await ModalAsync(window);
            Click(ButtonNamed(older, "Newer prompts"));
            Click(PromptOption(await ModalAsync(window), 55));
            var edit = await ModalAsync(window);
            Assert.Equal("Outline revision 55", SetupInput(edit, "Earlier prompt").Text);
            Click(edit.Cancel);
            await picking;
            Assert.Single(host.Store.List());
            Assert.Equal("keep my unsent notes", chat.Draft);
            var rewind = window.RewindAsync(chat, new(2, false));
            var editor = await ModalAsync(window);
            var input = SetupInput(editor, "Earlier prompt");
            Assert.Equal("Outline revision 2", input.Text);
            input.Text = "Outline with a shorter introduction";
            Frame(editor, "rewind-editor");
            Click(editor.Accept);
            await rewind;
            Assert.Equal("Outline with a shorter introduction", window.CurrentChat.Draft);
            Assert.Equal(["Outline revision 1", "Reply 1"], window.CurrentChat.Items.Select(i => i.Text));
            Assert.Equal(114, host.Store.Messages(id).Count);
            Assert.Equal("keep my unsent notes", host.Store.Get(id)!.Draft);
            Assert.Equal("Outline with a shorter introduction", host.Store.Get(window.CurrentChat.Id!)!.Draft);
            Assert.False(window.CurrentChat.Busy);
        });

    [AvaloniaFact]
    public Task RewindUndoSkipsAutomaticTurnsAndRestoresFilesAndEditableReferencesOnly() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            string root = host.Profile.Root;
            var id = host.CreateChat("Edits", root).Id;
            var file = new ChatAttachment("missing.txt", "text/plain", "b2xk");
            const string text = "Explain @file:no-longer-here.md";
            host.Store.AppendBatch(id, [
                new("user", text + AttachedContext.Marker + "old frozen content", Attachments: [file]),
                new("assistant", "Saved reply"),
                new("user", StandingGoalPrompt.Continuation + "do not offer this"),
                new("assistant", "Automatic reply"),
                new("user", "newest prompt"),
                new("assistant", "Final reply")
            ]);
            await window.OpenAsync(id);
            var original = window.CurrentChat;
            var pending = new ChatAttachment("pending.txt", "text/plain", "cGVuZGluZw==");
            original.Files.Add(pending);
            original.Draft = "/undo 2";
            await window.SendAsync();
            var edit = window.CurrentChat;
            Assert.NotEqual(id, edit.Id);
            Assert.True(edit.Empty);
            Assert.Equal(text, edit.Draft);
            Assert.Equal(file, Assert.Single(edit.Files));
            Assert.Equal(pending, Assert.Single(original.Files));
            Assert.Equal(6, host.Store.Messages(id).Count);
            Assert.Empty(host.Store.Messages(edit.Id!));
            await window.OpenAsync(id);
            Assert.Equal(pending, Assert.Single(window.CurrentChat.Files));
            window.CurrentChat.Files.Clear();
            await window.OpenAsync(edit.Id!);
            Assert.Equal(file, Assert.Single(window.CurrentChat.Files));
            window.CurrentChat.Files.Clear();
        });

    [AvaloniaFact]
    public Task RewindEditorChecksNewTailAndKeepsBothCopiesOnConflict() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat().Id;
            host.Store.AppendBatch(id, [new("user", "same"), new("assistant", "first"), new("user", "same")]);
            await window.OpenAsync(id);
            var original = window.CurrentChat;
            original.Draft = "unsent";
            var action = window.RewindAsync(original, new(2, false));
            var editor = await ModalAsync(window);
            using var peer = new AgentHost(host.Profile);
            peer.Store.Append(id, new("assistant", "received meanwhile"));
            Click(editor.Accept);
            await Assert.ThrowsAsync<InvalidOperationException>(() => action);
            Assert.Equal("unsent", original.Draft);
            Assert.Single(host.Store.List());
            Assert.Equal("received meanwhile", host.Store.Messages(id).Last().Content);
            Assert.False(original.Submitting);
        });

    [AvaloniaFact]
    public Task RewindDoubleEscapeOpensThePickerOnlyOnIdleChatAndSlashTextRemainsLiteral() =>
        WithWindowAsync(async (window, _) =>
        {
            var host = window.Host;
            var id = host.CreateChat().Id;
            host.Store.AppendBatch(id, [new("user", "/new"), new("assistant", "A literal response")]);
            await window.OpenAsync(id);
            void Escape()
            {
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            }
            window.Chat.Composer.Focus();
            Escape();
            Assert.Empty(window.OwnedWindows);
            Escape();
            Click((await ModalAsync(window)).Cancel);
            await UntilAsync(() => !window.CurrentChat.Submitting, "Cancelled prompt picker stayed busy.");
            window.CurrentChat.Draft = "/rewind fork 1";
            await window.SendAsync();
            Assert.Equal("//new", window.CurrentChat.Draft);
            var child = window.CurrentChat.Id!;
            Assert.Empty(host.Store.Messages(child));
            await window.SendAsync();
            Assert.Equal(child, window.CurrentChat.Id);
            Assert.Equal("/new", Assert.Single(host.Store.Messages(child), row => row.Role == "user").Content);
            await window.OpenAsync(id);
            window.CurrentChat.Draft = "/retry";
            await window.SendAsync();
            Assert.Equal("/new", Assert.Single(host.Store.Messages(window.CurrentChat.Id!), row => row.Role == "user").Content);
        });

    [AvaloniaFact]
    public Task RewindGatewayRequiresReviewBeforeChangingSharedHistoryAndRefillsWithoutResend() =>
        WithGatewayWindowAsync(false, async (window, client, _, _) =>
        {
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            foreach (string prompt in new[] { "Select a date", "Schedule a rehearsal", "Invite participants" })
            {
                chat.Draft = prompt;
                await window.SendAsync();
                await UntilAsync(() => !chat.Busy && chat.Items.LastOrDefault()?.IsAssistant == true, "Gateway answer did not finish.");
            }
            Assert.Equal(6, chat.Items.Count);
            chat.Draft = "/undo 2";
            var undo = window.SendAsync();
            var dialog = await ModalAsync(window);
            Frame(dialog, "gateway-rewind");
            Assert.Equal("Rewind shared chat? · Hermes", dialog.Title);
            Assert.Contains(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "Schedule a rehearsal");
            Assert.Equal(6, chat.Items.Count);
            Click(dialog.Cancel);
            await undo;
            Assert.Equal(6, chat.Items.Count);
            chat.Draft = "/rewind";
            var rewind = window.SendAsync();
            var picker = await ModalAsync(window);
            Click(PromptOption(picker, 2));
            Click((await ModalAsync(window)).Accept);
            await rewind.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.Equal("Schedule a rehearsal", chat.Draft);
            Assert.Equal(id, chat.Id);
            await UntilAsync(() => chat.Items.Count == 2, "Older gateway messages were not removed.");
            Assert.Equal(["Select a date"], chat.Items.Where(row => row.IsUser).Select(row => row.Text));
            Assert.Null(client.PendingRewind(id));
            Assert.False(chat.Busy);
            Assert.Empty(window.Host.Store.List());
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.RewindAsync(chat, new(-1, false)));
            Assert.Equal("Schedule a rehearsal", chat.Draft);
            chat.Draft = "";
        });

    [AvaloniaFact]
    public Task RewindGatewayRetryHasSeparateConfirmationAndCanBeKeptAsADraft() =>
        WithGatewayWindowAsync(false, async (window, client, _, _) =>
        {
            var id = (await client.CreateAsync(cancellationToken: Token)).Id;
            await window.OpenAsync(id);
            var chat = window.CurrentChat;
            chat.Draft = "question";
            await window.SendAsync();
            await UntilAsync(() => !chat.Busy && chat.Items.Count == 2, "No reply.");
            chat.Draft = "/retry";
            var retry = window.SendAsync();
            Click((await ModalAsync(window)).Accept);
            var confirm = await ModalAsync(window);
            Assert.Equal("Retry this prompt? · Hermes", confirm.Title);
            Assert.Equal("question", chat.Draft);
            Assert.Empty(chat.Items);
            Click(confirm.Cancel);
            await retry;
            Assert.Equal("question", chat.Draft);
            Assert.Empty(chat.Items);
            chat.Draft = "";
        });
}
