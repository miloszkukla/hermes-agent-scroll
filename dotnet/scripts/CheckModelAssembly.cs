#!/usr/bin/env dotnet
#:property PublishAot=false
#:property EnableDefaultRunWorkingDirectory=false
#:project ../src/Hermes.Application/Hermes.Application.csproj
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Hermes.Application;
using Hermes.Core;
using Hermes.LocalModels;

const string usage = "dotnet run --file scripts/CheckModelAssembly.cs -c Release -- --server /path/to/llama-server --split /path/to/llama-gguf-split";
if (args is ["--help"])
{
    Console.WriteLine(usage);
    Console.WriteLine("Runs both supplied executables on synthetic fixtures. Only use tools and libraries you trust.");
    return;
}
if (args is not ["--server", var server, "--split", var split])
{
    Console.Error.WriteLine(usage);
    Environment.ExitCode = 2;
    return;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; timeout.Cancel(); };
var token = timeout.Token;
try
{
    if (!OperatingSystem.IsLinux() || !LocalServerSupport.IsSupported)
        throw new PlatformNotSupportedException(LocalServerSupport.Detail);
    using var engine = OpenTool(server, "llama-server");
    using var splitter = OpenTool(split, "llama-gguf-split");
    string engineHash = Convert.ToHexStringLower(SHA256.HashData(engine));
    var fixture = new TinyModel();
    var root = Directory.CreateTempSubdirectory("hermes-assembly-check-");
    try
    {
        string source = Path.Join(root.FullName, "tiny.gguf");
        fixture.Write(source);
        Check(Hash(source) == TinyModel.Digest, "Synthetic fixture differs from the original tiny model.");
        fixture.Compare(source);
        await CheckCopyAsync(new Profile(root.FullName, "single"), [source], fixture, server, engineHash, token);
        foreach (bool empty in new[] { false, true })
        {
            string mode = empty ? "metadata-first" : "normal";
            string directory = root.CreateSubdirectory(mode).FullName;
            await SplitAsync(splitter, directory, source, empty, token);
            int count = empty ? 5 : 4;
            string[] parts = Enumerable.Range(1, count).Select(i =>
                Path.Join(directory, FormattableString.Invariant($"tiny-{i:D5}-of-{count:D5}.gguf"))).ToArray();
            for (int i = 0; i < count; i++) fixture.Compare(parts[i], i, empty);
            await CheckCopyAsync(new Profile(root.FullName, mode), parts, fixture, server, engineHash, token);
            Check(Hash(source) == TinyModel.Digest, "Splitter changed the original file.");
        }
    }
    finally { root.Delete(recursive: true); }
}
catch (Exception error)
{
    Console.Error.WriteLine(token.IsCancellationRequested ? "Assembly check timed out or cancelled." : error.Message);
    Environment.ExitCode = 1;
}

static void Check(bool success, string reason)
{
    if (!success) throw new InvalidDataException(reason);
}

static string Hash(string path)
{
    using var source = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(source));
}

static async Task<T> ReviewedAsync<T>(string tool, Action<string> validate, Func<ApprovalHandler, Task<T?>> run,
    Action declined) where T : class
{
    async Task<T?> Attempt(bool allow)
    {
        int calls = 0;
        var result = await run((request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            Check(Interlocked.Increment(ref calls) == 1 && request.ToolName == tool, $"Unexpected approval while checking {tool}.");
            validate(request.Details);
            return Task.FromResult(allow);
        });
        Check(calls == 1, $"Missing {tool} approval.");
        return result;
    }

    Check(await Attempt(false) == null, $"Declining {tool} did not stop the operation.");
    declined();
    return await Attempt(true) ?? throw new InvalidDataException($"Approved {tool} returned no result.");
}

