using System.Globalization;
using Hermes.Starmap;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task<int> JourneyAsync(CancellationToken token, bool? chatMemory = null)
    {
        bool chat = chatMemory.HasValue;
        bool list = !chat && _args.Action == "list";
        bool play = !chat && _args.Has("play");
        bool live = terminal && ReferenceEquals(output, Console.Out) && !Console.IsOutputRedirected;
        if (!chat && (_args.At(2) != null || _args.Action is not ("" or "list")))
            throw new ArgumentException("Use journey or journey list. Manage entries with skills and memory.");
        if (!chat)
        {
            foreach (string key in _args.Keys)
                if (key is not ("home" or "profile" or "format" or "json" or "quiet" or "no-color" or "force-color" or
                    "play" or "include-memory" or "width" or "height" or "fps" or "reveal"))
                    throw new ArgumentException($"Unsupported journey option --{key}.");
            if (_args.Get("format") is not (null or "text" or "json"))
                throw new ArgumentException("Choose text or JSON output for the journey.");
        }
        if (play && (!live || _args.Quiet || list))
            throw new ArgumentException("Use journey --play in an interactive terminal with text output.");
        double reveal = 1;
        if (!chat && _args.Get("reveal") is { } fraction &&
            (!double.TryParse(fraction, NumberStyles.Float, CultureInfo.InvariantCulture, out reveal) ||
             !double.IsFinite(reveal) || reveal is < 0 or > 1))
            throw new ArgumentException("Use --reveal with a fraction from 0 to 1.");
        int fps = _args.Number("fps") ?? 12;
        int width = _args.Number("width") ?? Math.Clamp(live ? Console.WindowWidth - 1 : 88, 32, 180);
        int height = _args.Number("height") ?? Math.Clamp(live ? Console.WindowHeight - 1 : 24, 8, 80);
        if (fps is < 1 or > 60 || width is < 32 or > 300 || height is < 8 or > 120)
            throw new ArgumentException("Use 1–60 fps, width 32–300 and height 8–120.");

        var graph = _host.Journey(chatMemory ?? _args.Has("include-memory"), token);
        if (!chat && _args.Json && !list)
        {
            Emit(graph);
            return 0;
        }

        var nodes = graph.Nodes.OrderBy(n => n.Timestamp ?? long.MaxValue).ThenBy(n => n.Id, StringComparer.Ordinal).ToArray();
        if (list)
            return Print(nodes, string.Join('\n', nodes.Select(n =>
                $"{JourneyDate(n)}  {n.Kind,-7}  {n.Id}  {n.Label}  {n.Category}  {n.UseCount} uses")));
        bool color = !chat && _args.Has("force-color") || live && !_args.Has("no-color") &&
            Environment.GetEnvironmentVariable("NO_COLOR") == null && Environment.GetEnvironmentVariable("TERM") != "dumb";
        string Frame(double fraction) => JourneyFrame(nodes, graph, width, height, fraction, color);

        if (play && nodes.Length > 1 && reveal > 0)
        {
            int steps = Math.Min(nodes.Length - 1, fps * 4);
            output.Write("\u001b[?1049h\u001b[?25l");
            try
            {
                for (int step = 0; step < steps; step++)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write("\u001b[H\u001b[2J" + Frame(reveal * step / steps));
                    output.Flush();
                    await Task.Delay(TimeSpan.FromSeconds(1d / fps), token);
                }
            }
            finally
            {
                output.Write("\u001b[?25h\u001b[?1049l");
                output.Flush();
            }
        }
        output.WriteLine(Frame(reveal));
        return 0;
    }

    private static string JourneyDate(StarmapNode node) =>
        node.Timestamp is >= -62135596800 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(node.Timestamp.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "undated";

    private static string JourneyFrame(StarmapNode[] nodes, StarmapGraph graph, int width, int height, double reveal, bool color)
    {
        string Fit(string value, int columns)
        {
            value = Clean(value.ReplaceLineEndings(" ").Replace('\t', ' '));
            if (value.Length <= columns) return value;
            var starts = StringInfo.ParseCombiningCharacters(value);
            return starts.Length <= columns ? value : value[..starts[columns - 1]] + "…";
        }
        string Ink(string text, string tone) => color && text.Length != 0 ? $"\u001b[{tone}m{text}\u001b[0m" : text;
        int count = nodes.Length == 0 ? 0 : 1 + (int)Math.Floor((nodes.Length - 1) * reveal);
        var visible = nodes.Take(count).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        int edges = graph.Edges.Count(e => visible.Contains(e.Source) && visible.Contains(e.Target));
        int memories = nodes.Take(count).Count(n => n.Kind == "memory");
        int skills = count - memories;
        int barWidth = Math.Min(30, (width - 18) / 2);
        var lines = new List<string>
        {
            Ink("Learning journey", "1"),
            Fit($"{count}/{nodes.Length} entries  ·  {edges} links", width),
            Ink($"■ {skills} skills", "36") + "   " + Ink($"▪ {memories} memories", "33"),
            new string('─', width)
        };
        if (nodes.Length == 0)
            lines.Add(Fit("No learned skills or selected memories yet.", width));
        else
        {
            // Keep the calendar buckets and scale fixed while replaying the graph.
            var days = nodes.GroupBy(JourneyDate).ToArray();
            int rows = height - 6;
            int groupSize = (days.Length + rows - 1) / rows;
            var buckets = days.Chunk(groupSize).Select(group => group.SelectMany(day => day).ToArray()).ToArray();
            int peak = Math.Max(5, buckets.Max(bucket => bucket.Length));
            foreach (var bucket in buckets)
            {
                var entries = bucket.TakeWhile(n => visible.Contains(n.Id)).ToArray();
                if (entries.Length == 0) break;
                int notes = entries.Count(n => n.Kind == "memory");
                int learned = entries.Length - notes;
                int blocks = Math.Max((notes > 0 && learned > 0) ? 2 : 1, (int)Math.Round((double)entries.Length * barWidth / peak));
                int left = learned == 0 ? 0 : notes == 0 ? blocks :
                    Math.Clamp((int)Math.Round((double)learned * blocks / entries.Length), 1, blocks - 1);
                string bar = Ink(new string('■', left), "36") + Ink(new string('▪', blocks - left), "33");
                string title = Fit(entries[0].Label, width - barWidth - 18);
                lines.Add($"{JourneyDate(entries[0]),-10} {entries.Length,4}  {bar}{new string(' ', barWidth - blocks)} {title}");
            }
            if (groupSize > 1) lines.Add(Fit($"Rows group up to {groupSize} dates, starting at the date shown.", width));
        }
        if (graph.Stats.Truncated) lines.Add(Fit("Some entries were omitted at the graph limit.", width));
        return string.Join(Environment.NewLine, lines);
    }
}
