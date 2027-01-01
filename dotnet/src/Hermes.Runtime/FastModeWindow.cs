namespace Hermes.Runtime;

public enum FastMode { Normal, Fast, Auto, Cold, Ultrafast }

/// <summary>One direct user turn. Share this instance across its tool rounds, never across turns.</summary>
public sealed class FastModeWindow
{
    private readonly TimeProvider _clock;
    private readonly long _started;
    private int _closed;
    public Action? BeforeDispatch { get; init; }
    public FastMode Mode { get; }

    public FastModeWindow(FastMode mode, bool hasHistory, TimeProvider? clock = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _closed = mode == FastMode.Cold && hasHistory ? 1 : 0;
    }

    /// <summary>Check eligibility without credentials, network discovery or consuming the window.</summary>
    public static bool Supports(ProviderOptions options, FastMode mode)
    {
        if (options == null || !Enum.IsDefined(mode)) return false;
        if (mode == FastMode.Normal) return true;
        if (string.IsNullOrWhiteSpace(options.Model) || options.Model.Any(char.IsControl)) return false;
        string? host = DirectHost(options);
        if (host == null) return false;

        // Match pinned main's eligibility aliases. The actual request retains the reviewed model ID.
        string model = options.Model.Trim().ToLowerInvariant();
        bool ultra = mode == FastMode.Ultrafast;
        if (host == "api.anthropic.com")
        {
            if (ultra || options.Kind != ProviderKind.Anthropic) return false;
            model = model.Split(':', 2)[0];
            model = model[(model.LastIndexOf('/') + 1)..];
            if (model.Length > 9 && model[^9] == '-' && model.AsSpan()[^8..].IndexOfAnyExceptInRange('0', '9') < 0)
                model = model[..^9];
            return model is "claude-opus-4-8" or "claude-opus-4.8" or "claude-opus-5" or "claude-opus-5-5"
                or "claude-opus-5.5" or "claude-fable-5-2" or "claude-fable-5.2" or "claude-mythos-5-2" or "claude-mythos-5.2";
        }
        if (options.Kind is not (ProviderKind.ChatCompletions or ProviderKind.Responses)) return false;
        if (host == "api.x.ai")
        {
            model = model[(model.LastIndexOf('/') + 1)..].Replace('_', '-');
            return !ultra && (model == "grok-4.6" || model.StartsWith("grok-4.6-", StringComparison.Ordinal));
        }
        if (host is not ("api.openai.com" or "us.api.openai.com" or "eu.api.openai.com")) return false;
        if (model.EndsWith("-900k", StringComparison.Ordinal)) model = model[..^5];
        model = model[(model.IndexOf('/') + 1)..].Split(':', 2)[0];
        if (host == "eu.api.openai.com")
        {
            if (model is not ("gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-luna"))
                return false;
            if (ultra && model is "gpt-6.2-astra" or "gpt-6.2-sol") return false;
        }
        if (ultra) return model is "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.2-astra" or "gpt-6.2-sol";
        return !model.Contains("codex", StringComparison.Ordinal) &&
            (model.StartsWith("gpt-", StringComparison.Ordinal) || model.StartsWith("o1", StringComparison.Ordinal) ||
             model.StartsWith("o3", StringComparison.Ordinal) || model.StartsWith("o4", StringComparison.Ordinal));
    }

    private static string? DirectHost(ProviderOptions options)
    {
        // Check the original spelling too. Uri alone rewrites dot segments, escaped paths and backslashes.
        string url = options.BaseUrl;
        if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var address) || !address.IsDefaultPort) return null;
        int split = url.IndexOf('/', 8);
        string authority = split < 0 ? url[8..] : url[8..split];
        string host = address.IdnHost;
        if (!authority.Equals(host, StringComparison.OrdinalIgnoreCase) &&
            !authority.Equals(host + ":443", StringComparison.OrdinalIgnoreCase)) return null;
        string path = split < 0 ? "" : url[split..];
        if (path is "" or "/" or "/v1" or "/v1/") return host;
        string? endpoint = options.Kind switch
        {
            ProviderKind.ChatCompletions => "/v1/chat/completions",
            ProviderKind.Responses => "/v1/responses",
            ProviderKind.Anthropic => "/v1/messages",
            _ => null
        };
        return endpoint != null && (path == endpoint || path == endpoint + "/") ? host : null;
    }

    internal bool Active()
    {
        if (Mode == FastMode.Normal) return false;
        if (Mode is FastMode.Auto or FastMode.Cold)
        {
            if (Volatile.Read(ref _closed) != 0) return false;
            var elapsed = _clock.GetElapsedTime(_started);
            if (elapsed < TimeSpan.Zero || elapsed >= TimeSpan.FromSeconds(60))
            {
                Volatile.Write(ref _closed, 1);
                return false;
            }
        }
        return true;
    }

    internal string Apply(ProviderKind kind, Dictionary<string, object> body)
    {
        if (!Active()) return "normal";
        if (kind == ProviderKind.Anthropic)
        {
            body["speed"] = "fast";
            return "fast";
        }
        string tier = Mode == FastMode.Ultrafast ? "ultrafast" : "priority";
        body["service_tier"] = tier;
        return tier;
    }
}
