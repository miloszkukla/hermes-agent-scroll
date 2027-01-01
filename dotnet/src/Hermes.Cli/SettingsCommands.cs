using System.Globalization;
using System.Text.Json;
using Hermes.Application;
using Hermes.Portal;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Cli;

public sealed partial class CliApplication
{
    private static string Canonical(string value) =>
        value.ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");

    private static AccessMode Access(string value) => Canonical(value) switch
    {
        "ask" => AccessMode.Ask,
        "readonly" => AccessMode.ReadOnly,
        "chat" or "chatonly" => AccessMode.Chat,
        _ => throw new ArgumentException("Choose ask, read-only or chat.")
    };

    private static ProviderKind Protocol(string value) => Canonical(value) switch
    {
        "chat" or "chatcompletions" or "openaicompletions" or "openai" => ProviderKind.ChatCompletions,
        "responses" or "openairesponses" => ProviderKind.Responses,
        "anthropic" or "messages" or "anthropicmessages" => ProviderKind.Anthropic,
        _ => throw new ArgumentException("Choose chat-completions, responses or anthropic.")
    };

    private static Preferences Preset(Preferences settings, string name)
    {
        if (Canonical(name) is "custom" or "openaicompatible")
            return settings with { Protocol = ProviderKind.ChatCompletions, KeyVariable = "" };
        var preset = ProviderPreset.All.FirstOrDefault(x => Canonical(x.Name) == Canonical(name)) ??
            throw new ArgumentException("Choose a provider from " + string.Join(", ", ProviderPreset.All) + " or custom.");
        return settings with { Protocol = preset.Kind, BaseUrl = preset.BaseUrl, KeyVariable = preset.KeyVariable };
    }

    private static Preferences Endpoint(Preferences settings, string url)
    {
        // Never forward the saved credential to a new endpoint by accident.
        string address = url.Trim().TrimEnd('/');
        return settings.BaseUrl.TrimEnd('/') == address ? settings : settings with { BaseUrl = address, KeyVariable = "" };
    }

    private Preferences WithOverrides(Preferences settings)
    {
        if (_args.Get("provider") is { } provider)
            settings = Preset(settings, provider);
        if (_args.Get("base-url") is { } url)
            settings = Endpoint(settings, url);
        settings = settings with
        {
            Protocol = _args.Get("protocol") is { } protocol ? Protocol(protocol) : settings.Protocol,
            KeyVariable = _args.Get("key-variable") ?? settings.KeyVariable,
            Model = _args.Get("model") ?? settings.Model,
            Access = _args.Has("read-only") ? AccessMode.ReadOnly :
                _args.Has("chat-only") ? AccessMode.Chat :
                _args.Get("access") is { } access ? Access(access) : settings.Access,
            Vision = _args.Has("vision") || !_args.Has("no-vision") && settings.Vision,
            ReadProjectFiles = !_args.Has("no-project-files") && settings.ReadProjectFiles,
            MaxIterations = _args.Number("max-turns") ?? settings.MaxIterations,
            OutputTokens = _args.Number("output-tokens") ?? settings.OutputTokens,
            ContextWindow = _args.Number("context-window") ?? settings.ContextWindow,
            Effort = _args.Get("reasoning") ?? settings.Effort
        };
        settings.Validate();
        return settings;
    }

