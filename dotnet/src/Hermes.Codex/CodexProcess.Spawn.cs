using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Hermes.Codex;

internal sealed partial class CodexProcess
{
    private static string[] Arguments(bool allowNetwork)
    {
        List<string> args = [Bubblewrap, "--unshare-all", "--unshare-user", "--disable-userns", "--assert-userns-disabled"];
        if (allowNetwork) args.Add("--share-net");
        args.AddRange([
            "--die-with-parent", "--new-session", "--hostname", "hermes", "--clearenv",
            "--setenv", "HOME", "/home/hermes",
            "--setenv", "CODEX_HOME", "/data",
            "--setenv", "TMPDIR", "/tmp",
            "--setenv", "PATH", "/usr/bin",
            "--setenv", "LANG", "C.UTF-8",
            "--tmpfs", "/home", "--dir", "/home/hermes", "--tmpfs", "/work", "--tmpfs", "/tmp",
            "--dev", "/dev", "--proc", "/proc",
            "--perms", "0500", "--ro-bind-data", "3", "/usr/bin/codex",
            "--bind-fd", "4", "/data", "--sync-fd", "5", "--json-status-fd", "6"
        ]);
        foreach (string folder in State.Temporary)
            args.AddRange(["--perms", "0700", "--tmpfs", "/data/" + folder]);
        if (allowNetwork)
            args.AddRange([
                "--perms", "0400", "--ro-bind-data", "7", "/etc/resolv.conf",
                "--perms", "0400", "--ro-bind-data", "8", "/etc/ssl/certs/ca-certificates.crt",
                "--setenv", "SSL_CERT_FILE", "/etc/ssl/certs/ca-certificates.crt"
            ]);
        args.AddRange([
            "--chdir", "/work", "/usr/bin/codex", "app-server",
            "--forced-login-method", "chatgpt", "--listen", "stdio://",
            "-c", "cli_auth_credentials_store=\"file\"", "-c", "web_search=\"disabled\"",
            "-c", "approval_policy=\"never\"", "-c", "sandbox_mode=\"read-only\"",
            "-c", "model_provider=\"openai\"", "-c", "analytics.enabled=false",
            "-c", "feedback.enabled=false", "-c", "check_for_update_on_startup=false",
            "-c", "project_doc_max_bytes=0"
        ]);
        foreach (var feature in new[] { "shell_tool", "unified_exec", "shell_snapshot", "apps", "plugins",
            "multi_agent", "hooks", "external_agent_memory_import", "skill_mcp_dependency_install", "code_mode", "memories" })
            args.AddRange(["--disable", feature]);
        return args.ToArray();
    }

    private static IOException StartFailed() =>
        new("The isolated Codex app-server could not start. Check the trusted static executable, Linux namespaces and system bubblewrap.");

    // Passing open handles via /proc/<parent>/fd is not reliable across user
    // namespaces. Clearing CLOEXEC in this process would leak them into siblings.
    private static int Spawn(string[] arguments, IReadOnlyList<SafeHandle> descriptors)
    {
        var argv = new IntPtr[arguments.Length + 1];
        var copies = new List<SafeFileHandle>();
        // glibc's opaque file action storage, on supported 64-bit Linux targets.
        var actions = Marshal.AllocHGlobal(256);
        bool initialized = false;
        try
        {
            for (int i = 0; i < arguments.Length; i++)
                argv[i] = Marshal.StringToCoTaskMemUTF8(arguments[i]);
            if (Linux.Initialize(actions) != 0) throw StartFailed();
            initialized = true;
            if (Linux.ChangeDirectory(actions, "/") != 0) throw StartFailed();
            for (int i = 0; i < descriptors.Count; i++)
            {
                const int duplicateCloseOnExec = 1030;
                var copy = Linux.Descriptor(Linux.Fcntl(Linux.Number(descriptors[i]), duplicateCloseOnExec, 32));
                copies.Add(copy);
                if (Linux.Duplicate(actions, Linux.Number(copy), i) != 0) throw StartFailed();
            }
            if (Linux.CloseFrom(actions, descriptors.Count) != 0 ||
                Linux.Spawn(out int pid, Bubblewrap, actions, IntPtr.Zero, argv, [IntPtr.Zero]) != 0)
                throw StartFailed();
            return pid;
        }
        finally
        {
            GC.KeepAlive(descriptors);
            foreach (var copy in copies) copy.Dispose();
            if (initialized) Linux.Destroy(actions);
            Marshal.FreeHGlobal(actions);
            foreach (var arg in argv) if (arg != IntPtr.Zero) Marshal.FreeCoTaskMem(arg);
        }
    }