static async Task CheckCopyAsync(Profile profile, string[] paths, TinyModel fixture, string server, string engineHash,
    CancellationToken token)
{
    using var host = new AgentHost(profile, _ => throw new InvalidOperationException("Unexpected external provider."));
    var settings = host.Settings;
    var parts = paths.Select(path => (Path: path, Length: new FileInfo(path).Length, Digest: Hash(path))).ToArray();
    bool split = parts.Length > 1;
    var target = Path.Join(profile.Home, "models", $"model-{TinyModel.Digest}-115744.gguf");
    var copy = await ReviewedAsync<StagedModel>(split ? "merge_model" : "local_stage", details =>
    {
        Check(details.Contains(target) && details.Contains("SHA-256   " + TinyModel.Digest), "Unexpected destination or digest.");
        int position = 0;
        foreach (var part in parts)
        {
            int index = details.IndexOf(part.Path, position, StringComparison.Ordinal);
            Check(index >= 0, "Missing or out-of-order source path in staging review.");
            if (!split) continue;
            var size = part.Length.ToString("N0", CultureInfo.InvariantCulture);
            position = details.IndexOf($"Size   {size} bytes\nSHA-256   {part.Digest}", index, StringComparison.Ordinal);
            Check(position > index, "Missing shard size or hash in assembly review.");
        }
    }, approve => split ? host.MergeModelAsync(paths[0], approve, token: token) :
        host.StageModelAsync(paths[0], approve, token: token),
        () => Check(!File.Exists(target) && host.Store.List().Count == 0, "Declining staging created output."));

    Check(copy.ModelPath == target && copy.FileBytes == 115744 && Hash(target) == TinyModel.Digest,
        "Staged bytes differ from the original tiny model.");
    fixture.Compare(target);
    foreach (var part in parts) Check(Hash(part.Path) == part.Digest, "An original source changed.");
    var verified = await host.VerifyStagedModelAsync(target, token: token);
    Check(verified.Copy == copy && verified.Sha256 == TinyModel.Digest, "Verification returned a different copy.");
    Check((await host.ListStagedModelsAsync(token)).Single() == copy && host.Store.List().Count == 0,
        "Preparing the local file created a chat or changed the model list.");
    Console.WriteLine($"{profile.Name} · {paths.Length} source file(s) · 23 metadata fields and 12 tensors verified");
    if (split)
    {
        var chat = await ReviewedAsync<LocalModelSession>("local_model", details =>
        {
            Check(details.Contains(target) && details.Contains(server) && details.Contains(engineHash, StringComparison.OrdinalIgnoreCase) &&
                details.Contains("Verified model SHA-256   " + TinyModel.Digest),
                "Launch review did not match the selected executable and assembled model.");
        }, approve => host.StartLocalModelAsync(target, server, approve, contextLength: 4096, outputTokens: 32, token: token),
            () => Check(host.Store.List().Count == 0, "Declining launch created a chat."));
        await using (chat)
        {
            Check(chat.IsRunning && chat.Model == copy.Model, "Unexpected local server identity.");
            var answer = await chat.SendAsync("Return the test reply.", token: token);
            Check(!answer.IsError && answer.Role == "assistant" && answer.Content == "OK", "Expected the synthetic answer OK.");
            Check(host.Store.List().Single().Id == chat.SessionId &&
                host.Store.Messages(chat.SessionId).Last() is { Role: "assistant", Content: "OK" },
                "The local chat did not record the synthetic answer.");
        }
        Check(!chat.IsRunning && chat.Completion.IsCompletedSuccessfully, "The local server did not stop.");
        Console.WriteLine($"{profile.Name} · separate launch declined, then approved · answer OK · stopped");

        // Change just the low byte of a zero-valued tensor in this disposable copy.
        // Its size, valid header and filename remain unchanged.
        using (var altered = File.Open(target, FileMode.Open, FileAccess.Write))
        {
            altered.Position = altered.Length - sizeof(float);
            altered.WriteByte(1);
        }
        await ExpectMismatchAsync(() => host.VerifyStagedModelAsync(target, token: token));
        await ExpectMismatchAsync(() => host.StartLocalModelAsync(target, server,
            (_, _) => throw new InvalidOperationException("Changed weights reached launch approval."), token: token));
        Check(host.Store.List().Count == 1, "Changed weights created a chat.");
        Console.WriteLine($"{profile.Name} · changed tensor refused before launch review");
    }
    Check(host.Settings == settings, "The default provider configuration changed.");
}

static async Task ExpectMismatchAsync(Func<Task> action)
{
    try { await action(); }
    catch (InvalidDataException ex) when (ex.Message.Contains("SHA-256")) { return; }
    throw new InvalidOperationException("A modified staged model passed integrity verification.");
}

