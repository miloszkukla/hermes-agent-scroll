using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hermes.Server;

/// <summary>One pinned signature family. Only authenticated content supplies the replay key.</summary>
internal sealed class WebhookSignature
{
    private static readonly string[] SignatureHeaders =
    [
        "X-Webhook-Signature", "X-Webhook-Signature-V2", "X-Hub-Signature-256",
        "X-Gitlab-Token", "Linear-Signature", "svix-signature", "webhook-signature"
    ];

    private readonly string _scheme;
    private readonly byte[] _key;

    internal static void ValidateScheme(string scheme)
    {
        if (scheme is not ("generic" or "github" or "gitlab" or "linear" or "standard" or "svix"))
            throw new ArgumentException("Choose generic, github, gitlab, linear, standard or svix as the webhook signature.");
    }

    internal WebhookSignature(string scheme, string secret, List<string>? reserved = null)
    {
        ValidateScheme(scheme);
        _scheme = scheme;
        if (string.IsNullOrWhiteSpace(secret) || secret == "INSECURE_NO_AUTH" || secret.Length > 4096 ||
            secret.Any(char.IsControl) || scheme == "gitlab" && secret.Any(c => c is < '!' or > '~' or ','))
            throw new ArgumentException("The webhook signing secret is missing or invalid.");
        if (scheme is "standard" or "svix" && secret.StartsWith("whsec_", StringComparison.Ordinal))
        {
            try { _key = Convert.FromBase64String(secret[6..]); }
            catch (FormatException) { throw new ArgumentException("Invalid webhook signing key encoding."); }
            if (_key.All(b => b is 0 or 32 or >= 9 and <= 13))
                throw new ArgumentException("The webhook signing key cannot be empty.");
            // A wrapped key can be an alias of a provider's plain-text credential.
            reserved?.Add(Encoding.UTF8.GetString(_key));
        }
        else
            _key = Encoding.UTF8.GetBytes(secret);
    }

    internal string KeyFingerprint => Convert.ToHexString(SHA256.HashData(_key));

    internal string? Authenticate(IHeaderDictionary headers, byte[] body, long now)
    {
        // Never fall back to another family or to the legacy body-only V1 header.
        if (SignatureHeaders.Count(headers.ContainsKey) != 1)
            return null;

        string? Read(string header, int limit = 4096) =>
            headers.TryGetValue(header, out var values) && values.Count == 1 &&
            values[0] is { Length: > 0 } value && value.Length <= limit &&
            value.All(c => c is >= ' ' and <= '~') ? value : null;

        bool Fresh(string timestamp) => long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture,
            out var seconds) && seconds >= now - 300 && seconds <= now + 300;

        bool Signed(string header, string prefix) => Read(header) is { } signature &&
            Matches(signature, prefix + Hex(HMACSHA256.HashData(_key, body)));

        switch (_scheme)
        {
            case "github":
                return Signed("X-Hub-Signature-256", "sha256=") ? Delivery(body) : null;
            case "linear":
                return Signed("Linear-Signature", "") ? Delivery(body) : null;
            case "gitlab":
                return Read("X-Gitlab-Token") is { } token && CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(_key), SHA256.HashData(Encoding.UTF8.GetBytes(token))) ? Delivery(body) : null;
            case "generic":
                if (Read("X-Webhook-Timestamp", 12) is not { } timestamp || !Fresh(timestamp) ||
                    Read("X-Webhook-Signature-V2") is not { } v2)
                    return null;
                var signed = Join(timestamp + ".", body);
                return Matches(v2, Hex(HMACSHA256.HashData(_key, signed))) ? Delivery(signed) : null;
            case "standard":
            case "svix":
                var family = _scheme == "svix" ? "svix" : "webhook";
                if (Read(family + "-id", 256) is not { } id || id.Contains(' ') || id.Contains(',') ||
                    Read(family + "-timestamp", 12) is not { } stamp || !Fresh(stamp) ||
                    Read(family + "-signature") is not { } signatures)
                    return null;
                var bytes = Join($"{id}.{stamp}.", body);
                var expected = "v1," + Convert.ToBase64String(HMACSHA256.HashData(_key, bytes));
                return signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(v => Matches(v, expected)) ? id : null;
            default:
                return null;
        }
    }

    private static byte[] Join(string prefix, byte[] body) => [.. Encoding.UTF8.GetBytes(prefix), .. body];
    private static string Delivery(byte[] signed) => "sha256:" + Hex(SHA256.HashData(signed));
    private static string Hex(byte[] value) => Convert.ToHexStringLower(value);
    private static bool Matches(string actual, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected));
}
