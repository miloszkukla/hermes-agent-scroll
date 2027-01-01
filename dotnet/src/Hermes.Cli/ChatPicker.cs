using System.Globalization;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string ResumeUsage = "Use /resume, /resume N, /resume ID or TITLE, /resume all, /resume full or /resume search TEXT.";
    private const string SessionHelp = "/title [NAME]   /new [NAME]   /branch [--here] [NAME]   /fork [NAME]";
    internal static bool IsSessionCommand(string command) => command is "/resume" or "/continue" or "/new" or "/reset" or
        "/clear" or "/title" or "/rename" or "/branch" or "/fork";

    private sealed record ResumeRequest(string? Target = null, string? Search = null, bool Full = false, int? Number = null,
        bool Wrapped = false)
    {
        internal static ResumeRequest Parse(string action, string argument)
        {
            if (argument.Length > 512 || !TerminalText.ValidNote(argument) || argument.Contains('\n'))
                throw new ArgumentException(ResumeUsage);
            if (action == "/continue" && argument.Length == 0) return new("latest");
            if (argument.Length > 1 && (argument[0], argument[^1]) is ('"', '"') or ('\'', '\'') or ('<', '>') or ('[', ']'))
            {
                string unwrapped = argument[1..^1].Trim();
                if (unwrapped.Length == 0) throw new ArgumentException(ResumeUsage);
                return new(unwrapped, Wrapped: true);
            }
            var (word, rest) = SplitCommand(argument);
            if (word is "search" or "--search")
                return rest.Length == 0 ? throw new ArgumentException(ResumeUsage) : new(Search: rest);
            bool full = false, all = false;
            while (word is "all" or "full")
            {
                if (word == "all" && all || word == "full" && full) throw new ArgumentException(ResumeUsage);
                full |= word == "full";
                all |= word == "all";
                (word, rest) = SplitCommand(rest);
            }
            if (word.Length == 0) return new(Full: full);
            if (rest.Length == 0 && word.All(char.IsAsciiDigit))
                return new(Full: full, Number: NumberOnPage(word));
            if (all || full || word.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException(ResumeUsage);
            return new(argument);
        }
    }

    private sealed record ChatOption<T>(T Selection, string Id, string Title, DateTimeOffset Updated,
        int Messages, string? Model, bool Pinned, bool Running = false) where T : class;

    private sealed record ChatPage<T>(IReadOnlyList<ChatOption<T>> Items, bool More) where T : class;
    private const int PageSize = 10;

    private static int NumberOnPage(string input) =>
        int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index is >= 1 and <= PageSize
            ? index : throw new ArgumentException("Choose a displayed chat number from 1 to 10.");

    // A pick is a separate input mode. Only numbers typed here or an explicit /resume N select a row.
    // Previously visited pages retain their exact choices, including the owner's revision checks.
    private async Task<T?> PickChatAsync<T>(ResumeRequest request, string scope, Func<Task<ChatPage<T>>> nextPage,
        CancellationToken token) where T : class
    {
        var pages = new List<ChatPage<T>>();
        var secrets = TerminalSecrets();
        int page = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (page >= 100) throw new InvalidOperationException("Refine the list with /resume search TEXT.");
            if (page == pages.Count) pages.Add(await nextPage());
            var current = pages[page];
            if (current.Items.Count == 0)
            {
                diagnostics.WriteLine("No matching chats here.");
                return null;
            }
            if (request.Number is { } direct)
                return direct <= current.Items.Count ? current.Items[direct - 1].Selection :
                    throw new ArgumentException("Choose an available chat number with /resume.");

            diagnostics.WriteLine($"{scope}   •   page {page + 1}");
            for (int i = 0; i < current.Items.Count; i++)
            {
                var row = current.Items[i];
                string title = TerminalText.Visible(row.Title, secrets, request.Full ? 256 : 72);
                string id = TerminalText.Visible(row.Id, secrets, 256);
                string flag = (row.Pinned ? " [pinned]" : "") + (row.Running ? " [active]" : "");
                diagnostics.WriteLine($"{i + 1,2}. {row.Updated.LocalDateTime:yyyy-MM-dd HH:mm}  {title}{flag}");
                if (request.Full)
                    diagnostics.WriteLine($"    {id}   {row.Messages} messages   {TerminalText.Visible(row.Model, secrets)}");
            }
            string paging = (page > 0 ? "   p previous" : "") + (current.More ? "   n next" : "");
            diagnostics.WriteLine($"Select 1–{current.Items.Count} or /resume N.{paging}   Enter cancels.");
            diagnostics.Flush();
            DiscardTerminalInput(token);
            string? reply;
            if (_editor == null)
            {
                diagnostics.Write("pick › ");
                diagnostics.Flush();
                reply = await ReadLineAsync(token);
            }
            else reply = await _editor.ReadAsync(token, "pick");
            if (string.IsNullOrWhiteSpace(reply)) return null;
            string line = reply.Trim();
            switch (line.ToLowerInvariant())
            {
                case "q" or "cancel": return null;
                case "n" or "next" when current.More:
                    page++;
                    continue;
                case "p" or "previous" when page > 0:
                    page--;
                    continue;
            }
            var (verb, argument) = SplitCommand(line);
            int selected = NumberOnPage(verb == "/resume" ? argument : line);
            if (selected > current.Items.Count) throw new ArgumentException("Choose a displayed chat number.");
            return current.Items[selected - 1].Selection;
        }
    }
}
