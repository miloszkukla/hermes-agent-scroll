using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hermes.Gateway;

public sealed partial class GatewayClient
{
    /// <summary>Validate SSH settings without running a process, reading configuration or looking up the host.</summary>
    public static void ValidateSshAddress(string target, string? profile = null, int? port = null,
        string remoteHermes = "hermes") => SshGateway.Validate(target, profile, port, remoteHermes);

    /// <summary>Use the operator's OpenSSH configuration to attach to one installed, remote Hermes profile.</summary>
    public Task ConnectSshAsync(string target, string? profile = null, int? port = null, string remoteHermes = "hermes",
        bool start = false, CancellationToken cancellationToken = default) =>
        ConnectSshAsync(new SshGateway(target, profile, port, remoteHermes, start), cancellationToken);

    internal Task ConnectSshAsync(SshGateway ssh, CancellationToken cancellationToken) =>
        OpenAsync(ssh, null, false, cancellationToken);
}

internal sealed record SshProgram(string Path, Func<ProcessStartInfo, Process?> Start);

/// <summary>One pinned SSH destination. The attach command returns an interactive, single-profile WebSocket grant.</summary>
internal sealed class SshGateway : IGatewayBootstrap
{
    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    internal string Target { get; }
    internal string Profile { get; }
    internal string? Port { get; }
    internal string RemoteHermes { get; }
    readonly bool _start;
    SshProgram? _program;
    string? _profileId;
    byte[]? _lastTicketHash;

    internal SshGateway(string target, string? profile, int? port, string remoteHermes, bool start, SshProgram? program = null)
    {
        Validate(target, profile, port, remoteHermes);
        Target = target;
        Profile = profile ?? "default";
        Port = port?.ToString(CultureInfo.InvariantCulture);
        RemoteHermes = remoteHermes;
        _start = start;
        _program = program;
    }

