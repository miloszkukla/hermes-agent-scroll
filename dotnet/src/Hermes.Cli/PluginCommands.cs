using System.Text.Json;
using Hermes.Application;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private const string PluginRefusal = "Use /plugins without arguments at an idle, attended private terminal.";

    private int Plugins(CancellationToken token)
    {
        if (_args.Action is not ("" or "list") || _args.At(2) != null ||
            _args.Keys.Any(key => key is not ("source-home" or "home" or "profile" or "json" or "format")) ||
            _args.Get("format") is not (null or "json"))
            throw new ArgumentException("Use plugins [list] [--source-home DIR] [--json]. Plugin management is unavailable.");

        // Profile and AgentHost constructors normally create the profile and initialize ledgers.
        // A standalone inspection must leave even a missing profile untouched.
        string? source = _args.Get("source-home");
        string profile = _args.Get("profile") ?? "default";
        if (!Profile.ValidName(profile)) throw new ArgumentException("Choose a valid local profile name.");
        string root = _args.Get("home") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HermesDotNet");
        var inventory = PluginReader.Read(source ?? Path.Combine(root, "profiles", profile), source != null, [], token);
        if (_args.Json) output.WriteLine(JsonSerializer.Serialize(inventory, Json));
        else ShowPlugins(inventory);
        return 0;
    }

    private void ChatPlugins(Conversation chat, string argument, CancellationToken token)
    {
        if (argument.Length != 0 || !PrivateWriteTerminal || chat.Session != null &&
            _host.Store.Get(chat.Session.Id) is not { ApiManaged: false, Archived: false })
            throw new ArgumentException(PluginRefusal);
        ShowPlugins(_host.InspectPlugins(token: token));
    }

    private void ShowPlugins(PluginInventory inventory)
    {
        output.WriteLine(inventory.External ? "Selected Hermes home" : "Current profile");
        output.WriteLine(inventory.RuntimeNotice);
        foreach (string warning in inventory.Warnings) output.WriteLine(warning);
        if (inventory.Plugins.Count == 0) output.WriteLine("No plugin manifests found.");
        else output.WriteLine("Name    Version    Python status");
        foreach (var plugin in inventory.Plugins)
            output.WriteLine($"{plugin.Name}    {plugin.Version ?? "Unknown"}    {plugin.Status}");
    }
}
