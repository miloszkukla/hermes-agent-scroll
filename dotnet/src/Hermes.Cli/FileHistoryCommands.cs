namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private async Task FileHistoryAsync(string sessionId, string command, string argument, CancellationToken token)
    {
        if (!CanAsk || ReferenceEquals(output, Console.Out) && Console.IsOutputRedirected ||
            ReferenceEquals(diagnostics, Console.Error) && Console.IsErrorRedirected)
            throw new InvalidOperationException("Review file history in an interactive terminal with private output.");

        if (command == "/file-history")
        {
            var changes = _host.FileHistory(sessionId, argument.Length == 0 ? null : argument);
            if (changes.Count == 0) output.WriteLine("No matching file edits in this live conversation.");
            foreach (var item in changes)
            {
                string kind = !item.ExistedBefore ? "created" : item.ExistsAfter ? "edited" : "removed";
                string size = item.BeforeBytes is int bytes ? $"  ({bytes:N0} bytes before)" : "";
                output.WriteLine(Clean($"{item.CheckpointId}  {item.CreatedAt:u}  {kind}  {item.Path}{size}"));
            }
            return;
        }

        string? destination = null;
        var (key, path) = SplitCommand(argument);
        string view = "";
        if (command == "/checkpoint-diff" && key is "--before" or "--after")
        {
            view = key;
            (key, path) = SplitCommand(path);
        }
        if (command == "/save-version")
        {
            string[] parts = path.Split(" --as ", StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts.Any(string.IsNullOrEmpty))
                throw new ArgumentException("Use /save-version ID PATH --as NEW_PATH.");
            (path, destination) = (parts[0], parts[1]);
        }
        if (key.Length == 0 || path.Length == 0)
            throw new ArgumentException("Use /checkpoint-diff [--before|--after] ID PATH. Use latest for the last edit of this path.");
        if (key == "latest")
            key = _host.FileHistory(sessionId, path).FirstOrDefault()?.CheckpointId
                ?? throw new InvalidOperationException("No matching file edits in this live conversation.");
        if (destination != null)
        {
            var result = await _host.SaveVersionAsync(sessionId, key, path, destination, ApproveAsync, token);
            output.WriteLine(Clean(result.Content));
            return;
        }

        var file = await _host.InspectFileAsync(sessionId, key, path, token);
        string text = view switch
        {
            "--before" => file.BeforeText ?? "The file did not exist before this edit.",
            _ when !file.AfterAvailable => "The saved comparison is unavailable. Use /checkpoint-diff --before ID PATH to review the earlier contents.",
            "--after" => file.AfterText ?? "This edit removed the file.",
            _ => file.Diff ?? "No changes to display."
        };
        output.WriteLine(Clean($"{file.Change.CheckpointId}  {file.Change.Path}\n{text}"));
    }
}
