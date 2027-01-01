using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Hermes.Portal;

public sealed partial class NousPortal
{
    private const string DeviceUrl = PortalUrl + "/api/oauth/device/code";
    private const string TokenUrl = PortalUrl + "/api/oauth/token";
    private const string VerifyUrl = PortalUrl + "/device";
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 16 };

    private sealed class Reply(HttpStatusCode status, JsonElement payload, bool mitigated, double? retryAfter)
    {
        internal readonly HttpStatusCode Status = status;
        internal readonly JsonElement Body = payload;
        internal readonly string? Error = Text(payload, "error");
        internal readonly double? RetryAfter = retryAfter;
        internal bool Temporary => Status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            (int)Status >= 500 || (Status == HttpStatusCode.Forbidden && mitigated) || Error == "temporarily_unavailable";
    }

    private async Task<Grant> LoginAsync(Action<PortalVerification> showCode, CancellationToken token)
    {
        var start = await PostAsync(DeviceUrl, new() { ["client_id"] = ClientId, ["scope"] = Scope }, null, token)
            .ConfigureAwait(false);
        if (start.Temporary) throw PortalException.Unavailable();
        if (start.Status != HttpStatusCode.OK || start.Error != null)
            throw new PortalException("device_request_failed", "Nous Portal did not issue a sign-in code.");
        var body = start.Body;
        var code = Text(body, "user_code");
        var device = Text(body, "device_code");
        if (code is not { Length: > 0 and <= 64 } || !code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            !Secret(device) || device == code || Integer(body, "expires_in") is not (> 0 and <= 86400 and var ttl) ||
            Integer(body, "interval") is not (> 0) || Text(body, "verification_uri") != VerifyUrl ||
            Text(body, "verification_uri_complete") != VerifyUrl + "?user_code=" + code)
            throw new PortalException("invalid_device_response", "The Nous verification link or code was invalid.");

        var expires = TimeSpan.FromSeconds(ttl);
        var began = _clock.GetTimestamp();
        using var limit = new CancellationTokenSource(expires, _clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, token);
        token.ThrowIfCancellationRequested();
        showCode(new PortalVerification(new Uri(VerifyUrl), new Uri(VerifyUrl + "?user_code=" + code),
            code, _clock.GetUtcNow() + expires));

        // Main caps the initial interval at one second and increases it on slow_down.
        double interval = 1, backoff = 0;
        try
        {
            while (_clock.GetElapsedTime(began) < expires)
            {
                wait.Token.ThrowIfCancellationRequested();
                var result = await PostAsync(TokenUrl, new()
                {
                    ["grant_type"] = DeviceGrant, ["client_id"] = ClientId, ["device_code"] = device!
                }, null, wait.Token).ConfigureAwait(false);
                wait.Token.ThrowIfCancellationRequested();
                if (result.Status == HttpStatusCode.OK && result.Error == null)
                {
                    var grant = ReadGrant(result.Body, null);
                    if (grant.Fresh(_clock.GetUtcNow())) return grant;
                    if (!grant.CanRefresh(_clock.GetUtcNow())) throw PortalException.InvalidToken();
                    return await RedeemAsync(grant, token).ConfigureAwait(false);
                }

                double delay;
                if (result.Temporary && result.Error is not ("authorization_pending" or "slow_down" or "access_denied" or "expired_token"))
                {
                    backoff = result.RetryAfter is { } retry ? Math.Clamp(retry, interval, 60) :
                        Math.Min(60, Math.Max(5, Math.Max(interval, backoff) * 2));
                    delay = backoff;
                }
                else
                {
                    backoff = 0;
                    switch (result.Error)
                    {
                        case "authorization_pending": break;
                        case "slow_down": interval = Math.Min(30, interval + 5); break;
                        case "access_denied":
                            throw new PortalException("access_denied", "Nous sign-in was declined.");
                        case "expired_token":
                            throw Expired();
                        default:
                            throw new PortalException("authorization_failed", "Nous Portal could not approve this sign-in.");
                    }
                    delay = interval;
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), _clock, wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        throw backoff > 0 ? PortalException.Unavailable() : Expired();
    }

    private static PortalException Expired() =>
        new("expired_token", "The Nous sign-in code expired. Start a new sign-in.", requiresSignIn: true);

    private async Task<Grant> RedeemAsync(Grant previous, CancellationToken token)
    {
        var response = await PostAsync(TokenUrl, new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = ClientId, ["scope"] = Scope
        }, previous.Refresh, token).ConfigureAwait(false);
        if (response.Error is "invalid_grant" or "invalid_token" or "refresh_token_reused" or "invalid_scope")
            throw PortalException.InvalidGrant();
        if (response.Temporary) throw PortalException.Unavailable();
        if (response.Status != HttpStatusCode.OK || response.Error != null)
        {
            if (response.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw PortalException.InvalidGrant();
            throw new PortalException("refresh_rejected", "Nous Portal could not refresh this sign-in. Try again later.", retryable: true);
        }
        var grant = ReadGrant(response.Body, previous);
        if (!grant.Fresh(_clock.GetUtcNow())) throw PortalException.InvalidToken();
        return grant;
    }

    private async Task<Reply> PostAsync(string endpoint, Dictionary<string, string> fields, string? refresh, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Accept.Add(new("application/json"));
        if (refresh != null) request.Headers.Add("x-nous-refresh-token", refresh);
        try
        {
            using var response = await _portal.SendAsync(request, linked.Token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new PortalException("unexpected_redirect", "Nous Portal returned an unexpected redirect.");
            var retry = response.Headers.RetryAfter;
            var seconds = retry?.Delta?.TotalSeconds ?? (retry?.Date - _clock.GetUtcNow())?.TotalSeconds;
            var mitigated = response.Headers.Contains("x-vercel-mitigated");
            JsonElement body = default;
            if (response.Content.Headers.ContentLength is null or <= 65536 && (int)response.StatusCode < 500)
            {
                await response.Content.LoadIntoBufferAsync(65536, linked.Token).ConfigureAwait(false);
                var data = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
                try { body = JsonSerializer.Deserialize<JsonElement>(data, Json); }
                catch (JsonException) { }
            }
            linked.Token.ThrowIfCancellationRequested();
            return new Reply(response.StatusCode, body, mitigated, seconds);
        }
        catch (PortalException) { throw; }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception)
        {
            if (refresh != null)
                throw new PortalException("refresh_uncertain", "The token refresh could not be confirmed. Sign in again.", requiresSignIn: true);
            throw PortalException.Unavailable();
        }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static long? Integer(JsonElement obj, string name) => Field(obj, name) switch
    {
        { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var value) => value,
        { ValueKind: JsonValueKind.String } str when long.TryParse(str.GetString(), NumberStyles.None,
            CultureInfo.InvariantCulture, out var value) => value,
        _ => null
    };

    private static bool Secret(string? value) =>
        value is { Length: > 0 and <= 16384 } && value.All(c => c is >= '!' and <= '~');
}
