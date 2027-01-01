using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Hermes.Context;

/// <summary>Redaction for derived text, tool output and diagnostics. Pass known secret values when available.</summary>
public static partial class SecretRedactor
{
    private const string Mask = "***";
    private const int ScanMilliseconds = 500;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(ScanMilliseconds);

    private static Regex Pattern(string expression, bool ignoreCase = false) =>
        new(expression, RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None), Timeout);

    [GeneratedRegex(
        @"(?<![A-Za-z0-9_-])(?:" +
        @"(?:ctx7)?sk-[A-Za-z0-9_-](?:\.?[A-Za-z0-9_-]){9,}" +
        @"|(?:gh[pousr]_|github_pat_|xapp-\d+-|xox[a-eprs]-|pplx-|fal_|fc-|bb_live_|sk_|rk_live_|hf_|r8_|npm_|pypi-" +
        @"|do[po]_v1_|tvly-|exa_|gsk_|syt_|retaindb_|hsk-|mem0_|brv_|ntn_|GR1348941|glsa_)[A-Za-z0-9_-]{10,}" +
        @"|(?:glpat|gloas|gldt|glrt|glrtr|glcbt|glptt|glft|glimt|glagent|glsoat|glffct|glwt)-[A-Za-z0-9_.-]{10,}" +
        @"|(?:AIza|xai-|fw[-_]|fpk_)[A-Za-z0-9_-]{30,}|(?:GOCSPX-|pk-lf-)[A-Za-z0-9_-]{8,}" +
        @"|(?:ya29\.(?:[a-z]\.)?|AQ\.|1//0|gAAAA|am_(?:org_)?|SG\.|glc_eyJ)[A-Za-z0-9_./+=-]{20,}" +
        @"|AKIA[A-Z0-9]{16}|xoxd-[A-Za-z0-9%+/=-]{10,}|(?:bot)?\d{8,}:[-A-Za-z0-9_]{30,}" +
        @"|eyJ[A-Za-z0-9_-]{10,}(?:\.[A-Za-z0-9_=-]{4,}){0,2})", RegexOptions.CultureInvariant, ScanMilliseconds)]
    private static partial Regex Credentials();
    private const string TerminalEscape = @"(?:(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]|\x1b(?:[()][A-Z0-9]|O[A-Z]|[78M]))|";
    private static readonly Regex Hidden = Pattern(TerminalEscape + @"[\x00-\x1f\x7f\u200b-\u200f\u2028-\u202f\u2060\ufeff]");
    private static readonly Regex Invisible = Pattern(TerminalEscape + @"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f\u200b-\u200f\u2028-\u202f\u2060\ufeff]");
    private static readonly Regex PrivateKey = Pattern(
        @"-----BEGIN[A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:-----END[A-Z0-9 ]*PRIVATE KEY-----|\z)");
    private static readonly Regex UrlAuthority = Pattern(@"//[^/\s?#@]+@");
    private static readonly Regex Webhook = Pattern(
        @"(\bhttps?://(?:hooks\.slack(?:-gov)?\.com/(?:services|triggers)/[\w-]+/[\w-]+/" +
        @"|(?:\w+\.)?discord(?:app)?\.com/api/(?:v\d+/)?webhooks/\d+/" +
        """|(?:[\w.-]+\.)?webhook\.office\.com/webhookb2?/[\w.@-]+/IncomingWebhook/))[^\s"'<>?#]+""", true);
    private static readonly Regex Query = Pattern("""([?#&;])([a-zA-Z0-9_.~+%\-]+)=([^#&;\s"'<>]*)""");
    [GeneratedRegex(
        """(\b(?:(?:proxy-)?authorization|x-(?:goog-)?api-key|x-(?:api|auth|access)-token|api-?key|cookie|set-cookie)[ \t]*:[ \t]*)(?:[^\r\n"']+|"[^"\r\n]*"|'[^'\r\n]*')""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, ScanMilliseconds)]
    private static partial Regex Header();
    private static readonly Regex Bearer = Pattern(
        """(\bbearer[ \t]+)[^\s"'<>;,]{4,}""", true);
    [GeneratedRegex(
        """(?<![\w.-])(["']?)([a-zA-Z0-9_.-]{1,140})\1([ \t]*[:=][ \t]*)("(?:[^"\\\r\n]|\\.)*"|'(?:[^'\\\r\n]|\\.)*'|[^\s&;,"'<>}\]]+)""", RegexOptions.CultureInvariant, ScanMilliseconds)]
    private static partial Regex Assignment();
    private static readonly Regex CommandArgument = Pattern(
        """(--(?:api[-_]key|password|token|secret|access-token|client-secret)(?:=|[ \t]+))("[^"\r\n]*"|'[^'\r\n]*'|\S+)""", true);
    private static readonly Regex SensitiveName = Pattern(
        @"(?:^|[_.-])(?:api[_.-]?key|key|token|secret|password|sslpassword|passwd|pass|pw|pwd|credential|credentials|auth|authorization|jwt|cookie|privatekey|accesstoken|refreshtoken|idtoken|clientsecret|accesskeyid|secretaccesskey)$", true);

    public static string Redact(string text) => MaskShapes(text, code: false);

    public static string Redact(string text, IEnumerable<string> knownSecrets)
    {
        foreach (var value in knownSecrets.Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderByDescending(s => s.Length))
            text = text.Replace(value, Mask, StringComparison.Ordinal);
        return Redact(text);
    }

    /// <summary>Keep ordinary source assignments intact. Use Redact for configuration and environment dumps.</summary>
    public static string RedactCode(string text) => MaskShapes(text, code: true);

    private static string MaskShapes(string text, bool code)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        try
        {
            if (text.Contains("-----BEGIN", StringComparison.Ordinal))
                text = PrivateKey.Replace(text, "[REDACTED PRIVATE KEY]");
            if (text.Contains("//", StringComparison.Ordinal))
            {
                text = UrlAuthority.Replace(text, "//***@");
                text = Webhook.Replace(text, "$1***");
            }
            if (text.Contains('='))
                text = Query.Replace(text, RedactQuery);
            if (text.Contains(':'))
                text = Header().Replace(text, "$1***");
            if (text.Contains("bearer", StringComparison.OrdinalIgnoreCase))
                text = Bearer.Replace(text, "$1***");
            if (text.Contains("--", StringComparison.Ordinal))
                text = CommandArgument.Replace(text, "$1***");
            if (text.Contains('=') || text.Contains(':'))
                text = Assignment().Replace(text, match => RedactAssignment(match, code));

            if (text.Length >= 10)
            {
                if (Invisible.IsMatch(text))
                    text = MaskSplitTokens(text, keepWhitespace: true);
                text = Credentials().Replace(text, Mask);
                if (Hidden.IsMatch(text))
                    text = MaskSplitTokens(text, keepWhitespace: false);
            }
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            // Derived text can be persisted and used in future sessions. Avoid leaking the original on timeout.
            return "[REDACTED: input exceeded scanning limits]";
        }
    }

    private static string RedactQuery(Match match)
    {
        var key = match.Groups[2].Value;
        for (var i = 0; i < 3 && key.Contains('%'); i++)
            key = WebUtility.UrlDecode(key);
        key = key.ToLowerInvariant().Replace('-', '_');
        return SensitiveName.IsMatch(key) || key is "code" or "session" or "signature" or "x_amz_signature" or "sig"
            ? $"{match.Groups[1].Value}{match.Groups[2].Value}={Mask}" : match.Value;
    }

    private static string RedactAssignment(Match match, bool code)
    {
        var key = match.Groups[2].Value;
        if (!SensitiveName.IsMatch(key))
            return match.Value;
        var raw = match.Groups[4].Value;
        var quoted = raw.Length >= 2 && raw[0] is '"' or '\'';
        if (code && (!quoted || raw.Length == 2))
            return match.Value;
        var value = quoted ? raw[1..^1] : raw;
        if (value.StartsWith("os.getenv(", StringComparison.Ordinal) ||
            value.StartsWith("os.environ", StringComparison.Ordinal) ||
            value.StartsWith("process.env.", StringComparison.Ordinal))
            return match.Value;
        var result = quoted ? $"{raw[0]}{Mask}{raw[0]}" : Mask;
        return match.Value[..^raw.Length] + result;
    }

    private static string MaskSplitTokens(string text, bool keepWhitespace)
    {
        // Preserve line breaks in ordinary text. Map token matches back to the original offsets.
        var separators = keepWhitespace ? Invisible : Hidden;
        var compact = separators.Replace(text, "");
        var matches = Credentials().Matches(compact);
        if (matches.Count == 0)
            return text;

        var result = new StringBuilder(text.Length);
        var control = separators.Match(text);
        var removed = 0;
        int OriginalOffset(int offset, bool includeLeading)
        {
            while (control.Success && (control.Index < offset + removed || includeLeading && control.Index == offset + removed))
            {
                removed += control.Length;
                control = control.NextMatch();
            }
            return offset + removed;
        }

        var start = 0;
        foreach (Match match in matches)
        {
            var original = OriginalOffset(match.Index, includeLeading: true);
            result.Append(text, start, original - start).Append(Mask);
            start = OriginalOffset(match.Index + match.Length, includeLeading: false);
        }
        return result.Append(text, start, text.Length - start).ToString();
    }

}
