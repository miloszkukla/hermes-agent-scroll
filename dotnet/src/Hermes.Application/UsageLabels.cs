namespace Hermes.Application;

/// <summary>Project labels only after pricing has used the original, exact model IDs.</summary>
public sealed class UsageLabels(Func<string, string>? redact)
{
    public string Model(string name)
    {
        if (redact == null || name.Length is 0 or > 512 || name[0] is '/' or '.' or '~' ||
            name.Contains(":/", StringComparison.Ordinal) || name.Contains("//", StringComparison.Ordinal) ||
            name.Contains('/') && (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) ||
            name.Contains("/.", StringComparison.Ordinal) || name.Any(c => !char.IsLetterOrDigit(c) &&
                c is not ('-' or '_' or '.' or ':' or '+' or '/')))
            return "Model withheld";
        return redact(name);
    }

    public string Title(string title)
    {
        if (redact == null || title.Length > 2048 || WorkspaceReferences.HasHiddenControls(title) ||
            title.Contains('\\') || title.Contains(":/", StringComparison.Ordinal) ||
            title.Contains("@file:", StringComparison.OrdinalIgnoreCase) || title.Contains("@folder:", StringComparison.OrdinalIgnoreCase))
            return "Title withheld";
        // A title can be generated from the user's first question.
        for (int i = 0; i < title.Length; i++)
            if (title[i] == '/' && (i == 0 || char.IsWhiteSpace(title[i - 1]) || "\"'(=[{`~/.".Contains(title[i - 1])))
                return "Title withheld";
        return redact(title);
    }
}
