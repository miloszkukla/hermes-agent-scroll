using Hermes.Context;
using Hermes.Core;
using Hermes.Runtime;

namespace Hermes.Application;

public enum BusyInputMode { Default, Queue, Steer, Interrupt }

/// <summary>Private input policy. It never changes provider settings or grants queue permissions.</summary>
public sealed class BusyInputSettings
{
    private readonly Profile _profile;
    private readonly string _path;
    private readonly Lock _gate = new();
    private BusyInputMode? _current;

    internal BusyInputSettings(Profile profile)
    {
        _profile = profile;
        _path = Path.Combine(profile.Home, "busy-input.json");
    }

    public const string Usage = "Use /busy status, /busy queue, /busy steer, /busy interrupt or /busy default.";
    public const string PrivateOnly = "Use /busy in a private local chat. Nothing was sent or changed.";
    public const string IdleOnly = "Change /busy at an idle private prompt after any approvals are closed.";

    public BusyInputMode Current
    {
        get
        {
            lock (_gate)
            {
                if (_current is { } mode) return mode;
                try { return (_current = Read()).Value; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _current = BusyInputMode.Default;
                    return BusyInputMode.Default;
                }
            }
        }
    }

    public static BusyInputMode? Parse(string argument)
    {
        if (argument.Length > 32 || argument.Any(char.IsControl)) throw new ArgumentException(Usage);
        return argument.Trim().ToLowerInvariant() switch
        {
            "" or "status" => null,
            "queue" => BusyInputMode.Queue,
            "steer" => BusyInputMode.Steer,
            "interrupt" => BusyInputMode.Interrupt,
            "default" => BusyInputMode.Default,
            _ => throw new ArgumentException(Usage)
        };
    }

    public static string Describe(BusyInputMode mode) => mode switch
    {
        BusyInputMode.Queue => "Queue a new turn after this one",
        BusyInputMode.Steer => "Steer the current turn",
        BusyInputMode.Interrupt => "Interrupt this turn and keep the draft for review",
        _ => "Default controls only"
    };

    public void Select(BusyInputMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentException(Usage);
        lock (_gate)
        {
            using var lease = _profile.LockSettings();
            var saved = Read();
            if (_current is { } previous && saved != previous)
                throw new InvalidOperationException("Another client changed /busy. Reopen this profile before choosing a mode.");
            Profile.WriteAtomic(_path, "\"" + mode.ToString().ToLowerInvariant() + "\"");
            _current = mode;
        }
    }

    private BusyInputMode Read()
    {
        try
        {
            using var file = ProfileFileLock.Open(_path, create: false, exclusive: false);
            var length = RandomAccess.GetLength(file.Handle);
            Span<byte> data = stackalloc byte[16];
            if (length is > 0 and <= 16 && RandomAccess.Read(file.Handle, data, 0) == length)
            {
                var value = data[..(int)length];
                if (value.SequenceEqual("\"queue\""u8)) return BusyInputMode.Queue;
                if (value.SequenceEqual("\"steer\""u8)) return BusyInputMode.Steer;
                if (value.SequenceEqual("\"interrupt\""u8)) return BusyInputMode.Interrupt;
                if (value.SequenceEqual("\"default\""u8)) return BusyInputMode.Default;
            }
        }
        catch (IOException) when (!File.Exists(_path) && new FileInfo(_path).LinkTarget == null)
        {
            return BusyInputMode.Default;
        }
        throw new InvalidDataException("This profile's busy input setting is invalid. No automatic action is enabled.");
    }

    public static bool Plain(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || trimmed[0] is '/' or '!' || text.Length > 262144 ||
            text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator))
            return false;
        return !LiveReplyShare.ContainsInvitation(text) && !WorkspaceReferences.HasReferences(text) &&
            !AttachedContext.IsExpanded(text) && !StandingGoalPrompt.IsAutomatic(text);
    }
}

/// <summary>Captures the physical turn and the approval window in which typing began.</summary>
public sealed class BusyInputTurn(TurnSteering steering, BusyInputMode mode)
{
    private readonly Lock _gate = new();
    private int _questions;
    private long _revision;
    public BusyInputMode Mode { get; } = mode;
    public TurnSteering Steering { get; } = steering;

    public sealed class Review
    {
        internal Review(BusyInputTurn turn, long revision) => (Turn, Revision) = (turn, revision);
        internal BusyInputTurn Turn { get; }
        internal long Revision { get; }
    }

    public Review? Begin()
    {
        lock (_gate) return _questions == 0 && Steering.AcceptsBusyInput && Mode != BusyInputMode.Default
            ? new(this, _revision) : null;
    }

    public async Task<T> PromptAsync<T>(Func<Task<T>> prompt)
    {
        lock (_gate) { _revision++; _questions++; }
        try { return await prompt().ConfigureAwait(false); }
        finally { lock (_gate) _questions--; }
    }

    public bool TryAdmit(Review? review, Action admit)
    {
        lock (_gate)
        {
            if (review?.Turn != this || review.Revision != _revision || _questions != 0 ||
                Mode == BusyInputMode.Default || !Steering.AcceptsBusyInput) return false;
            _revision++;
            admit();
            return true;
        }
    }
}
