using System.Text;

namespace Hermes.Code;

internal sealed class OutputCapture(int limit)
{
    // Keep an extra scanning margin on each side so masking can see tokens split by a truncation boundary.
    private const int Margin = 8192;
    private readonly byte[] _head = new byte[limit * 2 / 5 + Margin];
    private readonly byte[] _tail = new byte[limit - limit * 2 / 5 + Margin];
    private int _next;

    internal long Total { get; private set; }
    internal long Captured => Math.Min(Total, limit);
    internal bool Truncated => Total > limit;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        if (Total < _head.Length)
        {
            var count = Math.Min(bytes.Length, _head.Length - (int)Total);
            bytes[..count].CopyTo(_head.AsSpan((int)Total));
        }
        Total += bytes.Length;
        if (bytes.Length >= _tail.Length)
        {
            bytes[^_tail.Length..].CopyTo(_tail);
            _next = 0;
            return;
        }
        var first = Math.Min(_tail.Length - _next, bytes.Length);
        bytes[..first].CopyTo(_tail.AsSpan(_next));
        bytes[first..].CopyTo(_tail);
        _next = (_next + bytes.Length) % _tail.Length;
    }

    internal async Task DrainAsync(Stream source, CancellationToken token)
    {
        await Task.Yield();
        var chunk = new byte[8192];
        while (await source.ReadAsync(chunk, token).ConfigureAwait(false) is var length && length > 0)
            Append(chunk.AsSpan(0, length));
    }

    internal string Text(CodeRpc rpc)
    {
        var prefix = _head.AsSpan(0, (int)Math.Min(Total, _head.Length));
        var lastCount = (int)Math.Min(Total - prefix.Length, _tail.Length);
        var suffix = new byte[lastCount];
        var start = (_next - lastCount + _tail.Length) % _tail.Length;
        var first = Math.Min(_tail.Length - start, lastCount);
        _tail.AsSpan(start, first).CopyTo(suffix);
        _tail.AsSpan(0, lastCount - first).CopyTo(suffix.AsSpan(first));

        byte[] head, tail;
        if (prefix.Length + suffix.Length == Total)
        {
            var text = rpc.Clean(Encoding.UTF8.GetString([.. prefix, .. suffix]));
            if (Encoding.UTF8.GetByteCount(text) <= limit) return text;
            head = tail = Encoding.UTF8.GetBytes(text);
        }
        else
        {
            head = Encoding.UTF8.GetBytes(rpc.Clean(Encoding.UTF8.GetString(prefix)));
            tail = Encoding.UTF8.GetBytes(rpc.Clean(Encoding.UTF8.GetString(suffix)));
        }
        var end = Math.Min(head.Length, limit * 2 / 5);
        while (end > 0 && end < head.Length && (head[end] & 0xC0) == 0x80) end--;
        var begin = Math.Max(0, tail.Length - (limit - limit * 2 / 5));
        while (begin < tail.Length && (tail[begin] & 0xC0) == 0x80) begin++;
        return Encoding.UTF8.GetString(head.AsSpan(0, end)) + "\n[... output truncated ...]\n" +
            Encoding.UTF8.GetString(tail.AsSpan(begin));
    }
}
