namespace Hermes.Application;

public enum WriteAction { Pending, Mode, Diff, Approve, Reject }

/// <summary>Local operator controls shared by the private desktop and terminal.</summary>
public sealed record WriteCommand(string Area, WriteAction Action, string? Id = null, bool? Enabled = null)
{
    public static WriteCommand? Parse(string command, string argument)
    {
        string? area = command.ToLowerInvariant() switch
        {
            "/memory" => "memory",
            "/skills" => "skills",
            _ => null
        };
        if (area == null) return null;
        var fields = argument.Split((char[]?)null, 3,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length == 0) return null;
        var verb = fields[0].ToLowerInvariant();
        if (verb is not ("pending" or "diff" or "approval" or "mode" or "approve" or "apply" or
            "deny" or "reject" or "drop")) return null;
        if (fields.Length > 2 || argument.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw Usage();
        string? target = fields.Length == 2 ? fields[1].ToLowerInvariant() : null;
        if (verb is "approval" or "mode")
            return new(area, WriteAction.Mode, Enabled: target switch
            {
                null or "status" => null,
                "on" or "true" or "yes" or "1" or "enable" or "enabled" => true,
                "off" or "false" or "no" or "0" or "disable" or "disabled" => false,
                _ => throw Usage()
            });
        if (verb == "pending") return target == null ? new(area, WriteAction.Pending) : throw Usage();
        if (target == null || (target == "all" ? verb == "diff" :
            target.Length != 32 || !target.All(char.IsAsciiHexDigit))) throw Usage();
        return new(area, verb switch
        {
            "diff" => WriteAction.Diff,
            "approve" or "apply" => WriteAction.Approve,
            _ => WriteAction.Reject
        }, target);

        ArgumentException Usage() => new($"Use /{area} pending, approval [on|off|status], diff ID, approve ID or reject ID. Use all to review each item.");
    }
}
