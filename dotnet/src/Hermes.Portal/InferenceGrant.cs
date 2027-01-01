using System.Buffers.Text;
using System.Text.Json;

namespace Hermes.Portal;

public sealed partial class NousPortal
{
    private Grant ReadGrant(JsonElement body, Grant? previous)
    {
        var access = Text(body, "access_token");
        var refresh = Text(body, "refresh_token") ?? previous?.Refresh;
        if (!Secret(access) || refresh != null && !Secret(refresh) ||
            Field(body, "refresh_token").ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined) ||
            Field(body, "token_type").ValueKind != JsonValueKind.Undefined &&
                !string.Equals(Text(body, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
            throw PortalException.InvalidToken();

        var now = _clock.GetUtcNow();
        // A device exchange can return an opaque bootstrap token. Exchange it
        // once for a scoped JWT before exposing the session to inference.
        var bootstrap = previous == null && refresh != null && !access!.Contains('.') && Text(body, "scope") == Scope;
        var claims = bootstrap ? default : Claims(access!);
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        AddScopes(Field(body, "scope"), scopes);
        AddScopes(Field(claims, "scope"), scopes);
        AddScopes(Field(claims, "scp"), scopes);
        // A refresh may omit an unchanged scope. Never accept a wider grant.
        if (scopes.Count == 0 && previous != null) scopes.Add(Scope);
        if (scopes.Count != 1 || !scopes.Contains(Scope))
            throw new PortalException("invalid_scope", "Nous Portal did not grant inference-only access.", requiresSignIn: true);

        var refreshExpiry = previous?.RefreshExpiresAt;
        if (Integer(body, "refresh_token_expires_in") is > 0 and <= 316224000 and var horizon)
            refreshExpiry = now.AddSeconds(horizon);
        var expiry = bootstrap ? now : Expiry(claims, body, now);
        return new Grant(access!, expiry, refresh, refreshExpiry);
    }

    // Read lifetime and scope hints only from the TLS token response. No local
    // authorization decision relies on claims. Nous validates the bearer on use.
    private static JsonElement Claims(string token)
    {
        var segments = token.Split('.');
        if (segments.Length != 3 || segments.Any(part => part.Length == 0 ||
            !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw PortalException.InvalidToken();
        try
        {
            var bytes = Base64Url.DecodeFromChars(segments[1]);
            var claims = JsonSerializer.Deserialize<JsonElement>(bytes, Json);
            return claims.ValueKind == JsonValueKind.Object ? claims : throw PortalException.InvalidToken();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw PortalException.InvalidToken();
        }
    }

    private static void AddScopes(JsonElement value, HashSet<string> scopes)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined: break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) throw PortalException.InvalidToken();
                    AddScopes(item, scopes);
                }
                break;
            case JsonValueKind.String:
                scopes.UnionWith(value.GetString()!.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
                break;
            default: throw PortalException.InvalidToken();
        }
    }

    private static DateTimeOffset Expiry(JsonElement claims, JsonElement body, DateTimeOffset now)
    {
        try
        {
            if (Integer(claims, "exp") is { } expires)
            {
                if (Integer(claims, "iat") is { } issued)
                {
                    if (issued < 0 || issued >= expires) throw PortalException.InvalidToken();
                    // Issuer and local clocks can differ. Use the issued lifetime.
                    return now.AddSeconds(expires - issued);
                }
                if (Field(claims, "iat").ValueKind != JsonValueKind.Undefined) throw PortalException.InvalidToken();
                return DateTimeOffset.FromUnixTimeSeconds(expires);
            }
            if (Field(claims, "exp").ValueKind != JsonValueKind.Undefined) throw PortalException.InvalidToken();
            if (Integer(body, "expires_in") is > 0 and var ttl) return now.AddSeconds(ttl);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException) { }
        throw PortalException.InvalidToken();
    }
}
