namespace Hermes.Application;

/// <summary>Normalize main's local aliases before checking arguments and permission requirements.</summary>
public static class WorktreeCommand
{
    public static string Action(string value) => value.ToLowerInvariant() switch
    {
        "" or "show" or "status" or "ls" => "list",
        "add" or "create" => "new",
        "clean" or "gc" => "prune",
        var action => action
    };
}
