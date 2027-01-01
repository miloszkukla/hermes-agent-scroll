using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hermes.Application;
using Hermes.Core;
using Hermes.Storage;

namespace Hermes.Backup.Tests;

public sealed partial class BackupTests
{
    private static ChatAttachment FileExample => new("sample.md", "text/plain", "aGk=");
    private static SavedInput FreshInput => new("new", "", "", [FileExample], false);

    [Fact]
    public void LocalAttachmentsUseAStableWindowSnapshotAndNeverCopyGatewayOrWorkspaceData()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        var first = store.Create("First");
        var second = store.Create("Second");
        store.SaveDraft(first.Id, "Original draft text");
        Write("draft.md", "Another draft");
        Write("draft-workspace.json", "hidden-workspace-marker");
        Write("local-drafts.json", "untrusted-projection");
        var file = new ChatAttachment("image.gif", "image/gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var saved = new SavedInput("chat", first.Id, "", [file], true);
        SavedInputs.Save(source, "local", [saved, FreshInput with { Workspace = "hidden-workspace-marker" }]);
        Execute(Path.Combine(source.Home, "desktop-drafts.db"), """
            UPDATE draft_activity SET changed=1;
            INSERT INTO draft_activity(chat,changed) VALUES('removed-draft-marker',2);
            """);
        SavedInputs.Save(source, "gateway-marker", [
            new("chat", first.Id, "private-remote-message", [file with { Name = "remote-file.gif" }], true),
            new("room", "room-id", "private-remote-message", [], false)
        ]);
        var current = new SavedInput("chat", second.Id, "", [file, FileExample], false, "hidden-workspace-marker");
        var pending = new List<SavedInput> { current };
        var preview = ProfileBackup.Preview(source, Archive, Token, pending);
        Assert.Equal(4, preview.LocalAttachments);
        Assert.Contains("local-drafts.json", preview.Files);
        Assert.DoesNotContain("desktop-drafts.db", preview.Files);
        Assert.Contains(preview.Warnings, warning => warning.Contains("other open windows"));
        Assert.DoesNotContain("image.gif", JsonSerializer.Serialize(preview));
        current.Files[0] = file with { Name = "changed-after-preview.gif" };
        pending.Clear();
        ProfileBackup.Create(preview, Token);
        Assert.Equal(2, SavedInputs.Local(source).Count);
        Assert.Equal("private-remote-message", SavedInputs.Take(source, "gateway-marker", "chat", first.Id)!.Text);
        using (var zip = ZipFile.OpenRead(Archive))
        {
            Assert.Null(zip.GetEntry("desktop-drafts.db"));
            Assert.Null(zip.GetEntry("draft-workspace.json"));
            using var reader = new StreamReader(zip.GetEntry("local-drafts.json")!.Open());
            var data = reader.ReadToEnd();
            foreach (string marker in new[] { "workspace", "gateway-marker", "remote-file.gif", "private-remote-message",
                "hidden-workspace-marker", "changed-after-preview.gif", "untrusted-projection", "room-id", "removed-draft-marker" })
                Assert.DoesNotContain(marker, data, StringComparison.OrdinalIgnoreCase);
        }
        var plan = ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token);
        Assert.Equal(4, plan.LocalAttachments);
        var copy = ProfileBackup.Restore(plan, Token);
        Assert.False(File.Exists(Path.Combine(copy.Home, "local-drafts.json")));
        Assert.False(File.Exists(Path.Combine(copy.Home, "draft-workspace.json")));
        string drafts = Path.Combine(copy.Home, "desktop-drafts.db");
        Assert.Equal(2L, Scalar(drafts, "SELECT COUNT(*) FROM draft_activity"));
        Assert.Equal(0L, Scalar(drafts, "SELECT COUNT(*) FROM draft_activity WHERE changed<=2 OR chat='removed-draft-marker'"));
        Assert.Null(SavedInputs.Take(copy, "gateway-marker", "chat", first.Id));
        var fresh = SavedInputs.Take(copy, "local", "new", "")!;
        Assert.Null(fresh.Workspace);
        Assert.Equal(FileExample, Assert.Single(fresh.Files));
        Assert.Equal("Another draft", copy.ReadDraft());
        var recovered = SavedInputs.Take(copy, "local", "chat", first.Id)!;
        Assert.True(recovered.Unconfirmed);
        Assert.Equal(file, Assert.Single(recovered.Files));
        var live = SavedInputs.Take(copy, "local", "chat", second.Id)!;
        Assert.Equal([file, FileExample], live.Files);
        Assert.Null(live.Workspace);
        Assert.Empty(SavedInputs.Local(copy));
        using var restored = new SessionStore(copy.SessionsPath, copy.Name);
        Assert.Equal("Original draft text", restored.Get(first.Id)!.Draft);
        Assert.Empty(restored.Messages(second.Id));
        Assert.Empty(restored.QueuedInputs(first.Id));
    }

    [Fact]
    public void GatewayOnlyStoresAndDeletedOrOtherProfileDraftsAreOmitted()
    {
        var source = Source;
        using var store = new SessionStore(source.SessionsPath, source.Name);
        using var other = new SessionStore(source.SessionsPath, "other");
        var foreign = other.Create("Different agent");
        var deleted = store.Create("Deleted");
        store.Delete(deleted.Id);
        SavedInputs.Save(source, "gateway", [FreshInput with { Text = "Private remote draft" }]);
        var preview = ProfileBackup.Preview(source, Archive, Token);
        Assert.Equal(0, preview.LocalAttachments);
        Assert.DoesNotContain("local-drafts.json", preview.Files);
        SavedInputs.Save(source, "local", [
            FreshInput with { Kind = "chat", Id = foreign.Id }, FreshInput with { Kind = "chat", Id = deleted.Id }
        ]);
        preview = ProfileBackup.Preview(source, Archive, Token);
        Assert.Equal(0, preview.LocalAttachments);
        Assert.DoesNotContain("local-drafts.json", preview.Files);
        Assert.Contains(preview.Warnings, warning => warning.Contains("Omitted 2 saved drafts"));
        Assert.Equal(2, SavedInputs.Local(source).Count);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(source, Archive, Token,
            [FreshInput with { Kind = "chat", Id = foreign.Id }]));
    }

    [Fact]
    public void DuplicateOrConsumedDraftInvalidatesTheExport()
    {
        var source = Source;
        SavedInputs.Save(source, "local", [FreshInput]);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(source, Archive, Token, [FreshInput]));
        var preview = ProfileBackup.Preview(source, Archive, Token);
        Assert.NotNull(SavedInputs.Take(source, "local", "new", ""));
        Assert.Throws<InvalidOperationException>(() => ProfileBackup.Create(preview, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void AViewCannotRedirectGatewayRecordsIntoTheLocalBackup()
    {
        var source = Source;
        SavedInputs.Save(source, "gateway", [FreshInput]);
        Execute(Path.Combine(source.Home, "desktop-drafts.db"), """
            ALTER TABLE drafts RENAME TO remote;
            CREATE VIEW drafts AS SELECT 'local' AS scope, kind, chat, payload FROM remote;
            """);
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(source, Archive, Token));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void AnIgnoredGatewayChangeCannotAffectLocalPreviewIntegrity()
    {
        var source = Source;
        SavedInputs.Save(source, "local", [FreshInput]);
        var preview = ProfileBackup.Preview(source, Archive, Token);
        SavedInputs.Save(source, "gateway", [FreshInput with { Text = "Private remote text" }]);
        ProfileBackup.Create(preview, Token);
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        Assert.Null(SavedInputs.Take(copy, "gateway", "new", ""));
        Assert.Equal(FileExample, Assert.Single(SavedInputs.Take(copy, "local", "new", "")!.Files));
        Assert.Equal("Private remote text", SavedInputs.Take(source, "gateway", "new", "")!.Text);
    }

    [Theory]
    [InlineData("gateway", "", "")]
    [InlineData("room", "room", "")]
    [InlineData("new", "chat", "")]
    [InlineData("chat", "", "")]
    [InlineData("chat", "wrong", "")]
    [InlineData("new", "", "private-remote-marker")]
    public void LiveInputsRequireALocalBinding(string kind, string id, string text)
    {
        var row = FreshInput with { Kind = kind, Id = id, Text = text };
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token, [row]));
        Assert.False(File.Exists(Archive));
    }

    [Fact]
    public void LiveInputsRespectDesktopCountTypeNameEncodingAndAggregateBounds()
    {
        void Reject(params ChatAttachment[] files) =>
            Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token, [FreshInput with { Files = files }]));
        Reject();
        Reject(Enumerable.Repeat(FileExample, 6).ToArray());
        Reject(FileExample with { MediaType = "application/octet-stream" });
        Reject(FileExample with { MediaType = "image/png" });
        Reject(FileExample with { DataBase64 = "%%%" });
        Reject(FileExample with { DataBase64 = "/w==" });
        Reject(FileExample with { DataBase64 = "AA==" });
        Reject(FileExample with { Name = "../external" });
        Reject(FileExample with { DataBase64 = new string('A', 360000) });
        Reject(FileExample with { MediaType = "image/png", DataBase64 = new string('A', 7 * 1024 * 1024) });
        var large = FileExample with { MediaType = "image/png", DataBase64 = "iVBORw0K" + new string('+', 2500000) };
        Reject(Enumerable.Repeat(large, 5).ToArray());
        var tooMany = Enumerable.Repeat(FreshInput, 513).ToArray();
        Assert.Throws<InvalidDataException>(() => ProfileBackup.Preview(Source, Archive, Token, tooMany));
        Assert.False(File.Exists(Archive));
    }

    [Theory]
    [InlineData("workspace")]
    [InlineData("scope")]
    [InlineData("missing-chat")]
    [InlineData("count")]
    [InlineData("duplicate")]
    public void ARewrittenManifestCannotIntroduceNewGrantsOrConflictingDrafts(string change)
    {
        ProfileBackup.Create(ProfileBackup.Preview(Source, Archive, Token, [FreshInput]), Token);
        JsonArray rows;
        using (var zip = ZipFile.OpenRead(Archive))
        using (var stream = zip.GetEntry("local-drafts.json")!.Open()) rows = JsonNode.Parse(stream)!.AsArray();
        var draft = rows[0]!;
        switch (change)
        {
            case "workspace": draft["workspace"] = _root.FullName; break;
            case "scope": draft["scope"] = "gateway"; break;
            case "missing-chat":
                draft["kind"] = "chat";
                draft["id"] = Guid.NewGuid().ToString("N");
                break;
            case "count":
                var files = draft["files"]!.AsArray();
                for (int i = 0; i < 5; i++) files.Add(files[0]!.DeepClone());
                break;
            case "duplicate": rows.Add(draft.DeepClone()); break;
        }
        ReplacePayload("local-drafts.json", Encoding.UTF8.GetBytes(rows.ToJsonString()));
        Assert.Throws<InvalidDataException>(() => ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token));
        Assert.False(Directory.Exists(Restored));
    }

    [Theory]
    [InlineData("cyan")]
    [InlineData("#50aEd1")]
    public void RecognizedAppearanceSettingsArePortable(string accent)
    {
        var source = Source;
        source.Save(new Preferences
        {
            Skin = "everforest", Accent = accent, Artwork = "lattice", ChatFont = ChatTypeface.Mono, ChatTextSize = 22
        });
        SaveExample();
        var restore = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var settings = restore.Load();
        Assert.Equal("everforest", settings.Skin);
        Assert.Equal(accent, settings.Accent);
        Assert.Equal("lattice", settings.Artwork);
        Assert.Equal(ChatTypeface.Mono, settings.ChatFont);
        Assert.Equal(22, settings.ChatTextSize);
    }

    [Fact]
    public void UnrecognizedAppearanceValuesCannotReachTheRestoredProfile()
    {
        SaveExample();
        ReplacePayload("settings.json", """
            {"skin":"../not-a-skin","artwork":"https://assets.example.test","chatFont":451,"chatTextSize":180,"accent":"#abcdef00"}
            """u8.ToArray());
        var copy = ProfileBackup.Restore(ProfileBackup.PreviewRestore(Archive, Restored, "copy", Token), Token);
        var defaults = new Preferences();
        var settings = copy.Load();
        Assert.Equal(defaults.Skin, settings.Skin);
        Assert.Equal(defaults.Artwork, settings.Artwork);
        Assert.Equal(defaults.ChatFont, settings.ChatFont);
        Assert.Equal(defaults.ChatTextSize, settings.ChatTextSize);
        Assert.Equal(defaults.Accent, settings.Accent);
    }
}
