using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;

namespace Hermes.Routines;

/// <summary>A pending private proposal. Only the scheduler that read it can accept or dismiss it.</summary>
public sealed class RoutineSuggestion
{
    internal RoutineStore Owner { get; }
    internal string Body { get; }
    private readonly SuggestionData _data;
    public string Id => _data.Id;
    public DateTimeOffset CreatedAt => _data.CreatedAt;
    public string Title => _data.Title;
    public string Description => _data.Description;
    public string Source => _data.Source;
    public string DedupKey => _data.DedupKey;
    public RoutineDraft Draft => _data.Draft;

    internal RoutineSuggestion(RoutineStore owner, SuggestionData data, string? body = null)
    {
        Owner = owner;
        _data = data;
        Body = body ?? JsonSerializer.Serialize(data);
    }
}

internal sealed record SuggestionData(string Id, DateTimeOffset CreatedAt, string Title, string Description,
    string Source, string DedupKey, RoutineDraft Draft)
{
    internal const int PendingLimit = 5;
    internal const int HistoryLimit = 100;
    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly JsonSerializerOptions Input = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Strict.GetBytes(value)));

    internal static string Field(string value, int limit, bool multiline = false, bool empty = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > limit || !empty && string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Provide a routine field of at most {limit} characters.");
        _ = Strict.GetByteCount(value);
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (multiline && rune.Value is '\r' or '\n' or '\t') continue;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw new ArgumentException("Remove hidden or control characters from the routine.");
        }
        if (SecretRedactor.Redact(value) != value)
            throw new ArgumentException("Remove credentials from the proposed routine.");
        return value.Trim();
    }

    internal static void CheckDraft(RoutineDraft draft, string? source)
    {
        ArgumentNullException.ThrowIfNull(draft);
        Field(draft.Name, 200);
        Field(draft.Prompt, 16_384, multiline: true);
        Field(draft.Schedule, 512);
        if (draft.TimeZone != null) Field(draft.TimeZone, 128);
        if (draft.Workspace != null)
        {
            if (source != "usage" || !Path.IsPathFullyQualified(draft.Workspace) ||
                Field(draft.Workspace, 4096) != draft.Workspace)
                throw new ArgumentException("Only a usage suggestion can select an absolute workspace.");
        }
        if (source != null && draft.Delivery != null)
            throw new ArgumentException("A suggestion cannot select a report destination.");
    }

    internal void Check()
    {
        if (Source is not ("catalog" or "blueprint" or "usage" or "integration"))
            throw new ArgumentException("Unknown routine suggestion source.");
        if (!RoutineExecution.ValidSession(Id) || CreatedAt.Offset != TimeSpan.Zero ||
            Field(Title, 200) != Title || Field(Description, 4096, multiline: true, empty: true) != Description ||
            Field(DedupKey, 256) != DedupKey)
            throw new ArgumentException("Invalid suggestion details.");
        CheckDraft(Draft, Source);
    }

    internal static RoutineSuggestion Read(RoutineStore owner, string id, string key, string stamp, string body)
    {
        try
        {
            var data = JsonSerializer.Deserialize<SuggestionData>(body, Input) ?? throw new JsonException();
            data.Check();
            if (data.Id != id || Hash(data.DedupKey) != key || Hash(body) != stamp)
                throw new JsonException();
            return new(owner, data, body);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("A stored routine suggestion is invalid. No decision was made.");
        }
    }
}