    private Task StartAsync(FileStream image, bool allowNetwork, CancellationToken token)
    {
        // Linux parent-death notification follows the spawning thread. Keep it
        // alive through waitpid, independent of pool retirement and UI lifetimes.
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _watcher = Task.Factory.StartNew(() =>
        {
            int pid;
            try { pid = Launch(image, allowNetwork, token); }
            catch (Exception ex)
            {
                Release();
                started.TrySetException(ex);
                return;
            }
            started.TrySetResult();
            Watch(pid);
        }, CancellationToken.None, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        return started.Task;
    }

    private int Launch(FileStream image, bool allowNetwork, CancellationToken token)
    {
        using var errors = Linux.Open(Linux.CurrentDirectory, "/dev/null", Linux.WriteOnly);
        using var resolver = allowNetwork ? Resolver() : null;
        using var certificates = allowNetwork ? Authorities() : null;
        RequireSandbox();
        _image.Check();
        _state.Prepare();
        // The extra state descriptor keeps its flock in the sandbox supervisor until
        // the isolated PID namespace exits. Never pass the profile or marker handle.
        List<SafeHandle> handles =
        [
            _input.ClientSafePipeHandle, _output.ClientSafePipeHandle, errors, image.SafeFileHandle,
            _state.Handle, _state.Handle, _status.ClientSafePipeHandle
        ];
        if (allowNetwork)
        {
            handles.Add(resolver!.SafeFileHandle);
            handles.Add(certificates!);
        }
        token.ThrowIfCancellationRequested();
        int pid = Spawn(Arguments(allowNetwork), handles);
        try
        {
            _process = Linux.Descriptor(Linux.PidFd(pid, 0));
            _input.DisposeLocalCopyOfClientHandle();
            _output.DisposeLocalCopyOfClientHandle();
            _status.DisposeLocalCopyOfClientHandle();
            return pid;
        }
        catch
        {
            // No reaper has started. The uncollected direct child owns this exact PID.
            Linux.Kill(pid, 9);
            Reap(pid);
            throw;
        }
    }

    private static bool DifferentNamespace(JsonElement status, string key, string kind)
    {
        var target = new FileInfo("/proc/self/ns/" + kind).LinkTarget;
        return status.TryGetProperty(key, out var value) && value.TryGetUInt64(out var number) && number > 0 &&
            target != null && target != string.Create(CultureInfo.InvariantCulture, $"{kind}:[{number}]");
    }

    private async Task CheckNamespaceAsync(bool allowNetwork)
    {
        byte[] report = new byte[4096];
        int length = 0;
        while (length < report.Length)
        {
            int read = await _status.ReadAsync(report.AsMemory(length)).ConfigureAwait(false);
            if (read == 0) break;
            length += read;
            int newline = Array.IndexOf(report, (byte)'\n', 0, length);
            if (newline < 0) continue;
            using var json = JsonDocument.Parse(report.AsMemory(0, newline), new JsonDocumentOptions { MaxDepth = 2 });
            var status = json.RootElement;
            if (!DifferentNamespace(status, "mnt-namespace", "mnt") ||
                !DifferentNamespace(status, "pid-namespace", "pid") ||
                !DifferentNamespace(status, "ipc-namespace", "ipc") ||
                !DifferentNamespace(status, "uts-namespace", "uts") ||
                !allowNetwork && !DifferentNamespace(status, "net-namespace", "net"))
                break;
            return;
        }
        throw StartFailed();
    }
}
