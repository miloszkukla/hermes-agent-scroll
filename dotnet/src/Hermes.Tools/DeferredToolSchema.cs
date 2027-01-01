using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hermes.Context;

namespace Hermes.Tools;

/// <summary>A bounded, offline subset of JSON Schema for tools whose provider sees only an object envelope.</summary>
internal sealed class DeferredToolSchema
{
    internal sealed record Problem(string Path, string Constraint);

    private readonly Dictionary<string, JsonElement> _references = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);
    internal JsonElement Root { get; }

    private DeferredToolSchema(JsonElement root)
    {
        Root = root;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
        var metadata = new StringBuilder();
        CollectMetadata(root, metadata);
        var decoded = metadata.ToString();
        Require(!SystemPromptBuilder.ContainsSuspiciousInstructions(decoded) && SecretRedactor.Redact(decoded) == decoded);
        int remaining = 2048;
        Prepare(root, 0, ref remaining);
    }

    internal static DeferredToolSchema? Load(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 65_536) return null;
        try
        {
            return new DeferredToolSchema(JsonElement.Parse(text, new() { AllowDuplicateProperties = false, MaxDepth = 32 }));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or
            InvalidOperationException or FormatException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    // Validate decoded annotation text, including escaped characters, before exposing a schema to the model.
    private static void CollectMetadata(JsonElement element, StringBuilder text)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
            {
                text.AppendLine(property.Name);
                CollectMetadata(property.Value, text);
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CollectMetadata(item, text);
        else if (element.ValueKind == JsonValueKind.String)
            text.AppendLine(element.GetString());
    }

    // TryGetDecimal can silently round a number, which must not convert a fractional argument to an integer.
    private static bool ExactNumber(JsonElement value, out decimal number)
    {
        if (value.TryGetInt64(out var integer))
        {
            number = integer;
            return true;
        }
        return value.TryGetDecimal(out number) && JsonElement.DeepEquals(value, JsonSerializer.SerializeToElement(number));
    }

    private static bool ValidType(JsonElement type) =>
        type.ValueKind == JsonValueKind.String && type.GetString() is "object" or "array" or "string" or
            "integer" or "number" or "boolean" or "null";

    private JsonElement Resolve(string pointer)
    {
        // Never consult a URI registry, the filesystem or an HTTP resolver.
        Require(pointer.StartsWith("#/$defs/", StringComparison.Ordinal) ||
            pointer.StartsWith("#/definitions/", StringComparison.Ordinal));
        var target = Root;
        foreach (var encoded in pointer[2..].Split('/'))
        {
            Require(encoded.Length != 0 && !encoded.Contains('%'));
            var key = encoded.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            Require(target.ValueKind == JsonValueKind.Object && target.TryGetProperty(key, out target));
        }
        return target;
    }

    // Reject unsupported constraints even in optional fields and unused branches. Limit expansion of local references.
    private void Prepare(JsonElement schema, int depth, ref int remaining)
    {
        Require(depth <= 24 && --remaining >= 0);
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False) return;
        Require(schema.ValueKind == JsonValueKind.Object);
        foreach (var property in schema.EnumerateObject())
        {
            var keyword = property.Name;
            var value = property.Value;
            switch (keyword)
            {
                case "$comment": case "$schema": case "title": case "description":
                    Require(value.ValueKind == JsonValueKind.String);
                    break;
                case "default": case "examples": case "example": case "const":
                    break;
                case "type":
                    Require(ValidType(value) || value.ValueKind == JsonValueKind.Array &&
                        value.GetArrayLength() is > 0 and <= 7 && value.EnumerateArray().All(ValidType) &&
                        value.EnumerateArray().Select(t => t.GetString()).Distinct().Count() == value.GetArrayLength());
                    break;
                case "nullable": case "deprecated": case "readOnly": case "writeOnly":
                    Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False);
                    break;
                case "required":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 256 &&
                        value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) &&
                        value.EnumerateArray().Select(t => t.GetString()).Distinct().Count() == value.GetArrayLength());
                    break;
                case "enum":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= 256);
                    break;
                case "properties": case "$defs": case "definitions":
                    Require(value.ValueKind == JsonValueKind.Object && value.GetPropertyCount() <= 256);
                    foreach (var child in value.EnumerateObject()) Prepare(child.Value, depth + 1, ref remaining);
                    break;
                case "additionalProperties": case "items": case "not":
                    Prepare(value, depth + 1, ref remaining);
                    break;
                case "anyOf": case "oneOf": case "allOf":
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() is > 0 and <= 32);
                    foreach (var branch in value.EnumerateArray()) Prepare(branch, depth + 1, ref remaining);
                    break;
                case "minProperties": case "maxProperties": case "minItems": case "maxItems":
                case "minLength": case "maxLength":
                    Require(value.TryGetInt32(out var count) && count >= 0);
                    break;
                case "minimum": case "maximum": case "exclusiveMinimum": case "exclusiveMaximum": case "multipleOf":
                    Require(ExactNumber(value, out var number) && (keyword != "multipleOf" || number > 0));
                    break;
                case "uniqueItems":
                    Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False);
                    break;
                case "pattern":
                    var pattern = value.GetString()!;
                    Require(pattern is { Length: <= 512 } && _patterns.Count < 16);
                    if (!_patterns.ContainsKey(pattern))
                        _patterns.Add(pattern, new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                            TimeSpan.FromMilliseconds(50)));
                    break;
                case "$ref":
                    var pointer = value.GetString();
                    Require(pointer != null);
                    if (!_references.TryGetValue(pointer!, out var reference))
                        _references.Add(pointer!, reference = Resolve(pointer!));
                    Prepare(reference, depth + 1, ref remaining);
                    break;
                default:
                    throw new InvalidDataException();
            }
        }
    }

    internal Problem? Validate(JsonElement arguments, CancellationToken token)
    {
        var budget = new Budget(token);
        try { return Check(Root, arguments, "arguments", budget); }
        catch (Exception ex) when (ex is InvalidDataException or RegexMatchTimeoutException or OverflowException)
        {
            return new Problem("arguments", "validation_budget");
        }
    }

    private sealed class Budget(CancellationToken token)
    {
        private int _remaining = 32_768;

        internal void Spend(int amount = 1)
        {
            token.ThrowIfCancellationRequested();
            _remaining -= amount;
            if (_remaining < 0) throw new InvalidDataException();
        }
    }

    private static bool HasType(JsonElement value, JsonElement type) => type.GetString() switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "number" => value.ValueKind == JsonValueKind.Number,
        "integer" => value.ValueKind == JsonValueKind.Number && ExactNumber(value, out var n) && decimal.Truncate(n) == n,
        _ => false
    };

    private static string ChildPath(string path, string name) =>
        name.Length <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? $"{path}.{name}" : $"{path}.[field]";

    private Problem? Check(JsonElement schema, JsonElement value, string path, Budget budget)
    {
        budget.Spend();
        if (schema.ValueKind == JsonValueKind.False) return new(path, "false");
        if (schema.ValueKind == JsonValueKind.True) return null;
        var acceptsNull = value.ValueKind == JsonValueKind.Null &&
            schema.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean();
        if (schema.TryGetProperty("$ref", out var reference) &&
            Check(_references[reference.GetString()!], value, path, budget) is { } problem)
            return problem;
        if (!acceptsNull && schema.TryGetProperty("type", out var type) && !(type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => HasType(value, t)) : HasType(value, type)))
            return new(path, "type");
        if (schema.TryGetProperty("const", out var literal) && !JsonElement.DeepEquals(literal, value)) return new(path, "const");
        if (schema.TryGetProperty("enum", out var choices))
        {
            budget.Spend(choices.GetArrayLength());
            if (!choices.EnumerateArray().Any(c => JsonElement.DeepEquals(c, value))) return new(path, "enum");
        }
        if (schema.TryGetProperty("not", out var forbidden) && Check(forbidden, value, path, budget) == null)
            return new(path, "not");
        foreach (var keyword in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (!schema.TryGetProperty(keyword, out var variants)) continue;
            var count = 0;
            foreach (var branch in variants.EnumerateArray())
            {
                var failure = Check(branch, value, path, budget);
                if (failure == null) count++;
                else if (keyword == "allOf") return failure;
            }
            if (count == 0 || keyword == "oneOf" && count != 1) return new(path, keyword);
        }

        bool Below(string key, int size) => schema.TryGetProperty(key, out var low) && size < low.GetInt32();
        bool Above(string key, int size) => schema.TryGetProperty(key, out var high) && size > high.GetInt32();
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var size = value.GetPropertyCount();
                budget.Spend(size);
                if (Below("minProperties", size)) return new(path, "minProperties");
                if (Above("maxProperties", size)) return new(path, "maxProperties");
                if (schema.TryGetProperty("required", out var required))
                {
                    foreach (var item in required.EnumerateArray())
                        if (!value.TryGetProperty(item.GetString()!, out _))
                            return new(ChildPath(path, item.GetString()!), "required");
                }
                var declared = schema.TryGetProperty("properties", out var properties);
                var extra = schema.TryGetProperty("additionalProperties", out var additional);
                foreach (var property in value.EnumerateObject())
                {
                    if (declared && properties.TryGetProperty(property.Name, out var child))
                    {
                        if (Check(child, property.Value, ChildPath(path, property.Name), budget) is { } invalid) return invalid;
                    }
                    else if (extra)
                    {
                        if (additional.ValueKind == JsonValueKind.False) return new(path, "additionalProperties");
                        if (Check(additional, property.Value, path, budget) is { } invalid) return invalid;
                    }
                }
                break;
            case JsonValueKind.Array:
                var length = value.GetArrayLength();
                if (Below("minItems", length)) return new(path, "minItems");
                if (Above("maxItems", length)) return new(path, "maxItems");
                if (schema.TryGetProperty("items", out var items))
                {
                    int index = 0;
                    foreach (var item in value.EnumerateArray())
                        if (Check(items, item, $"{path}[{index++}]", budget) is { } invalid) return invalid;
                }
                if (schema.TryGetProperty("uniqueItems", out var unique) && unique.GetBoolean())
                {
                    budget.Spend(checked(length * (length - 1) / 2));
                    var entries = value.EnumerateArray().ToArray();
                    for (int i = 0; i < entries.Length; i++)
                        for (int j = 0; j < i; j++)
                            if (JsonElement.DeepEquals(entries[i], entries[j])) return new(path, "uniqueItems");
                }
                break;
            case JsonValueKind.String:
                var text = value.GetString()!;
                budget.Spend(text.Length / 128);
                var count = text.EnumerateRunes().Count();
                if (Below("minLength", count)) return new(path, "minLength");
                if (Above("maxLength", count)) return new(path, "maxLength");
                if (schema.TryGetProperty("pattern", out var pattern) && !_patterns[pattern.GetString()!].IsMatch(text))
                    return new(path, "pattern");
                break;
            case JsonValueKind.Number:
                if (!ExactNumber(value, out var n)) return new(path, "number");
                if (schema.TryGetProperty("minimum", out var min) && n < min.GetDecimal()) return new(path, "minimum");
                if (schema.TryGetProperty("maximum", out var max) && n > max.GetDecimal()) return new(path, "maximum");
                if (schema.TryGetProperty("exclusiveMinimum", out var lower) && n <= lower.GetDecimal()) return new(path, "exclusiveMinimum");
                if (schema.TryGetProperty("exclusiveMaximum", out var upper) && n >= upper.GetDecimal()) return new(path, "exclusiveMaximum");
                if (schema.TryGetProperty("multipleOf", out var multiple) && n % multiple.GetDecimal() != 0) return new(path, "multipleOf");
                break;
        }
        return null;
    }
}
