using Hermes.Application;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private sealed class PromptProvider : IChatProvider
    {
        internal readonly List<string> Prefixes = [];

        public Task<ChatMessage> CompleteAsync(IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ToolDefinition> tools, Action<string> onText, Action<TokenUsage>? onUsage = null,
            CancellationToken cancellationToken = default)
        {
            Prefixes.Add(messages[0].Content);
            return Task.FromResult(new ChatMessage("assistant", "Done."));
        }
    }

    [Fact]
    public async Task PortabilityPreservesSavedNotesButRequiresFreshProviderAndPromptDecisions()
    {
        const string note = "Local preference for decimal units.";
        var provider = new PromptProvider();
        var source = Source;
        using (var original = new AgentHost(source, _ => provider))
        {
            original.Configure(new Preferences { Model = "local" });
            await original.Library.Memory.UpdateAsync("user", [new("add", note)], Token);
            var chat = original.CreateChat();
            await original.SendAsync(chat.Id, "One", cancellationToken: Token);
            Assert.Contains(note, Assert.Single(provider.Prefixes));
            Assert.False(original.ReviewProvider(chat.Id).NeedsConfirmation);
            Assert.DoesNotContain(note, original.Store.ExportJson(chat.Id));
        }
        Assert.Equal((1L, 1L), LocalRows(source));
        ProfileBackup.Create(ProfileBackup.Preview(source, Archive, Token), Token);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Equal((0L, 0L), LocalRows(copy));

        using var restored = new AgentHost(copy, _ => provider);
        Assert.Equal(AccessMode.Chat, restored.Settings.Access);
        restored.Configure(new Preferences { Model = "local" });
        Assert.Equal(note, Assert.Single(restored.Library.Memory.Read("user")));
        var previous = Assert.Single(restored.Store.List());
        var choice = restored.ReviewProvider(previous.Id);
        Assert.True(choice.NeedsConfirmation);
        Assert.Null(choice.PreviousOrigin);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restored.SendAsync(previous.Id, "Two", cancellationToken: Token));
        Assert.Single(provider.Prefixes);
        restored.ChooseChatModel(choice, "local", confirmProvider: true);
        await restored.SendAsync(previous.Id, "Two", cancellationToken: Token);
        Assert.DoesNotContain(note, provider.Prefixes[^1]);
        var fresh = restored.CreateChat();
        await restored.SendAsync(fresh.Id, "Three", cancellationToken: Token);
        Assert.Contains(note, provider.Prefixes[^1]);
        Assert.Equal((2L, 1L), LocalRows(copy));

        static (long Routes, long Prompts) LocalRows(Profile profile)
        {
            using var db = Open(profile.SessionsPath);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT (SELECT count(*) FROM session_routes), (SELECT count(*) FROM local_prompts)";
            using var result = command.ExecuteReader();
            Assert.True(result.Read());
            return (result.GetInt64(0), result.GetInt64(1));
        }
    }
}
