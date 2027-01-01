using System.Text;

namespace Hermes.Tools.Tests;

public sealed partial class SkillBundleTests
{
    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("name: empty")]
    [InlineData("skills: []")]
    [InlineData("skills: [a, '']")]
    [InlineData("skills: [A]")]
    [InlineData("skills: [a/b/c]")]
    [InlineData("skills: [../x]")]
    [InlineData("skills: [a, {member: b}]")]
    [InlineData("skills: guide")]
    [InlineData("skills: [one]\nskills: [two]")]
    [InlineData("skills: [one]\n'skills': [two]")]
    [InlineData("name: hidden\nname: visible\nskills: [two]")]
    [InlineData("skills: &members [one, two]")]
    [InlineData("skills: [&a one, *a]")]
    [InlineData("skills: [!tag one]")]
    [InlineData("skills: [one]\nexecute: true")]
    [InlineData("skills: [one]\n---\nskills: [two]")]
    [InlineData("skills: [one]\nname: \"x\\u202ey\"")]
    [InlineData("skills: [one]\ninstruction: \"do\\x00more\"")]
    [InlineData("skills: [one]\nname: '../other'")]
    [InlineData("skills: [one]\nname: '+'")]
    [InlineData("skills: [one]\nname: Help")]
    [InlineData("skills: [one]\nname: 'set_model'")]
    [InlineData("skills: [one]\nname: [list]")]
    [InlineData("skills: [one]\n# token=ghp_0123456789012345")]
    [InlineData("skills: [one]\n# fixed-profile-value")]
    [InlineData("skills: [one]\ninstruction: \"fixed-\\x70rofile-value\"")]
    public void MalformedDefinitionsCannotBreakOtherCommandsOrLeakTheirContents(string source)
    {
        const string known = "fixed-profile-value";
        var catalog = new SkillBundleCatalog(Home, ["/set-model"], () => [known]);
        Definition("good.yml", "skills: [ordinary]");
        Definition("bad.yaml", source);
        Assert.Equal("good", Assert.Single(catalog.List()).Slug);
        var issue = Assert.Single(catalog.Issues);
        Assert.DoesNotContain(Home, issue);
        Assert.DoesNotContain(known, issue);
        Assert.DoesNotContain("0123456789", issue);
        var ex = Assert.Throws<InvalidDataException>(() => catalog.ValidateFile("bad.yaml", Encoding.UTF8.GetBytes(source)));
        Assert.DoesNotContain(Home, ex.ToString());
        Assert.DoesNotContain(known, ex.ToString());
        Assert.DoesNotContain("0123456789", ex.ToString());
        Assert.Null(catalog.Get("bad"));
    }

    [Theory]
    [InlineData("one.yml", true)]
    [InlineData("one.YAML", true)]
    [InlineData("Daily Run.yaml", true)]
    [InlineData("../bad.yaml", false)]
    [InlineData("one/two.yaml", false)]
    [InlineData("one\\two.yaml", false)]
    [InlineData("one.yaml:ads.yml", false)]
    [InlineData("nul.yaml", false)]
    [InlineData("COM1.yml", false)]
    [InlineData("one.yml.exe", false)]
    [InlineData(".hidden.yaml", false)]
    [InlineData("bad\nname.yaml", false)]
    [InlineData("sk-123456789012345.yaml", false)]
    public void PortableValidationUsesSafeLeafNamesOnly(string name, bool valid)
    {
        var c = new SkillBundleCatalog(Home);
        Assert.Equal(valid, SkillBundleCatalog.ValidFileName(name));
        byte[] source = "skills: [guide]"u8.ToArray();
        if (valid) Assert.Equal(name, c.ValidateFile(name, source).FileName);
        else Assert.Throws<InvalidDataException>(() => c.ValidateFile(name, source));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public void BadUtf8LargeDocumentsAndExcessMembersAreOmitted()
    {
        var catalog = new SkillBundleCatalog(Home);
        var raw = Definition("bad.yaml", "skills: [one]");
        File.WriteAllBytes(raw, [0xff, 0xfe, 0, 0]);
        Definition("long.yaml", "skills: [one]\n#" + new string('x', SkillBundleCatalog.MaxFileBytes));
        var names = Enumerable.Range(0, 17).Select(i => "a" + i).ToArray();
        Definition("many.yml", "skills: [" + string.Join(", ", names) + "]");
        Assert.Empty(catalog.List());
        Assert.Equal(3, catalog.Issues.Count);
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("test", names));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("test", []));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("test", ["../outside"]));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("test", ["x"], new string('a', 513)));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("test", ["x"], instruction: new string('a', 4001)));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave(new string('n', 65), ["x"]));
        var review = catalog.ReviewSave(new string('a', 64), names[..16], new string('x', 512), new string('a', 4000));
        Assert.NotNull(review.After);
        Assert.Equal(16, review.After.Skills.Count);
    }

    [Fact]
    public void DirectoryLimitsNeverPublishAPartialCommandSet()
    {
        var catalog = new SkillBundleCatalog(Home);
        for (int i = 0; i <= SkillBundleCatalog.MaxFiles; i++)
            Definition($"set-{i}.yaml", "skills: [ordinary]");
        Assert.Empty(catalog.List());
        Assert.Single(catalog.Issues);
        Assert.Null(catalog.ResolveCommand("set-0", out bool ambiguous));
        Assert.True(ambiguous);
        Assert.Throws<IOException>(() => catalog.ReviewSave("another", ["ordinary"]));
        File.Delete(Path.Join(Bundles, "set-0.yaml"));
        Assert.Equal(SkillBundleCatalog.MaxFiles, catalog.List().Count);
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewSave("another", ["ordinary"]));
    }

    [Fact]
    public void FailedCredentialChecksCannotRevealProviderDiagnostics()
    {
        var catalog = new SkillBundleCatalog(Home, knownSecrets: () => throw new IOException(Home + "/provider"));
        Definition("example.yaml", "skills: [guide]");
        var ex = Assert.Throws<InvalidOperationException>(() => catalog.List());
        Assert.DoesNotContain(Home, ex.ToString());
        Assert.DoesNotContain("provider", ex.Message);
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewSave("other", ["guide"]));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("example"));
    }

    [Fact]
    public void DuplicateCommandsAreBlockedUntilTheConflictIsResolved()
    {
        var catalog = new SkillBundleCatalog(Home);
        Definition("a.yaml", "name: Check_One\nskills: [a]");
        var duplicate = Definition("b.yml", "name: check--one\nskills: [b]");
        Guide("check-one", "A different skill");
        Assert.Empty(catalog.List());
        Assert.Contains("Multiple definitions", Assert.Single(catalog.Issues));
        Assert.Null(catalog.ResolveCommand("/CHECK_ONE", out var ambiguous));
        Assert.True(ambiguous);
        Assert.Null(catalog.Get("check-one"));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewSave("check-one", ["x"], overwrite: true));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewDelete("check-one"));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check-one"));
        File.Delete(duplicate);
        Assert.Equal("a.yaml", catalog.ResolveCommand("check_one", out ambiguous)?.FileName);
        Assert.False(ambiguous);
        Assert.Empty(catalog.Issues);
    }

    [Fact]
    public void NativeAndSuppliedBuiltInsCannotBeClaimedByYamlOrByCreation()
    {
        var catalog = new SkillBundleCatalog(Home, ["/profile-info", "chat_tools"]);
        foreach (var name in new[] { "Help", "Profile_Info", "chat-tools", "reload", "Bundles" })
        {
            Definition(name + ".yaml", "skills: [one]");
            Assert.Throws<ArgumentException>(() => catalog.ReviewSave(name, ["one"]));
            Assert.Null(catalog.ResolveCommand("/" + name));
        }
        Assert.Empty(catalog.List());
        Assert.Equal(5, catalog.Issues.Count);
    }

    [Fact]
    public async Task DynamicSecretsInvalidateStoredEditsAndAreNeverReturnedThroughReload()
    {
        const string value = "fixed-profile-value";
        string[] secrets = [];
        var catalog = new SkillBundleCatalog(Home, knownSecrets: () => secrets);
        Definition("check.yml", "skills: [one]\ndescription: " + value);
        Definition(value + ".yaml", "invalid");
        var edit = catalog.ReviewSave("another", ["one"], instruction: value);
        Assert.Single(catalog.List());
        secrets = [value];
        Assert.DoesNotContain(value, string.Join(" ", catalog.Issues));
        var result = catalog.Reload();
        Assert.Equal(0, result.Total);
        Assert.Empty(result.Removed);
        await Assert.ThrowsAsync<IOException>(() => catalog.ApplyAsync(edit, Token));
        Assert.False(File.Exists(Path.Join(Bundles, "another.yaml")));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("next", ["one"], instruction: value));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("next", [value]));
        Assert.Throws<ArgumentException>(() => catalog.ReviewSave("next", ["one"], "Bearer abcdefghijklmnop"));
        Assert.Throws<InvalidDataException>(() => catalog.ValidateFile(value + ".yml", "skills: [x]"u8.ToArray()));
    }

    [Fact]
    public void InvocationRefusesUnsafeOrOversizedContentAndRequiresOneEnabledMember()
    {
        string[] secrets = [];
        var catalog = new SkillBundleCatalog(Home, knownSecrets: () => secrets);
        Definition("check.yaml", "skills: [one, two]");
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        var path = Guide("one");
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check", disabled: new HashSet<string> { "one" }));
        File.WriteAllText(path, "---\nname: one\ndescription: Guide\nplatforms: [unsupported]\n---\nPrivate content");
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        Guide("two");
        var platform = catalog.ReviewInvocation("check");
        Assert.Equal("one", Assert.Single(platform.Disabled));
        Assert.DoesNotContain("Private content", platform.Prompt);
        Guide("one", "Test credential from active profile");
        var review = catalog.ReviewInvocation("check");
        secrets = ["credential from active profile"];
        Assert.Throws<InvalidOperationException>(() => catalog.CheckInvocation(review));
        Assert.Throws<ArgumentException>(() => catalog.ReviewInvocation("check", "credential from active profile"));
        Assert.Throws<ArgumentException>(() => catalog.ReviewInvocation("check", new string('q', 4001)));
        Guide("one", "sk-fakevalue1234567890");
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        Guide("one", new string('x', 32_000));
        Guide("two", new string('y', 32_000));
        Assert.Throws<InvalidOperationException>(() => catalog.ReviewInvocation("check"));
        Assert.False(File.Exists(Ledger));
    }
}
