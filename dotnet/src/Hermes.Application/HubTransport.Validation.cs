using System.Globalization;
using System.Net.Http.Headers;

namespace Hermes.Application;

internal sealed partial class HubTransport
{
    // Do not let a typed header parser silently choose one of several claims.
    private static string? Header(HttpResponseMessage response, string name)
    {
        string? value = null;
        Read(response.Headers);
        Read(response.Content.Headers);
        return value;

        void Read(HttpHeaders headers)
        {
            if (!headers.NonValidated.TryGetValues(name, out var fields)) return;
            foreach (var field in fields)
            {
                if (value != null || string.IsNullOrEmpty(field) || field.Length > 16 * 1024 ||
                    field.Any(char.IsControl)) throw InvalidResponse();
                value = field;
            }
        }
    }

    private static long? CheckBody(HttpResponseMessage response, bool metadata)
    {
        if (Header(response, "Content-Range") != null || Header(response, "Content-Encoding") != null ||
            Header(response, "Trailer") != null || Header(response, "Location") != null)
            throw InvalidResponse();
        string? contentType = Header(response, "Content-Type");
        if (contentType == null || !MediaTypeHeaderValue.TryParse(contentType, out var type) ||
            !string.Equals(type.MediaType, metadata ? "application/json" : "application/octet-stream",
                StringComparison.OrdinalIgnoreCase)) throw InvalidResponse();
        if (type.Parameters.Count != 0 && (!metadata || type.Parameters.Count != 1 ||
            !string.Equals(type.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            throw InvalidResponse();

        string? length = Header(response, "Content-Length");
        if (Header(response, "Transfer-Encoding") is { } transfer &&
            (!metadata || length != null || !transfer.Equals("chunked", StringComparison.OrdinalIgnoreCase)))
            throw InvalidResponse();
        if (length == null) return null;
        if (!long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) ||
            bytes.ToString(CultureInfo.InvariantCulture) != length) throw InvalidResponse();
        return bytes;
    }

    private static void CheckIdentity(HttpResponseMessage response, HubBuild build, HubMember member, bool required)
    {
        if (Header(response, "Trailer") != null || response.TrailingHeaders.Any()) throw InvalidResponse();
        string? revision = Header(response, "X-Repo-Commit");
        string? size = Header(response, "X-Linked-Size");
        string? digest = Header(response, "X-Linked-Etag");
        if (required && (revision == null || size == null || digest == null) ||
            revision != null && revision != build.Commit ||
            size != null && size != member.Bytes.ToString(CultureInfo.InvariantCulture) ||
            digest != null && digest != member.Sha256 && digest != '"' + member.Sha256 + '"')
            throw InvalidResponse();
    }

    private static Uri DeliveryAddress(HttpResponseMessage response)
    {
        const string prefix = "https://" + Delivery + "/xet-bridge-us/";
        const int boundary = 24 + 1 + 64;
        var raw = Header(response, "Location");
        if (raw == null || !raw.StartsWith(prefix, StringComparison.Ordinal) ||
            raw.Length <= prefix.Length + boundary + 1 || raw.Length > prefix.Length + boundary + 1 + 8192)
            throw InvalidResponse();
        var tail = raw[prefix.Length..];
        if (tail[24] != '/' || tail[boundary] != '?' ||
            !tail[..24].All(char.IsAsciiHexDigitLower) || !HubNames.Digest(tail[25..boundary]))
            throw InvalidResponse();
        ValidateSignatureFields(tail[(boundary + 1)..]);
        // The entire authority and path were matched before parsing. Preserve the
        // origin's exact signed bytes, including escaped query characters.
        var options = new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true };
        if (!Uri.TryCreate(raw, options, out var url) || url.Scheme != "https" || url.IdnHost != Delivery ||
            url.UserInfo.Length != 0 || !url.IsDefaultPort || url.AbsoluteUri != raw)
            throw InvalidResponse();
        return url;
    }

    private static void ValidateSignatureFields(string query)
    {
        HashSet<string> expected = new(StringComparer.Ordinal)
        {
            "Expires", "Hash-Algorithm", "Key-Pair-Id", "Policy", "Signature", "X-Xet-Cas-Uid",
            "response-content-disposition", "user_id", "xip"
        };
        foreach (var field in query.Split('&', expected.Count + 1))
        {
            int split = field.IndexOf('=');
            if (split <= 0 || split == field.Length - 1 || !expected.Remove(field[..split]))
                throw InvalidResponse();
            for (int i = split + 1; i < field.Length; i++)
            {
                char c = field[i];
                if (char.IsAsciiLetterOrDigit(c) || "-_.~!$'()*+,;=:@/".Contains(c)) continue;
                if (c != '%' || i + 2 >= field.Length ||
                    !byte.TryParse(field.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out byte octet) || octet is < 32 or 92 or 127)
                    throw InvalidResponse();
                i += 2;
            }
        }
        if (expected.Count != 0) throw InvalidResponse();
    }
}
