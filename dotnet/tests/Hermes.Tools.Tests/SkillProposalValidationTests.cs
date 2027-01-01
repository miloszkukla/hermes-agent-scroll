using System.Text;

namespace Hermes.Tools.Tests;

public sealed partial class SkillProposalTests
{
    [Theory]
    [InlineData("skills/testing/review/../other.md")]
    [InlineData("skills/testing/review/other.md")]
    [InlineData("skills/testing/review/SKILL.md")]
    [InlineData("skills/testing/review/references/../README.md")]
    [InlineData("skills/testing/review/references//notes.md")]
    [InlineData("skills/testing/review/references\\notes.md")]
    [InlineData("skills/testing/review/references/con.txt")]
    [InlineData("skills/testing/review/references/.env")]
    [InlineData("skills/testing/review/references/notes.md:stream")]
    [InlineData("skills/testing/review/references/_\u202e.md")]
    [InlineData("skills/testing/review/references/_\u200b.md")]
    [InlineData("skills/testing/reviewer/scripts/other")]
    [InlineData("skills/another/review/references/notes.md")]
    [InlineData("memories/USER.md")]
    [InlineData("/tmp/notes.md")]
    [InlineData("C:/tmp/item")]
    public async Task BindingRejectsUnreviewableAndNoncanonicalPaths(string path)
    {
        var plan = await Stage(Batch(Create, Write("references/notes.md")));
        var broken = plan with { Files = [plan.Files[0], plan.Files[1] with { Path = path }] };
        await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(broken, Token));
        Assert.False(Directory.Exists(Home));
    }

    [Fact]
    public async Task ValidationIsIndependentOfTheLiveFolderAndRequiresCorrectBeforeAndAfterShapes()
    {
        Put();
        var plan = await Stage(Patch);
        var main = plan.Files[0];
        Directory.Delete(Full(Folder), recursive: true);
        Catalog.ValidatePlan(plan);
        LibraryPlan[] invalid =
        [
            plan with { Action = "create" }, plan with { Action = "archive" }, plan with { Action = "lesson" },
            plan with { Area = "memory" }, plan with { Category = "other" }, plan with { Target = "different" },
            plan with { Action = "overwrite" }, plan with { Identity = "invalid" },
            plan with { Teaching = true }, plan with { Files = [] }, plan with { Files = [main, main] },
            plan with { Files = [main with { Before = null }] }, plan with { Files = [main with { After = null }] },
            plan with { Files = [main with { After = main.Before }] },
            plan with { Files = [main with { After = Encoded("invalid guide") }] },
            plan with { Files = [main with { After = Encoding.UTF8.GetBytes(Body.Replace("output", "result")) }] },
            plan with { Files = [main with { After = Encoded(Body + "\0") }] },
            plan with { Files = [main with { After = Encoded(Body + "\u202e") }] },
            plan with { Files = [main with { After = Encoded(Body + "\uFEFF") }] },
            plan with { Files = [main with { After = Encoded(Body + "api_key = \"sensitive-example\"") }] },
            plan with { Files = [main with { After = [0xC0, 0x80] }] }
        ];
        foreach (var rejected in invalid)
            await Assert.ThrowsAsync<LibraryConflictException>(() => Catalog.ApplyPlanAsync(rejected, Token));
        Assert.False(Directory.Exists(Full("leases")));
    }

    [Fact]
    public async Task ValidationRejectsAmbiguousNamesAndFileDirectoryCollisions()
    {
        var valid = await Stage(Batch(Create, Write("references/doc")));
        var prior = valid.Files[1];
        foreach (var relative in new[] { "references/doc", "references/DOC", "references/doc/data", "references/Doc/data" })
        {
            var alias = prior with { Path = Folder + "/" + relative };
            var invalid = valid with { Files = [valid.Files[0], prior, alias], MissingParents = [0, 0, 0] };
            Assert.Throws<InvalidDataException>(() => Catalog.ValidatePlan(invalid));
        }
    }

    [Fact]
    public async Task PerImageTotalAndFileLimitsCountPreimagesAndAnchors()
    {
        var original = Put();
        var update = await Stage(Write("references/notes.md"));
        var image = update.Files[1];
        var bytes = Encoding.UTF8.GetBytes(new string('t', 256 * 1024));
        int available = 1024 * 1024 - original.Length * 2 - bytes.Length * 3;
        var valid = update with { MissingParents = new int[5], Files = [update.Files[0], image with { After = bytes },
            new(Folder + "/assets/2", null, bytes), new(Folder + "/assets/3", null, bytes),
            new(Folder + "/assets/4", null, bytes[..available])] };
        Catalog.ValidatePlan(valid);
        var large = image with { After = [.. bytes, 0x20] };
        Assert.Throws<InvalidDataException>(() => Catalog.ValidatePlan(update with { Files = [update.Files[0], large] }));
        var over = valid with { Files = [.. valid.Files, new(Folder + "/assets/5", null, [0x20])], MissingParents = new int[6] };
        Assert.Throws<InvalidDataException>(() => Catalog.ValidatePlan(over));
        var entries = Enumerable.Range(1, 64).Select(i => new LibraryFile(Folder + "/assets/" + i, null, [])).ToArray();
        Catalog.ValidatePlan(update with { Files = [update.Files[0], .. entries[..63]], MissingParents = new int[64] });
        Assert.Throws<InvalidDataException>(() => Catalog.ValidatePlan(update with
            { Files = [update.Files[0], .. entries], MissingParents = new int[65] }));
    }

    [Fact]
    public async Task LessonsRejectNewInstructionsThatRewriteTheGuideOrExceedOneParagraph()
    {
        Put();
        var inbox = new Inbox();
        var source = Catalog.ReadForLesson(Guide);
        await Catalog.AppendLessonAsync(source, "New lesson.", Unexpected, Token, inbox);
        var plan = RoundTrip(inbox);
        foreach (string text in new[]
        {
            Body.Replace("output", "replacement") + "\r\nNew lesson.\r\n",
            Body + "\r\nFirst line.\r\nSecond line.\r\n", Body + "\r\nCheck the output.\r\n",
            Body + "No blank separator.\r\n", Body + "\r\nMissing final newline.",
            Body + "\r\n" + new string('a', 801) + "\r\n"
        })
        {
            var change = plan.Files[0] with { After = Encoded(text) };
            Assert.Throws<InvalidDataException>(() => Catalog.ValidatePlan(plan with { Files = [change] }));
        }
        Assert.Equal(Encoded(Body), File.ReadAllBytes(Full(Main)));
    }
}
