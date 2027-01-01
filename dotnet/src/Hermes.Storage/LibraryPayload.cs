using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Storage;

internal static class LibraryPayload
{
    internal const int Maximum = 1536 * 1024;
    private static readonly UTF8Encoding StrictText = new(false, true);

    // Check the portable envelope and memory bounds. The owning tool still validates
    // the meaning of the plan and verifies the actual files under its publication lock.
    internal static bool Valid(string area, byte[] payload)
    {
        if (payload.Length is 0 or > Maximum) return false;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 5, AllowDuplicateProperties = false });
            var plan = doc.RootElement;
            if (plan.ValueKind != JsonValueKind.Object || plan.EnumerateObject().Any(field =>
                field.Name is not ("Area" or "Target" or "Category" or "Action" or "Files" or "Teaching" or "Identity" or "MissingParents")))
                return false;
            if (plan.GetProperty("Area").GetString() != area || !Component(plan.GetProperty("Target").GetString()) ||
                plan.TryGetProperty("Category", out var category) && category.ValueKind != JsonValueKind.Null && !Component(category.GetString()) ||
                plan.TryGetProperty("Teaching", out var teaching) && teaching.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            if (plan.TryGetProperty("Identity", out var identity) && identity.ValueKind != JsonValueKind.Null &&
                (identity.GetString() is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigitLower))) return false;
            if (plan.GetProperty("Action").GetString() is not ("update" or "create" or "archive" or "lesson")) return false;

            var files = plan.GetProperty("Files");
            if (files.GetArrayLength() is < 1 or > 64) return false;
            bool missing = plan.TryGetProperty("MissingParents", out var parents) && parents.ValueKind != JsonValueKind.Null;
            if (missing && parents.GetArrayLength() != files.GetArrayLength()) return false;
            string prefix = area == "memory" ? "memories/" : "skills/";
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int remaining = 1024 * 1024;
            foreach (var file in files.EnumerateArray())
            {
                if (file.EnumerateObject().Any(field => field.Name is not ("Path" or "Before" or "After")) ||
                    file.GetProperty("Path").GetString() is not { Length: <= 4096 } path ||
                    !path.StartsWith(prefix, StringComparison.Ordinal) || !path.Split('/').All(Component) ||
                    !paths.Add(path.Normalize())) return false;
                var before = file.GetProperty("Before");
                var after = file.GetProperty("After");
                if (missing && (!parents[paths.Count - 1].TryGetInt32(out int count) || count < 0 ||
                    count > path.Count(c => c == '/') || count > 0 && before.ValueKind != JsonValueKind.Null)) return false;
                if (before.ValueKind == JsonValueKind.Null && after.ValueKind == JsonValueKind.Null ||
                    !Image(before, ref remaining) || !Image(after, ref remaining)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or
            KeyNotFoundException or ArgumentException)
        {
            // Never disclose a file name or any part of the JSON in a validation error.
            return false;
        }
    }

    private static bool Component(string? part) =>
        !string.IsNullOrWhiteSpace(part) && part.Length <= 255 && !part.EndsWith('.') && !part.EndsWith(' ') &&
        !part.Any(c => c is '/' or '\\' or ':' || char.IsControl(c));

    private static bool Image(JsonElement image, ref int remaining)
    {
        if (image.ValueKind == JsonValueKind.Null) return true;
        var bytes = image.GetBytesFromBase64();
        if (bytes.Length > 256 * 1024 || (remaining -= bytes.Length) < 0) return false;
        foreach (byte value in bytes)
            if (value is < 32 and not (9 or 10 or 13) or 127) return false;
        _ = StrictText.GetCharCount(bytes);
        return true;
    }

    // Detect accidental corruption and substitution of a valid plan from a different
    // row. Someone with write access to the database can replace the checksum too.
    internal static byte[] Checksum(string profile, LibraryItem item, byte[] payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{profile}\0{item.SessionId}\0{item.Id}\0{item.Area}\0{item.Origin}\0{item.CreatedAt.UtcTicks}\0")));
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
}
