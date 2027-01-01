using System.Text;
using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Application;

/// <summary>Coalesce only the current assistant segment. Formatting and transport run off the writer path.</summary>
internal sealed class LiveReplyPublication : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock _gate = new();
    private readonly StringBuilder _segment = new();
    private readonly LiveReplyShare _share;
    private readonly string[] _masks;
    private long _sequence;
    private bool _changed;
    private bool _overflow;

    internal LiveReplyPublication(LiveReplyShare share, string[] masks, long baseSequence)
    {
        _share = share;
        _masks = [.. masks, share.Invitation[LiveReplyShare.InvitationPrefix.Length..]];
        Reset(baseSequence);
        if (!share.Closed) _ = Task.Run(RefreshAsync);
    }

    internal Action<string> Observe(Action<string> direct) => text =>
    {
        if (!_share.Closed && text.Length != 0)
        {
            lock (_gate)
            {
                if (!_overflow && !_share.Closed)
                {
                    if (text.Length > LivePipe.MaxTextBytes - _segment.Length)
                        Overflow();
                    else
                    {
                        _segment.Append(text);
                        _changed = true;
                    }
                }
            }
        }
        direct(text);
    };

    // The durable append occurs first. Never concatenate across a tool call, receipt or steer.
    internal void Reset(long baseSequence)
    {
        lock (_gate)
        {
            _sequence = baseSequence;
            _segment.Clear();
            _changed = _overflow = false;
            _share.Pipe.Publish(baseSequence, "");
        }
    }

    private void Overflow()
    {
        _segment.Clear();
        _overflow = true;
        _changed = false;
        _share.Pipe.Publish(_sequence, "");
    }

    private async Task RefreshAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(75));
            while (!_share.Closed && await timer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                string sample;
                long anchor;
                lock (_gate)
                {
                    if (!_changed || _share.Closed || char.IsHighSurrogate(_segment[^1])) continue;
                    anchor = _sequence;
                    sample = _segment.ToString();
                    _changed = false;
                }
                bool overflow = Utf8.GetByteCount(sample) > LivePipe.MaxTextBytes;
                string visible = overflow ? "" : Preview(sample, _masks);
                lock (_gate)
                {
                    if (anchor != _sequence || _share.Closed || _overflow) continue;
                    if (overflow) Overflow();
                    else _share.Pipe.Publish(anchor, visible);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed frame or a failed viewer must have no effect on a generation.
            _share.Dispose();
        }
    }

    internal static string Preview(string sample, IReadOnlyList<string> masks)
    {
        if (sample.Any(c => FileAccessPolicy.UnsafeControl(c) && c is not ('\n' or '\t'))) return "";
        string text = InlineReasoning.ForTranscript(sample, CancellationToken.None);
        // Keep a possible split tag out of even a transient replacement.
        int lastTag = text.LastIndexOf('<');
        if (lastTag >= 0 && !text.AsSpan(lastTag).Contains('>')) text = text[..lastTag];
        int invitation = text.IndexOf(LiveReplyShare.InvitationPrefix, StringComparison.OrdinalIgnoreCase);
        if (invitation >= 0) text = text[..invitation];
        // Probe through an unfinished credential, URL authority or quoted assignment.
        // Only a prefix unaffected by further input is fit to display.
        const string probe = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA@\"'";
        var extended = SecretRedactor.Redact(text + probe, masks);
        text = SecretRedactor.Redact(text, masks);
        // Withhold a trailing fragment of a known value until its next character disambiguates it.
        int end = text.AsSpan().CommonPrefixLength(extended.AsSpan());
        foreach (var mask in masks)
        {
            if (mask.Length < 2) continue;
            for (int i = Math.Max(0, text.Length - mask.Length + 1); i < end && i < text.Length - 1; i++)
            {
                if (text[i] != mask[0] || !mask.AsSpan().StartsWith(text.AsSpan(i), StringComparison.Ordinal)) continue;
                end = i;
                break;
            }
        }
        return text[..end];
    }

    public void Dispose()
    {
        _share.Dispose();
        lock (_gate) _segment.Clear();
    }
}