static FileStream OpenTool(string path, string name)
{
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
    var file = new FileInfo(path);
    Check(Path.IsPathFullyQualified(path) && file.FullName == path && file.Name == name &&
        !path.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format) &&
        file.LinkTarget == null && file.Exists && file.Length is >= 64 and <= 1L << 30,
        $"Supply the absolute path of a regular {name} executable.");
    for (var dir = file.Directory; dir != null; dir = dir.Parent)
        Check(dir.LinkTarget == null, "Tool paths must not traverse symbolic links.");
    var stream = file.OpenRead();
    try
    {
        var mode = File.GetUnixFileMode(stream.SafeFileHandle);
        Span<byte> header = stackalloc byte[4];
        Check((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0 &&
            (mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0 &&
            RandomAccess.Read(stream.SafeFileHandle, header, 0) == 4 && header.SequenceEqual("\u007fELF"u8),
            $"Select a native {name} without set-ID or group/public write permissions.");
        return stream;
    }
    catch { stream.Dispose(); throw; }
}

static async Task SplitAsync(FileStream executable, string directory, string model, bool empty, CancellationToken token)
{
    // Run the descriptor we checked. The arguments contain generated paths only.
    string file = $"/proc/{Environment.ProcessId}/fd/{executable.SafeFileHandle.DangerousGetHandle()}";
    var options = new ProcessStartInfo(file)
    {
        WorkingDirectory = directory, UseShellExecute = false, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        ArgumentList = { "--split", "--split-max-tensors", "3" }
    };
    if (empty) options.ArgumentList.Add("--no-tensor-first-split");
    options.ArgumentList.Add(model);
    options.ArgumentList.Add(Path.Join(directory, "tiny"));
    options.Environment.Clear();
    options.Environment["HOME"] = options.Environment["TMPDIR"] = options.Environment["XDG_CACHE_HOME"] = directory;
    options.Environment["LANG"] = "C.UTF-8";
    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
    limit.CancelAfter(TimeSpan.FromSeconds(30));
    token.ThrowIfCancellationRequested();
    using var process = Process.Start(options) ?? throw new InvalidOperationException("The splitter did not start.");
    try
    {
        process.StandardInput.Close();
        await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, limit.Token),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token), process.WaitForExitAsync(limit.Token))
            .WaitAsync(limit.Token);
        Check(process.ExitCode == 0, $"llama-gguf-split exited with code {process.ExitCode}.");
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        throw new TimeoutException("The selected GGUF splitter took more than 30 seconds.");
    }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}

// This is an independent, deliberately small fixture, not a second general-purpose GGUF reader.
// Its expected digest comes from the original deterministic fixture generated with Python's struct.
sealed class TinyModel
{
    public const string Digest = "b2d2a473fe6422e8c1a54ceb74eb13abbfb976ac0f9f6e03a556a5e786059afa";
    const int Width = 32, Feed = 64, Vocab = 261, Ok = 260;
    readonly Dictionary<string, byte[]> _fields = [];
    readonly List<Tensor> _tensors = [];
    sealed record Tensor(string Name, int Columns, int Rows, float[] Values);

    static void String(BinaryWriter output, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        output.Write((long)bytes.Length);
        output.Write(bytes);
    }

    static byte[] Field(int type, Action<BinaryWriter> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(type);
        write(writer);
        return buffer.ToArray();
    }

    public TinyModel()
    {
        void Text(string key, string value) => _fields.Add(key, Field(8, w => String(w, value)));
        void Number(string key, int value) => _fields.Add(key, Field(4, w => w.Write(value)));
        void ArrayField(string key, int type, Action<BinaryWriter, int> item) =>
            _fields.Add("tokenizer.ggml." + key, Field(9, w =>
            {
                w.Write(type);
                w.Write((long)Vocab);
                for (int i = 0; i < Vocab; i++) item(w, i);
            }));
        Text("general.architecture", "llama");
        Text("general.name", "Synthetic Tiny Hermes");
        Number("general.file_type", 0);
        Number("general.alignment", 32);
        Number("llama.context_length", 32768);
        Number("llama.embedding_length", Width);
        Number("llama.block_count", 1);
        Number("llama.feed_forward_length", Feed);
        Number("llama.attention.head_count", 1);
        Number("llama.attention.head_count_kv", 1);
        Number("llama.rope.dimension_count", Width);
        _fields.Add("llama.attention.layer_norm_rms_epsilon", Field(6, w => w.Write(1e-5f)));
        _fields.Add("llama.rope.freq_base", Field(6, w => w.Write(10000f)));
        Text("tokenizer.ggml.model", "llama");
        ArrayField("tokens", 8, (w, id) => String(w, id switch
        {
            0 => "<unk>", 1 => "<s>", 2 => "</s>", 259 => "▁", Ok => "OK", _ => $"<0x{id - 3:X2}>"
        }));
        ArrayField("scores", 6, (w, _) => w.Write(0f));
        ArrayField("token_type", 5, (w, id) => w.Write(id switch { 0 => 2, 1 or 2 => 3, >= 259 => 1, _ => 6 }));
        Number("tokenizer.ggml.bos_token_id", 1);
        Number("tokenizer.ggml.eos_token_id", 2);
        Number("tokenizer.ggml.unknown_token_id", 0);
        _fields.Add("tokenizer.ggml.add_bos_token", Field(7, w => w.Write(true)));
        _fields.Add("tokenizer.ggml.add_eos_token", Field(7, w => w.Write(false)));
        Text("tokenizer.chat_template", """
            {% for m in messages %}{{ m['role'] + ': ' + m['content'] + '\n' }}{% endfor %}{% if add_generation_prompt %}{{ 'assistant: ' }}{% endif %}
            """);

        float[] Add(string name, int rows = 1, int columns = Width)
        {
            var values = new float[columns * rows];
            if (rows == 1) Array.Fill(values, 1f);
            _tensors.Add(new(name + ".weight", columns, rows, values));
            return values;
        }
        // Zero attention and feed-forward weights leave the residual unchanged.
        // Ordinary tokens project to OK, and OK projects to the end token.
        var embedding = Add("token_embd", Vocab);
        Add("output_norm");
        var output = Add("output", Vocab);
        for (int i = 0; i < Vocab; i++) embedding[i * Width + (i == Ok ? 1 : 0)] = 1;
        output[Ok * Width] = output[2 * Width + 1] = 8;
        Add("blk.0.attn_norm");
        foreach (var name in new[] { "q", "k", "v", "output" }) Add("blk.0.attn_" + name, Width);
        Add("blk.0.ffn_norm");
        Add("blk.0.ffn_gate", Feed);
        Add("blk.0.ffn_up", Feed);
        Add("blk.0.ffn_down", Width, Feed);
    }

