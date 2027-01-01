namespace Hermes.Routines.Tests;

public sealed partial class RoutineSchedulerTests
{
    [Fact]
    public async Task ChangesAfterReviewPreventMutationAndLaunchAcrossOwners()
    {
        var owner = Open();
        var first = owner.Create(new("Review", "Original prompt", "every 2h"));
        var other = Open();
        var updated = other.Update(first.Id, first.Draft with { Delivery = new("desk", new string('1', 64)) });
        Assert.Equal(updated.Draft, owner.Get(first.Id)!.Draft);
        Assert.Throws<InvalidOperationException>(() => owner.Pause(first.Id, first.Draft));
        Assert.Throws<InvalidOperationException>(() => owner.Delete(first.Id, first.Draft));
        Assert.Throws<InvalidOperationException>(() => owner.Resume(first.Id, first.Draft));
        Assert.Throws<InvalidOperationException>(() => owner.Cancel(first.Id, first.Draft));
        Assert.Throws<InvalidOperationException>(() => owner.Rearm(first.Id, "in 30m", first.Draft));
        Assert.Throws<InvalidOperationException>(() => owner.Update(first.Id, first.Draft, expected: first.Draft));
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.RunNowAsync(first.Id, Token, expected: first.Draft));
        Assert.Empty(owner.History(first.Id));
        Assert.Equal(updated.Draft, Open().Get(first.Id)!.Draft);
    }

    [Theory]
    [InlineData("bad route", 'a')]
    [InlineData("desk", 'z')]
    [InlineData("", '1')]
    [InlineData("valid", 'F')]
    public void InvalidDeliveryCannotBePersisted(string alias, char digit)
    {
        var scheduler = Open();
        Assert.Throws<ArgumentException>(() => scheduler.Create(new("Brief", "Review", "in 5m",
            Delivery: new(alias, new string(digit, 64)))));
        Assert.Empty(scheduler.List());
    }
}