    internal static void Validate(string target, string? profile, int? port, string remoteHermes)
    {
        static bool Name(string value) => value.Length is > 0 and <= 255 &&
            (char.IsAsciiLetterOrDigit(value[0]) || value[0] == '_') &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

        static ArgumentException InvalidTarget() =>
            new("Supply an SSH alias, hostname or IP address, optionally prefixed by user@. Enter the port separately.");

        if (target is not { Length: > 0 and <= 511 }) throw InvalidTarget();
        var split = target.IndexOf('@');
        if (split >= 0 && !Name(target[..split])) throw InvalidTarget();
        var host = target[(split + 1)..];
        if (!Name(host) && !(host.Contains(':') && host.Length <= 45 &&
            host.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.') &&
            IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6))
            throw InvalidTarget();
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Choose an SSH port between 1 and 65535.");
        if (profile != null && (profile.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(profile[0]) ||
            !profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Invalid remote Hermes profile name.", nameof(profile));

        // OpenSSH sends a single string to the account's login shell. Permit only an executable
        // path or the known command, with no supplied arguments, expansions or shell operators.
        if (remoteHermes == "hermes") return;
        if (remoteHermes is not { Length: > 1 and <= 1024 } ||
            !(remoteHermes.StartsWith('/') || remoteHermes.StartsWith("~/", StringComparison.Ordinal)) ||
            remoteHermes[(remoteHermes[0] == '~' ? 2 : 1)..].Split('/').Any(part =>
                part is "" or "." or ".." || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+')))
            throw new ArgumentException("Use hermes or an absolute or ~/ executable path without spaces or arguments.", nameof(remoteHermes));
    }

    public async Task<GatewayDial> AttachAsync(bool reconnect, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _program ??= FindClient();
        var start = false;
        if (_start)
        {
            var probe = await RunAsync($"{RemoteHermes} gateway tickets --probe --json", cancellationToken)
                .ConfigureAwait(false);
            if (probe.Long("protocol") != 1 || !probe.Strings("purposes").Contains("interactive") ||
                probe.Get("windows_service_session").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Remote Hermes cannot safely start a gateway. Start it on the host and attach.");
            start = !probe.Flag("windows_service_session");
        }

        var command = $"{RemoteHermes} --profile {Profile} gateway attach{(start ? " --start" : "")} --json";
        var grant = await RunAsync(command, cancellationToken).ConfigureAwait(false);
        return Parse(grant, reconnect);
    }

    internal GatewayDial Parse(JsonElement grant, bool reconnect)
    {
        var endpoint = grant.Get("endpoint");
        var dial = LocalGateway.Parse(grant);
        var url = dial.Endpoint;
        var authority = $"{url.Host}:{url.Port.ToString(CultureInfo.InvariantCulture)}";
        if (!(grant.String("state") == "ready" || grant.String("state") == "draining" && grant.String("reason_code") == "restart_wait") ||
            endpoint.Long("runtime_protocol") != 1 || !endpoint.Strings("capabilities").Contains("session-authority-v1") ||
            endpoint.Get("profile_name").ValueKind != JsonValueKind.Undefined && endpoint.String("profile_name") != Profile ||
            dial.ProfileId is not { Length: > 0 and <= 4096 } || dial.InstanceId is not { Length: > 0 and <= 512 } ||
            dial.ProfileId.Any(char.IsControl) || dial.InstanceId.Any(char.IsControl) ||
            url.Host is not ("127.0.0.1" or "localhost" or "[::1]") || url.Port <= 0 ||
            endpoint.String("api_origin") != $"http://{authority}" || grant.String("url") != $"ws://{authority}/api/ws" ||
            !GatewayConnection.ValidTicket(dial.Ticket) || grant.Get("protocols").GetArrayLength() != 2)
            throw new InvalidDataException("Remote Hermes returned an invalid session gateway grant.");
        if (reconnect && _profileId != dial.ProfileId)
            throw new InvalidDataException("The remote SSH gateway profile changed. Open a new connection.");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(dial.Ticket));
        if (_lastTicketHash != null && CryptographicOperations.FixedTimeEquals(_lastTicketHash, hash))
            throw new InvalidDataException("The remote SSH gateway repeated a one-use ticket.");
        _lastTicketHash = hash;
        _profileId = dial.ProfileId;
        return dial;
    }

    static SshProgram FindClient()
    {
        // Resolve once, skipping implicit current-directory search (notably on Windows).
        var name = OperatingSystem.IsWindows() ? "ssh.exe" : "ssh";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) return new SshProgram(path, Process.Start);
        }
        throw new IOException("OpenSSH is unavailable. Check that the SSH client is on PATH.");
    }

    internal Process Launch(string? command, string? forward = null)
    {
        var program = _program ?? throw new InvalidOperationException("SSH has not been initialized.");
        var options = new ProcessStartInfo(program.Path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(program.Path)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Do not expose application credentials to a child or to a broad SendEnv directive.
        options.Environment.Clear();
        foreach (var name in new[] { "HOME", "USER", "LOGNAME", "PATH", "SSH_AUTH_SOCK", "XDG_RUNTIME_DIR",
            "LANG", "LC_CTYPE", "SystemRoot", "USERPROFILE", "ProgramData", "LOCALAPPDATA", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(name) is { } value) options.Environment[name] = value;
        options.Environment["SSH_ASKPASS_REQUIRE"] = "never";

        void Add(params string[] args)
        {
            foreach (var arg in args) options.ArgumentList.Add(arg);
        }
        Add("-T", "-a", "-x");
        foreach (var option in new[]
        {
            "BatchMode=yes", "StrictHostKeyChecking=yes", "UpdateHostKeys=no", "VerifyHostKeyDNS=no",
            "PasswordAuthentication=no", "KbdInteractiveAuthentication=no", "NumberOfPasswordPrompts=0",
            "ClearAllForwardings=yes", "ExitOnForwardFailure=yes", "PermitLocalCommand=no",
            "ControlMaster=no", "ControlPath=none", "ForkAfterAuthentication=no",
            "ConnectionAttempts=1", "ConnectTimeout=15", "ServerAliveInterval=15", "ServerAliveCountMax=3"
        }) Add("-o", option);
        if (Port != null) Add("-p", Port);
        if (forward != null) Add("-W", forward);
        Add("--", Target);
        if (command != null) Add(command);
        try { return program.Start(options) ?? throw new IOException("OpenSSH did not start."); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new IOException("Could not start the configured OpenSSH client.");
        }
    }

    static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            try { child.Kill(); } catch (Exception fallback) when (fallback is InvalidOperationException or Win32Exception) { }
        }
    }

    internal static async Task ReapAsync(Process child, Task errors)
    {
        Stop(child);
        try { await Task.WhenAll(errors, child.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or OperationCanceledException) { }
    }

    async Task<JsonElement> RunAsync(string command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var child = Launch(command);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        using var registration = deadline.Token.Register(() => Stop(child));
        Task discard = Task.CompletedTask;
        try
        {
            child.StandardInput.Close();
            discard = child.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var buffer = new byte[65537];
            int size = await child.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token)
                .ConfigureAwait(false);
            if (size == buffer.Length) throw new InvalidDataException("The remote gateway grant is too large.");
            await Task.WhenAll(discard, child.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (child.ExitCode == 255)
                throw new IOException("SSH connection failed. Check the trusted host key, login identity and SSH configuration.");
            if (child.ExitCode != 0)
                throw new IOException("Remote Hermes could not attach. Check its executable, selected profile and gateway status.");
            return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, size), Json);
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out waiting for the remote Hermes gateway.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Remote Hermes did not return a valid gateway response.");
        }
        finally { await ReapAsync(child, discard).ConfigureAwait(false); }
    }
}
