using Hermes.Application;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    [Fact]
    public async Task PrivateSessionBackupRetainsExplicitPlaceholderAndDropsPickerState()
    {
        var provider = new PromptProvider();
        var profile = Source;
        string named, placeholder;
        using (var host = new AgentHost(profile, _ => provider))
        {
            placeholder = host.Sessions.New().Id;
            named = host.Sessions.New("Named", draft: "kept").Id;
            host.Sessions.Rename(host.Sessions.Capture(named), "New chat");
            Assert.Equal(1, Revisions(profile));
        }

        ProfileBackup.Create(ProfileBackup.Preview(profile, Archive, Token), Token);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Equal(0, Revisions(copy));
        using var restored = new AgentHost(copy, _ => provider);
        restored.Configure(new Preferences { Model = "local" });
        var choice = restored.Sessions.ResolveTitle("New chat");
        Assert.Equal(named, choice.Id);
        Assert.Equal("kept", restored.Sessions.Open(choice).Draft);
        await restored.SendAsync(named, "One", cancellationToken: Token);
        await restored.SendAsync(placeholder, "Two", cancellationToken: Token);
        Assert.Equal("New chat", restored.Store.Get(named)!.Title);
        Assert.Equal("Two", restored.Store.Get(placeholder)!.Title);

        static long Revisions(Profile profile)
        {
            using var db = Open(profile.SessionsPath);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM selection_revisions";
            return (long)command.ExecuteScalar()!;
        }
    }
}
