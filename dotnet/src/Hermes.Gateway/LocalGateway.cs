using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Hermes.Gateway;

/// <summary>The installed CLI owns discovery, profile resolution and platform-specific ticket issuance.</summary>
internal sealed record LocalGateway(string Executable, string? Profile, bool Start) : IGatewayBootstrap
{
    public async Task<GatewayDial> AttachAsync(bool reconnect, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Executable);
        if (Profile is not null && (Profile.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(Profile[0]) ||
            !Profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Invalid Hermes profile name.", nameof(Profile));

        var options = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (Profile is not null)
        {
            options.ArgumentList.Add("--profile");
            options.ArgumentList.Add(Profile);
        }
        options.ArgumentList.Add("gateway");
        options.ArgumentList.Add("attach");
        options.ArgumentList.Add("--json");
        if (Start)
            options.ArgumentList.Add(reconnect ? "--recover" : "--start");

        using var process = new Process { StartInfo = options };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new IOException("Cannot start the Hermes CLI. Install Hermes or select its executable.");
        }
        process.StandardInput.Close();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            // stdout contains one private grant. Never echo stdout, stderr or arbitrary CLI errors to the UI.
            var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var read = ReadGrantAsync(process.StandardOutput, deadline.Token);
            await Task.WhenAll(read, discard, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<JsonElement>(await read.ConfigureAwait(false));
            if (process.ExitCode != 0)
            {
                var reason = GatewayRpcException.Reason(result.String("reason_code")) ?? "not_ready";
                throw new IOException($"Hermes gateway unavailable ({reason}). Check hermes gateway status.");
            }
            return Parse(result);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Invalid CLI response. This version of Hermes must support gateway attach --json.");
        }
        catch (OperationCanceledException)
        {
            // Stop only this bootstrap command. A shared gateway belongs to the profile.
            try { process.Kill(); } catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Timed out waiting for the Hermes CLI to attach.");
        }
    }

    static async Task<string> ReadGrantAsync(StreamReader stream, CancellationToken token)
    {
        var buffer = new char[64 * 1024];
        var length = await stream.ReadBlockAsync(buffer, token).ConfigureAwait(false);
        if (length < buffer.Length) return new string(buffer, 0, length);
        // Continue draining so a verbose bootstrap command cannot deadlock its exit.
        while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) > 0) { }
        throw new InvalidDataException("The Hermes CLI returned an oversized gateway grant.");
    }

    internal static GatewayDial Parse(JsonElement result)
    {
        var endpoint = result.Get("endpoint");
        var ticket = result.Require("ticket");
        if (!Uri.TryCreate(result.String("url"), UriKind.Absolute, out var url) || !url.IsLoopback ||
            !Uri.TryCreate(endpoint.String("api_origin"), UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("http" or "https") || !origin.IsLoopback || origin.AbsolutePath != "/" ||
            origin.UserInfo != "" || origin.Query != "" || origin.Fragment != "" || url.UserInfo != "" || url.Fragment != "" ||
            url.Scheme != (origin.Scheme == "http" ? "ws" : "wss") || url.Host != origin.Host ||
            url.Port != origin.Port || url.AbsolutePath != "/api/ws" || url.Query.Length != 0 ||
            result.String("protocol") != GatewayConnection.Protocol ||
            !result.Strings("protocols").SequenceEqual([GatewayConnection.Protocol, GatewayConnection.TicketPrefix + ticket]))
            throw new InvalidDataException("The Hermes CLI returned an invalid local gateway address or grant.");
        return new GatewayDial(url, ticket, endpoint.Require("profile_id"), endpoint.Require("instance_id"));
    }
}

// A class instead of a positional record so ToString() can never disclose the ticket.
internal sealed class GatewayDial(Uri endpoint, string ticket, string? profileId = null, string? instanceId = null,
    IReadOnlyDictionary<string, string>? proxyHeaders = null)
{
    public Uri Endpoint => endpoint;
    public string Ticket => ticket;
    public string? ProfileId => profileId;
    public string? InstanceId => instanceId;
    public IReadOnlyDictionary<string, string>? ProxyHeaders => proxyHeaders;
}
