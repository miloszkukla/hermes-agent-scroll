using Avalonia;
using Hermes.Starmap;

namespace Hermes.Desktop.Views;

/// <summary>One time axis for the radial map, playback cursor and histogram. Coordinates are in a unit disk.</summary>
internal sealed class StarLayout
{
    internal const double LeadIn = .06;
    internal const int Buckets = 48;
    internal const int Bands = 5;
    internal sealed record Star(StarmapNode Node, double Time, Point Location);
    internal sealed record Pair(Star From, Star To);
    internal sealed record Bucket(int Skills, int Memories);
    internal Star[] Stars { get; }
    internal Pair[] Links { get; }
    internal Bucket[] Histogram { get; } = new Bucket[Buckets];
    internal long? First { get; }
    internal long? Last { get; }
    internal bool Dated => First.HasValue && First < Last;

    internal StarLayout(StarmapGraph graph)
    {
        var ordered = graph.Nodes.OrderBy(n => n.Timestamp ?? long.MaxValue)
            .ThenBy(n => n.Id, StringComparer.Ordinal).ToArray();
        First = ordered.FirstOrDefault()?.Timestamp;
        Last = ordered.LastOrDefault(n => n.Timestamp != null)?.Timestamp;
        var positions = ordered.Select((n, index) =>
        {
            double ratio = Dated && n.Timestamp is { } stamp
                ? (stamp - (double)First!.Value) / (Last!.Value - (double)First.Value)
                : (double)index / Math.Max(1, ordered.Length - 1);
            return (Node: n, Ratio: ratio, Band: Math.Min(Bands - 1, (int)(ratio * Bands)));
        }).ToArray();

        // Group neighbours by category within each band. A golden angle offset between
        // bands keeps sparse graphs legible. Crowded bands use several staggered rows.
        var points = new List<Star>();
        foreach (var group in positions.GroupBy(x => x.Band))
        {
            var band = group.OrderBy(x => x.Node.Category, StringComparer.Ordinal)
                .ThenBy(x => x.Node.Id, StringComparer.Ordinal).ToArray();
            double radius = .14 + group.Key * .2;
            int rows = Math.Clamp((int)Math.Ceiling(band.Length / (radius * 78)), 1, 4);
            for (int i = 0; i < band.Length; i++)
            {
                var (node, ratio, _) = band[i];
                var theta = -Math.PI * .72 + 2.399963 * group.Key + Math.Tau * i / band.Length;
                double jitter = (Hash(node.Id) % 1000 / 1000d - .5) * .096;
                var r = rows == 1 ? radius + jitter : radius + .14 * ((double)(i % rows) / (rows - 1) - .5);
                points.Add(new Star(node, LeadIn + (1 - LeadIn) * ratio, new Point(r * Math.Cos(theta), r * Math.Sin(theta))));
            }
        }
        Stars = points.OrderBy(s => s.Time).ThenBy(s => s.Node.Id, StringComparer.Ordinal).ToArray();
        var byId = Stars.ToDictionary(s => s.Node.Id);
        Links = graph.Edges.Where(e => byId.ContainsKey(e.Source) && byId.ContainsKey(e.Target))
            .Select(e => new Pair(byId[e.Source], byId[e.Target])).ToArray();
        Array.Fill(Histogram, new Bucket(0, 0));
        foreach (var star in Stars)
        {
            var bucket = Math.Min(Buckets - 1, (int)(star.Time * Buckets));
            var previous = Histogram[bucket];
            Histogram[bucket] = star.Node.Kind == "skill"
                ? previous with { Skills = previous.Skills + 1 }
                : previous with { Memories = previous.Memories + 1 };
        }
    }

    private static uint Hash(string value)
    {
        uint hash = 17;
        foreach (var c in value) hash = unchecked(hash * 31 + c);
        return hash;
    }

    internal string CursorLabel(double time)
    {
        if (!Dated) return $"{Stars.Count(s => s.Time <= time)} / {Stars.Length}";
        var fraction = Math.Clamp((time - LeadIn) / (1 - LeadIn), 0, 1);
        var date = First!.Value + (long)((Last!.Value - (double)First.Value) * fraction);
        return DateTimeOffset.FromUnixTimeSeconds(date).UtcDateTime.ToString("d MMM yyyy");
    }
}
