using System.Text;
using System.Text.Json;

namespace Hermes.Code;

/// <summary>Minimal in-memory Python adapter. The user source is sent through stdin after approval.</summary>
internal static class PythonBridge
{
    internal static string Bootstrap(IEnumerable<string> names)
    {
        var methods = names.Select(name =>
            $"def {name}({CodeRpc.Signatures[name]}):\n    return _request('{name}', locals())\n");
        return Source.Replace("__METHODS__", string.Join("\n", methods), StringComparison.Ordinal);
    }

    private const string Source = """
        import io, json, shlex, sys, threading, time, types
        _input, _output = sys.stdin, sys.stderr
        sys.stdin = sys.__stdin__ = io.StringIO()
        _setup = json.loads(_input.buffer.readline())
        _marker = _setup['marker'].encode('ascii')
        _lock = threading.Lock()

        def _request(name, args):
            fields = {k:v for k,v in args.items() if v is not None}
            data = json.dumps({'tool':name, 'args':fields}, allow_nan=False, separators=(',', ':')).encode('ascii')
            if len(data) > _setup['max_request']:
                raise ValueError('Reduce the size of the callback arguments.')
            with _lock:
                pending = memoryview(_marker + data + b'\n')
                while pending:
                    written = _output.buffer.write(pending)
                    if not written:
                        raise RuntimeError('The callback channel closed.')
                    pending = pending[written:]
                _output.buffer.flush()
                line = _input.buffer.readline(_setup['max_reply'] + 2)
                if not line.endswith(b'\n'):
                    raise RuntimeError('Missing callback response.')
                return json.loads(line)

        def json_parse(text):
            if isinstance(text, str) and text.startswith('\ufeff'):
                text = text[1:]
            return json.loads(text, strict=False)

        def shell_quote(value):
            return shlex.quote(value)

        def retry(fn, max_attempts=3, delay=2):
            for attempt in range(max_attempts):
                try:
                    return fn()
                except Exception:
                    if attempt + 1 == max_attempts:
                        raise
                    time.sleep(delay * 2 ** attempt)

        __METHODS__
        _module = types.ModuleType('hermes_tools')
        _module.__all__ = _setup['callbacks'] + ['json_parse', 'shell_quote', 'retry']
        for _name in _module.__all__:
            setattr(_module, _name, globals()[_name])
        sys.modules['hermes_tools'] = _module
        _main = types.ModuleType('__main__')
        _main.__file__ = '<execute_code>'
        sys.modules['__main__'] = _main
        sys.argv = ['<execute_code>']
        exec(compile(_setup['code'], '<execute_code>', 'exec'), _main.__dict__)
        """;

    // The marker separates ordinary stderr (including native writes) from RPC frames. The pipes belong
    // to this child only. Tool permissions and limits are enforced by the host, never by the marker.
    internal static async Task CommunicateAsync(Stream input, Stream errors, string code, CodeRpc rpc, OutputCapture stderr,
        CancellationToken token)
    {
        await Task.Yield();
        var marker = "\u001e" + Guid.NewGuid().ToString("N") + ":";
        var setup = JsonSerializer.SerializeToUtf8Bytes(new
        {
            code, marker, callbacks = rpc.Enabled, max_request = CodeRpc.MaxRequestBytes, max_reply = CodeRpc.MaxReplyBytes
        });
        await SendAsync(input, setup, token).ConfigureAwait(false);
        var prefix = Encoding.ASCII.GetBytes(marker);
        var chunk = new byte[8192];
        var frame = new byte[CodeRpc.MaxRequestBytes];
        var matched = 0;
        var length = 0;
        while (await errors.ReadAsync(chunk, token).ConfigureAwait(false) is var count && count != 0)
        {
            var position = 0;
            while (position < count)
            {
                if (matched == 0)
                {
                    var next = Array.IndexOf(chunk, prefix[0], position, count - position);
                    var end = next < 0 ? count : next;
                    stderr.Append(chunk.AsSpan(position, end - position));
                    if (next < 0) break;
                    position = next;
                }
                if (matched < prefix.Length)
                {
                    if (chunk[position] == prefix[matched])
                    {
                        matched++;
                        position++;
                    }
                    else
                    {
                        stderr.Append(prefix.AsSpan(0, matched));
                        matched = 0;
                    }
                    continue;
                }

                var newline = Array.IndexOf(chunk, (byte)'\n', position, count - position);
                var take = (newline < 0 ? count : newline) - position;
                if (take > frame.Length - length)
                    throw new CodeFailure("A Python callback exceeded the request limit.");
                chunk.AsSpan(position, take).CopyTo(frame.AsSpan(length));
                length += take;
                if (newline < 0) break;
                var reply = await rpc.HandleAsync(frame.AsMemory(0, length), token).ConfigureAwait(false);
                await SendAsync(input, reply, token).ConfigureAwait(false);
                matched = length = 0;
                position = newline + 1;
            }
        }
        if (matched == prefix.Length) throw new CodeFailure("The Python callback was interrupted.");
        stderr.Append(prefix.AsSpan(0, matched));
    }

    private static async Task SendAsync(Stream input, byte[] payload, CancellationToken token)
    {
        await input.WriteAsync(payload, token).ConfigureAwait(false);
        await input.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
        await input.FlushAsync(token).ConfigureAwait(false);
    }
}