    public void Write(string path)
    {
        using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write);
        using var output = new BinaryWriter(stream);
        output.Write("GGUF"u8);
        output.Write(3);
        output.Write((long)_tensors.Count);
        output.Write((long)_fields.Count);
        foreach (var (key, bytes) in _fields)
        {
            String(output, key);
            output.Write(bytes);
        }
        long offset = 0;
        foreach (var tensor in _tensors)
        {
            String(output, tensor.Name);
            output.Write(tensor.Rows == 1 ? 1 : 2);
            output.Write((long)tensor.Columns);
            if (tensor.Rows > 1) output.Write((long)tensor.Rows);
            output.Write(0);
            output.Write(offset);
            offset += sizeof(float) * tensor.Values.Length;
        }
        while (stream.Position % 32 != 0) output.Write((byte)0);
        foreach (var tensor in _tensors)
            foreach (float value in tensor.Values) output.Write(value);
    }

    public void Compare(string path, int? part = null, bool empty = false)
    {
        var fields = part is null or 0 ? new Dictionary<string, byte[]>(_fields) : [];
        var tensors = _tensors.AsEnumerable();
        if (part is { } index)
        {
            fields.Add("split.no", Field(2, w => w.Write((ushort)index)));
            fields.Add("split.count", Field(2, w => w.Write((ushort)(empty ? 5 : 4))));
            fields.Add("split.tensors.count", Field(5, w => w.Write(12)));
            tensors = empty && index == 0 ? [] : tensors.Skip((index - (empty ? 1 : 0)) * 3).Take(3);
        }

        static void Expect(bool match, string field)
        {
            if (!match) throw new InvalidDataException($"The generated fixture differs in {field}.");
        }
        var file = new FileInfo(path);
        Expect(file.Length is >= 24 and <= 131072 && file.LinkTarget == null, "file size or type");
        using var input = new BinaryReader(file.OpenRead());
        string Name()
        {
            long length = input.ReadInt64();
            Expect(length is > 0 and <= 128, "name length");
            return Encoding.UTF8.GetString(input.ReadBytes((int)length));
        }

        Expect(input.ReadUInt32() == 0x46554747 && input.ReadUInt32() == 3, "GGUF version");
        Expect(input.ReadInt64() == tensors.Count() && input.ReadInt64() == fields.Count, "header counts");
        while (fields.Count > 0)
        {
            Expect(fields.Remove(Name(), out var expected), "metadata key");
            Expect(input.ReadBytes(expected!.Length).AsSpan().SequenceEqual(expected), "typed metadata bytes");
        }
        long offset = 0;
        foreach (var tensor in tensors)
        {
            Expect(Name() == tensor.Name && input.ReadInt32() == (tensor.Rows == 1 ? 1 : 2) &&
                input.ReadInt64() == tensor.Columns && (tensor.Rows == 1 || input.ReadInt64() == tensor.Rows) &&
                input.ReadUInt32() == 0 && input.ReadInt64() == offset, tensor.Name + " layout");
            offset += sizeof(float) * tensor.Values.Length;
        }
        while (input.BaseStream.Position % 32 != 0) Expect(input.ReadByte() == 0, "alignment padding");
        foreach (var tensor in tensors)
            foreach (float value in tensor.Values)
                Expect(input.ReadInt32() == BitConverter.SingleToInt32Bits(value), tensor.Name);
        Expect(input.BaseStream.Position == input.BaseStream.Length, "trailing bytes");
    }
}
