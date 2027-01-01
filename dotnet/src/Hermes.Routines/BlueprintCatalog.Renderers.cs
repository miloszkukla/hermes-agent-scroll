using System.Text;
using System.Text.Json;

namespace Hermes.Routines;

public static partial class BlueprintCatalog
{
    /// <summary>Render a slash command for the chat input box. This is not a shell command.</summary>
    public static string Command(string key, IReadOnlyDictionary<string, string>? values = null)
    {
        var template = Require(key);
        var inputs = RenderValues(template, values);
        var text = new StringBuilder("/blueprint ").Append(template.Key);
        foreach (var slot in template.Slots)
        {
            if (!inputs.TryGetValue(slot.Name, out var value)) continue;
            text.Append(' ').Append(slot.Name).Append('=');
            if (slot.Type == BlueprintSlotType.Text || value.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\'))
                text.Append('"').Append(value.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
            else text.Append(value);
        }
        return text.ToString();
    }

    /// <summary>Render the upstream link format without registering or opening a URL.</summary>
    public static string DeepLink(string key, IReadOnlyDictionary<string, string>? values = null)
    {
        var template = Require(key);
        var inputs = RenderValues(template, values);
        var url = new StringBuilder("hermes://blueprint/").Append(Uri.EscapeDataString(template.Key));
        char separator = '?';
        foreach (var slot in template.Slots)
        {
            if (!inputs.TryGetValue(slot.Name, out var value)) continue;
            url.Append(separator).Append(slot.Name).Append('=').Append(Uri.EscapeDataString(value).Replace("%20", "+"));
            separator = '&';
        }
        return url.ToString();
    }

    // Catalog display preserves even an unusable source default. A caller-supplied edit must validate.
    private static IReadOnlyDictionary<string, string> RenderValues(AutomationBlueprint template,
        IReadOnlyDictionary<string, string>? values) =>
        values is { Count: > 0 } ? Fill(template.Key, values).Values : Resolve(template, null);

    public static JsonElement FormSchema(string key) => Schema(Require(key), entry: false);

    public static JsonElement CatalogEntry(string key) => Schema(Require(key), entry: true);

    private static JsonElement Schema(AutomationBlueprint template, bool entry)
    {
        var data = new Dictionary<string, object?>
        {
            ["key"] = template.Key,
            ["title"] = template.Title,
            ["description"] = template.Description,
            ["category"] = template.Category,
            ["tags"] = template.Tags,
            ["fields"] = template.Slots.Select(slot => new
            {
                name = slot.Name, type = slot.Type.ToString().ToLowerInvariant(), label = slot.Label,
                @default = slot.Default, options = slot.Options, optional = slot.Optional, strict = slot.Strict, help = slot.Help
            })
        };
        if (entry)
        {
            data["source"] = template.Source;
            data["plugin"] = template.Plugin;
            data["schedule"] = template.ScheduleTemplate;
            data["scheduleHuman"] = template.ScheduleHuman;
            data["command"] = Command(template.Key);
            data["appUrl"] = DeepLink(template.Key);
        }
        return JsonSerializer.SerializeToElement(data);
    }
}