    private static Preferences Set(Preferences settings, string key, string value)
    {
        bool Flag() => Canonical(value) switch
        {
            "true" or "on" or "yes" or "1" => true,
            "false" or "off" or "no" or "0" => false,
            _ => throw new ArgumentException("Choose true or false.")
        };
        int Number() => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n)
            ? n : throw new ArgumentException("Enter a positive integer.");
        string? Optional() => string.IsNullOrWhiteSpace(value) ? null : value;
        T? Structured<T>(string message) where T : class =>
            Optional() is { } json ? JsonSerializer.Deserialize<T>(json,
                new JsonSerializerOptions(Json)
                {
                    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
                }) ?? throw new ArgumentException(message) : null;
        return Canonical(key) switch
        {
            "provider" => Preset(settings, value),
            "protocol" => settings with { Protocol = Protocol(value) },
            "baseurl" => Endpoint(settings, value),
            "keyvariable" or "keyenv" => settings with { KeyVariable = value },
            "model" => settings with { Model = value.Trim() },
            "access" => settings with { Access = Access(value) },
            "vision" => settings with { Vision = Flag() },
            "readprojectfiles" => settings with { ReadProjectFiles = Flag() },
            "contextwindow" => settings with { ContextWindow = Number() },
            "outputtokens" => settings with { OutputTokens = Number() },
            "maxiterations" or "maxturns" => settings with { MaxIterations = Number() },
            "autoreview" => settings with { AutoReview = Flag() },
            "recallsummaries" => settings with { RecallSummaries = Flag() },
            "toolsearch" => settings with { ToolSearch = Flag() },
            "fallbacks" => settings with { Fallbacks = Structured<FallbackPlan>("Supply a provider chain or use config unset fallbacks.") },
            "images" => settings with { Images = Structured<Hermes.Images.ImageOptions>("Supply an image endpoint or use config unset images.") },
            "code" or "executecode" => settings with { Code = Structured<Hermes.Code.CodeOptions>("Supply an interpreter or use config unset code.") },
            "disabledtoolsets" => settings with { DisabledToolsets = Toolsets.Parse(value) },
            "ssh" => settings with { Ssh = Structured<SshTerminalOptions>("Supply an SSH destination or use config unset ssh.") },
            "dockerimage" => settings with { Docker = Optional() is { } image ? new(image) : null },
            "dockerexecutable" when settings.Docker is { } docker => settings with { Docker = docker with { Executable = Optional() } },
            "dockernetwork" when settings.Docker is { } network => settings with { Docker = network with { AllowNetwork = Flag() } },
            "dockerwritable" when settings.Docker is { } mount => settings with { Docker = mount with { WritableWorkspace = Flag() } },
            "dockerexecutable" or "dockernetwork" or "dockerwritable" =>
                throw new ArgumentException("Set docker-image before configuring the Docker terminal."),
            "subagentlimit" => settings with { SubagentLimit = Number() },
            "subagentiterations" => settings with { SubagentIterations = Number() },
            "reasoning" or "effort" => settings with { Effort = Optional() },
            "instructions" => settings with { Instructions = value },
            "workspace" => settings with { Workspace = Optional() is { } path ? Workspace(path) : null },
            "gatewayexecutable" => settings with { GatewayExecutable = Optional() },
            "gatewayprofile" => settings with { GatewayProfile = Optional() },
            "sendonenter" => settings with { SendOnEnter = Flag() },
            "theme" when Enum.TryParse<Appearance>(value, true, out var theme) => settings with { Theme = theme },
            "artwork" => settings with { Artwork = value },
            _ => throw new ArgumentException("Unknown preference. Run config show to list preferences.")
        };
    }

    private async Task<int> SettingsAsync(CancellationToken token)
    {
        var settings = _host.Settings;
        var profile = _host.Profile;
        switch (_args.Command)
        {
            case "profiles" or "profile":
                switch (_args.Action)
                {
                    case "create" or "new":
                        string name = _args.Require(2, "Supply the new profile name.");
                        if (profile.Names().Contains(name, StringComparer.OrdinalIgnoreCase))
                            throw new ArgumentException("That profile already exists.");
                        var added = new Profile(profile.Root, name);
                        added.Save(WithOverrides(new Preferences()));
                        return Print(new { added.Name, added.Home }, added.Home);
                    case "" or "list":
                        var profiles = profile.Names().Select(n => new { name = n, current = n == profile.Name }).ToArray();
                        return Print(profiles, string.Join('\n', profiles.Select(p => (p.current ? "* " : "  ") + p.name)));
                    default:
                        throw new ArgumentException("Use profiles list or profiles create NAME.");
                }
            case "status" or "doctor":
                return Status(_args.Command == "doctor");
            case "models":
                return await ModelsAsync(token);
            case "model":
                if (_args.Action == "list")
                    return await ModelsAsync(token);
                if (_args.Action == "pick")
                {
                    if (_args.At(2) != null || _args.Has("model"))
                        throw new ArgumentException("Choose model pick or supply a model ID.");
                    var route = WithOverrides(settings);
                    if (await PickModelAsync(route, route.Model, token) is not { } selected)
                        return 0;
                    _host.Configure(route with { Model = selected });
                }
                else if (_args.At(1) is { } model)
                    _host.Configure(WithOverrides(settings with { Model = model }));
                return Print(new { _host.Settings.Model }, _host.Settings.Model);
            case "setup":
                settings = WithOverrides(settings);
                if (_args.Get("workspace") is { } path)
                    settings = settings with { Workspace = Workspace(path) };
                if (CanAsk && !_args.Has("model") && (_args.Has("interactive") || !_args.Has("provider") && !_args.Has("base-url")))
                {
                    if (await SetupProviderAsync(settings, token) is not { } route ||
                        await PickModelAsync(route, route.Model, token) is not { } selected)
                        return 0;
                    settings = route with { Model = selected };
                }
                _host.Configure(settings);
                return Status(false);
            default:
                switch (_args.Action)
                {
                    case "set":
                        string key = _args.Require(2, "Use config set KEY VALUE.");
                        _args.Require(3, "Use config set KEY VALUE. To clear a preference use config unset KEY.");
                        _host.Configure(Set(settings, key, _args.Join(3)));
                        break;
                    case "unset":
                        _host.Configure(Set(settings, _args.Require(2, "Use config unset KEY."), ""));
                        break;
                    case "" or "show" or "list" or "get":
                        break;
                    default:
                        throw new ArgumentException("Use config show, get, set or unset.");
                }
                return ShowSettings(_args.Action == "get" ? _args.Require(2, "Supply a key.") : null);
        }
    }

    private int ShowSettings(string? key = null)
    {
        var settings = _host.Settings;
        var visible = settings with { Instructions = settings.Instructions.Length == 0 ? "" : "(configured)" };
        if (settings.Transcription is { } stt)
            visible = visible with { Transcription = stt with { Prompt = null, Instructions = null } };
        if (settings.Speech is { } tts)
            visible = visible with { Speech = tts with { Prompt = null, Instructions = null } };
        var settingsJson = new JsonSerializerOptions(Json)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
        };
        var fields = JsonSerializer.SerializeToElement(visible, settingsJson);
        var values = fields.EnumerateObject().ToArray();
        if (key != null)
        {
            string name = Canonical(key) switch
            {
                "keyenv" => "keyvariable",
                "executecode" => "code",
                "maxturns" => "maxiterations",
                "reasoning" => "effort",
                var other => other
            };
            if (name == "provider")
            {
                string provider = ProviderPreset.All.FirstOrDefault(p => p.BaseUrl == settings.BaseUrl)?.Name ?? "custom";
                return Print(provider, provider);
            }
            if (name is "dockerimage" or "dockerexecutable" or "dockernetwork" or "dockerwritable")
            {
                object? value = name switch
                {
                    "dockerimage" => settings.Docker?.Image,
                    "dockerexecutable" => settings.Docker?.Executable,
                    "dockernetwork" => settings.Docker?.AllowNetwork,
                    _ => settings.Docker?.WritableWorkspace
                };
                var field = JsonSerializer.SerializeToElement(value);
                return Print(field, field.ToString());
            }
            var match = values.FirstOrDefault(x => Canonical(x.Name) == name);
            if (match.Value.ValueKind == JsonValueKind.Undefined)
                throw new ArgumentException("Unknown preference.");
            return Print(match.Value, match.Value.ToString());
        }
        return Print(fields, string.Join('\n', values.Select(x => $"{x.Name,-20} {x.Value}")));
    }

    private int Status(bool check)
    {
        var settings = _host.Settings;
        bool hasModel = !string.IsNullOrWhiteSpace(settings.Model);
        bool device = settings.KeyVariable.Length == 0 && NousPortal.IsInferenceEndpoint(settings.BaseUrl);
        bool hasKey = device ? _host.Portal.IsSignedIn : settings.KeyVariable.Length == 0 ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.KeyVariable));
        bool ready = hasModel && hasKey;
        var pause = _host.Pause.Read();
        if (_args.Command is "chat" or "ask" && !CanReviewLocalInput)
            pause = pause with { Reason = null, EngagedAt = null };
        string credential = device ? hasKey ? "Nous Portal" : "Nous Portal (use --portal)" : settings.KeyVariable.Length == 0 ? "none" :
            settings.KeyVariable + (hasKey ? " (set)" : " (missing)");
        Print(new { profile = _host.Profile.Name, _host.Profile.Home, settings.Protocol, settings.BaseUrl, settings.Model,
            settings.KeyVariable, hasKey, settings.Access, settings.ContextWindow, ready,
            paused = pause.IsPaused, pause.ProfilePaused, pause.GlobalPaused, pause.Reason, pause.EngagedAt },
            $"Profile    {_host.Profile.Name}\nHome       {_host.Profile.Home}\n" +
            $"Protocol   {settings.Protocol}\nEndpoint   {settings.BaseUrl}\n" +
            $"Model      {(hasModel ? settings.Model : "(select one with model ID)")}\nCredential {credential}\nAccess     {settings.Access}\n" +
            PauseText(pause));
        return check && !ready ? 1 : 0;
    }

    private async Task<int> ModelsAsync(CancellationToken token)
    {
        var models = await _host.ModelsAsync(WithOverrides(_host.Settings), token: token);
        return Print(models, string.Join('\n', models));
    }
}
