using Hermes.Storage;

namespace Hermes.Application;

public sealed class WriteMode
{
    internal LibraryMode Snapshot { get; }
    internal WriteMode(LibraryMode snapshot) => Snapshot = snapshot;
    public string Area => Snapshot.Area;
    public bool Enabled => Snapshot.Enabled;
}

public enum WriteStatus { Pending, Applying, Interrupted, Applied, Rejected, Conflict, Dismissed }

public sealed record PendingWrite(string Id, string Area, string Origin, DateTimeOffset CreatedAt, WriteStatus Status)
{
    internal static PendingWrite From(LibraryItem item) =>
        new(item.Id, item.Area, item.Origin, item.CreatedAt, State(item.Status));

    internal static WriteStatus State(LibraryStatus state) => state switch
    {
        LibraryStatus.Pending => WriteStatus.Pending,
        LibraryStatus.Applying => WriteStatus.Applying,
        LibraryStatus.Interrupted => WriteStatus.Interrupted,
        LibraryStatus.Applied => WriteStatus.Applied,
        LibraryStatus.Rejected => WriteStatus.Rejected,
        LibraryStatus.Conflict => WriteStatus.Conflict,
        LibraryStatus.Dismissed => WriteStatus.Dismissed,
        _ => throw new InvalidDataException("Unknown library decision.")
    };
}

/// <summary>The local operator can decide only the exact snapshot they reviewed.</summary>
public sealed class WriteReview
{
    internal LibraryReview Snapshot { get; }
    public PendingWrite Item { get; }
    public string Content { get; }
    public bool CanApply { get; }
    public bool CanDiscard => Item.Status is WriteStatus.Pending or WriteStatus.Interrupted;

    internal WriteReview(LibraryReview snapshot, string content, bool canApply)
    {
        Snapshot = snapshot;
        Item = PendingWrite.From(snapshot.Item);
        Content = content;
        CanApply = canApply && Item.Status == WriteStatus.Pending;
    }
}
