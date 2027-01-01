using System.Net;
using System.Text.RegularExpressions;

namespace Hermes.Images;

/// <summary>A separate image API root. The optional credential is the name of an environment variable.</summary>
public sealed record ImageOptions(
    string BaseUrl,
    string Model,
    string? KeyVariable = null,
    string? Quality = null,
    bool RequestBase64 = false,
    int TimeoutSeconds = 120)
{
    internal Uri Endpoint
    {
        get
        {
            var root = BaseUrl.TrimEnd('/');
            return new Uri(root.EndsWith("/images/generations", StringComparison.Ordinal)
                ? root : root + "/images/generations", UriKind.Absolute);
        }
    }

    /// <summary>Validate the operator's settings without making a request or reading a credential.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || BaseUrl.Length > 2048 || BaseUrl.Any(char.IsWhiteSpace) ||
            BaseUrl.Any(char.IsControl) || BaseUrl.IndexOfAny(['\\', '?', '#', '@']) >= 0 ||
            !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var url) || url.UserInfo.Length != 0 || url.Port <= 0 ||
            url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && Local(url)))
            throw new ArgumentException("Choose an HTTPS image API root or loopback HTTP address without a key, query or fragment.");
        if (string.IsNullOrWhiteSpace(Model) || Model.Length > 256 ||
            Model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or '/' or ':')))
            throw new ArgumentException("Enter the image model ID supplied by the operator.");
        if (!string.IsNullOrEmpty(KeyVariable) && !Regex.IsMatch(KeyVariable, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z"))
            throw new ArgumentException("Specify the name of the image key environment variable.");
        if (Quality is not (null or "auto" or "low" or "medium" or "high" or "xhigh" or "max"))
            throw new ArgumentException("Choose an image quality supported by this endpoint or leave it unset.");
        if (TimeoutSeconds is < 1 or > 600)
            throw new ArgumentException("Choose an image timeout between 1 and 600 seconds.");
    }

    private static bool Local(Uri url) =>
        string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(url.DnsSafeHost, out var address) && IPAddress.IsLoopback(address);
}
