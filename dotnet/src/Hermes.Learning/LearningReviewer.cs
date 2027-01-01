using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;
using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Learning;

public sealed record LearningResult(ReviewSignals Signals, int Suggested, int Applied, int Declined, int Skipped, string Message)
{
    public int Staged { get; init; }
}

/// <summary>Reviews a completed interactive turn using a single tool-free provider request.</summary>
public sealed class LearningReviewer
{
    private sealed record Draft(string Target, string Content, string? Name = null, string? Description = null);
    private sealed record Envelope(Draft[] Suggestions);

    private const int MaxResponse = 8192;
    private static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        MaxDepth = 5,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    private static readonly Regex Name = new(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly string _profileHome;
    private readonly int _memoryInterval;
    private readonly int _skillInterval;
    private readonly SessionStore? _store;
    internal Func<string, string, IReadOnlyList<string>, ILibraryInbox>? CreateInbox { get; init; }
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Memory, long Skills)> _local = new(StringComparer.Ordinal);

    public LearningReviewer(string profileHome, int memoryInterval = 10, int skillInterval = 10, SessionStore? store = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileHome);
        ArgumentOutOfRangeException.ThrowIfNegative(memoryInterval);
        ArgumentOutOfRangeException.ThrowIfNegative(skillInterval);
        _profileHome = Path.GetFullPath(profileHome);
        _memoryInterval = memoryInterval;
        _skillInterval = skillInterval;
        _store = store;
    }

    public async Task<LearningResult> ReviewAsync(string sessionId, IReadOnlyList<ChatMessage> history,
        IChatProvider provider, ApprovalHandler? approve, bool force = false, string? focus = null,
        Action<TokenUsage>? onUsage = null, IReadOnlyList<string>? knownSecrets = null,
        CancellationToken cancellationToken = default, int inputBudget = 4096)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        var signals = new ReviewSignals(0, 0, false, false, false, false, false, []);
        int suggested = 0, applied = 0, declined = 0, skipped = 0;
        ILibraryInbox? inbox = null;
        LearningResult Result(string message)
        {
            int staged = inbox?.StagedCount ?? 0;
            if (staged > 0) message += $" Staged {staged} for review. Check /memory pending or /skills pending.";
            return new(signals, suggested, applied, declined, skipped, message) { Staged = staged };
        }

        if (!_running.TryAdd(sessionId, 0))
            return Result(force ? "This conversation is already being reviewed." : "");
        try
        {
            if (approve == null)
                return Result("Learning requires interactive approval.");
            var saved = _store?.ReviewProgress(sessionId) ?? _local.GetValueOrDefault(sessionId);
            signals = ReviewSignals.Evaluate(history, _memoryInterval, _skillInterval, saved.Memory, saved.Skills);
            if (!signals.Completed)
                return Result(force ? "Finish a conversation turn before reviewing it." : "");
            if (!force && !signals.Due)
                return Result("");
            var through = ReviewSignals.Position(history[^1], history.Count - 1);
            var memory = force || signals.MemoryReviewDue;
            var skills = force || signals.SkillReviewDue;
            var secrets = knownSecrets ?? [];
            var request = ReviewPrompt.Create(history, signals, memory, skills, focus, secrets,
                inputBudget, new SkillCatalog(_profileHome), cancellationToken);
            if (request == null)
                return Result("There is not enough reviewable text within the model's input budget.");

            void MarkReviewed()
            {
                cancellationToken.ThrowIfCancellationRequested();
                var memoryMark = memory && (force || !signals.MemoryJoinedSkillReview) ? through : 0;
                var skillMark = skills ? through : 0;
                if (_store != null)
                    _store.SaveReviewProgress(sessionId, memoryMark, skillMark);
                else
                    _local[sessionId] = (Math.Max(saved.Memory, memoryMark), Math.Max(saved.Skills, skillMark));
            }

            if (!force)
            {
                var target = memory && skills ? "memory and skill" : memory ? "memory" : "skill";
                var preview = new ApprovalRequest("learning_review", $"Review this chat for {target} suggestions?",
                    "Send these excerpts to the selected model in one additional request. " +
                    "You can approve or decline each proposed change separately.\n\n" + request.Preview);
                var accepted = await approve(preview, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!accepted)
                {
                    MarkReviewed();
                    return Result("Review declined. No excerpts were sent.");
                }
            }

            var drafts = await GenerateAsync(provider, request, onUsage, cancellationToken).ConfigureAwait(false);
            suggested = drafts.Length;
            bool prompted = false, approved = false;
            async Task<bool> Confirm(ApprovalRequest change, CancellationToken token)
            {
                if (prompted || change.ToolName is not ("memory" or "skill_manage"))
                    return false;
                prompted = true;
                var preview = change with
                {
                    Description = "Learning suggestion · " + change.Description,
                    Details = SecretRedactor.Redact(change.Details, secrets)
                };
                approved = await approve(preview, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return approved;
            }

            // The optional existing-guide target is a local snapshot. Model input never supplies a path or patch.
            inbox = CreateInbox?.Invoke(sessionId, force ? "learn" : "review", secrets);
            await using var tools = new WorkspaceTools(_profileHome, null, Confirm) { IsTeachingSkill = force, Inbox = inbox };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int notes = 0, guides = 0;
            foreach (var draft in drafts)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var content = draft.Content.Trim();
                var update = request.Guide != null && draft is
                    { Target: "skill_update", Name: SkillEvidence.Reference, Description: null } &&
                    ReviewPrompt.SafeLesson(content, secrets);
                var call = update ? null : ProposedCall(draft, memory, skills, secrets);
                if ((!update && call == null) || !seen.Add(content) ||
                    (draft.Target is "skill" or "skill_update" ? ++guides > 1 : ++notes > 2))
                {
                    skipped++;
                    continue;
                }

                prompted = approved = false;
                int before = inbox?.StagedCount ?? 0;
                var result = update
                    ? await tools.Skills.AppendLessonAsync(request.Guide!, content, Confirm, cancellationToken, inbox).ConfigureAwait(false)
                    : await tools.ExecuteAsync(call!, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (inbox?.StagedCount > before) continue;
                if (prompted && !approved)
                    declined++;
                else if (approved && !result.IsError)
                    applied++;
                else
                    skipped++;
            }
            MarkReviewed();
            var noun = suggested == 1 ? "suggestion" : "suggestions";
            return Result(suggested == 0 ? "No durable changes were suggested."
                : $"Reviewed {suggested} {noun}. Saved {applied}, declined {declined}, skipped {skipped}.");
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Provider failures, invalid responses and profile errors can contain private text.
            return Result(applied == 0 ? "The learning review could not finish. No changes were saved."
                : $"The learning review stopped after saving {applied} approved changes.");
        }
        finally
        {
            _running.TryRemove(sessionId, out _);
        }
    }

    private static async Task<Draft[]> GenerateAsync(IChatProvider provider, ReviewPrompt prompt,
        Action<TokenUsage>? usage, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var limit = deadline.Token;
        long streamed = 0;
        var reply = await provider.CompleteAsync(prompt.Messages, [], chunk =>
        {
            limit.ThrowIfCancellationRequested();
            streamed += chunk.Length;
            if (streamed > MaxResponse)
                throw new InvalidDataException();
        }, value =>
        {
            if (!limit.IsCancellationRequested)
                usage?.Invoke(value);
        }, limit).WaitAsync(limit).ConfigureAwait(false);
        limit.ThrowIfCancellationRequested();
        if (reply.Role != "assistant" || reply.IsError || reply.ToolCalls is { Count: > 0 } ||
            reply.Attachments is { Count: > 0 } || reply.Content.Length > MaxResponse)
            throw new InvalidDataException();
        var body = reply.Content.Trim();
        if (body.StartsWith("```json", StringComparison.OrdinalIgnoreCase) && body.EndsWith("```", StringComparison.Ordinal) && body.Length >= 10)
            body = body[7..^3].Trim();
        var envelope = JsonSerializer.Deserialize<Envelope>(body, Input);
        if (envelope?.Suggestions == null || envelope.Suggestions.Length > 3 || envelope.Suggestions.Any(d => d == null))
            throw new InvalidDataException();
        return envelope.Suggestions;
    }

    private static ToolCall? ProposedCall(Draft item, bool memory, bool skills, IReadOnlyList<string> secrets)
    {
        var content = item.Content.Trim();
        if (!ReviewPrompt.Safe(content, secrets))
            return null;
        if (memory && item.Target is "memory" or "user" && item.Name == null && item.Description == null && content.Length <= 400)
            return new ToolCall("learn", "memory", JsonSerializer.Serialize(new { action = "add", target = item.Target, content }));
        if (skills && item.Target == "skill" && item.Name is { Length: > 0 and <= 64 } name && Name.IsMatch(name) &&
            item.Description is { Length: > 0 and <= 60 } description && description.IndexOfAny(['\r', '\n']) < 0 &&
            content.Length <= 2_400 && !content.StartsWith("---", StringComparison.Ordinal) &&
            ReviewPrompt.Safe(name, secrets) && ReviewPrompt.Safe(description, secrets))
        {
            var template = SkillCatalog.Template(name, description, content);
            return new ToolCall("learn", "skill_manage", JsonSerializer.Serialize(new { action = "create", name, content = template }));
        }
        return null;
    }
}
