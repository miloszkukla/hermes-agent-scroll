using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Hermes.Context;
using Hermes.Runtime;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    // An optional picker must never make manual model selection or setup unavailable.
    internal FavoriteModels? OpenFavoriteModels()
    {
        lock (_settingsLock)
        {
            try { return new FavoriteModels(this); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or InvalidDataException or JsonException) { return null; }
        }
    }

    /// <summary>A local presentation preference. A saved ID can never supply an endpoint or authorize a model change.</summary>
    internal sealed partial class FavoriteModels
    {
        private const string FileName = "favorite-models.json";
        private const int MaxEntries = 256, MaxBytes = 160 * 1024;
        private sealed record Entry(string Route, string Model);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            AllowDuplicateProperties = false,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            MaxDepth = 3
        };
        private readonly AgentHost _host;
        private readonly FileAccessPolicy _files;
        private readonly FileAccessPolicy.FileStamp _folder;
        private readonly (long, uint) _birth;
        private readonly string _route;

        internal FavoriteModels(AgentHost host)
        {
            _host = host;
            _files = new FileAccessPolicy(host.Profile.Home);
            FileAccessPolicy.RejectLinkedAncestors(_files.Root);
            _folder = FileAccessPolicy.Stamp(_files.Root, directory: true);
            _birth = FileAccessPolicy.DirectoryBirth(_files.Root);
            _route = ActiveRoute();
        }

        private string ActiveRoute()
        {
            var settings = _host._settings;
            if (_host._liveShutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(settings.Model) ||
                settings with { LastSession = _host._persisted.LastSession } != _host._persisted)
                throw Changed();
            // Includes missing keys, managed models, API pins and changes made by another client.
            var options = _host.OptionsProvider(settings.Model);
            _host.ClientFor(options);
            _ = HttpChatProvider.GenerationEndpoint(options);
            // Copies of the preference file cannot populate a different profile's picker.
            string scope = $"{_host.Profile.Home}\n{_host.Profile.Name}\n{RouteFor(settings).Id}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        }

        private string[] Check()
        {
            FileAccessPolicy.RejectLinkedAncestors(_files.Root);
            if (_folder != FileAccessPolicy.Stamp(_files.Root, directory: true) ||
                _birth != FileAccessPolicy.DirectoryBirth(_files.Root) || _route != ActiveRoute())
                throw Changed();
            return KnownSecrets(_host._settings, _host._temporaryKey);
        }

        internal void CheckSelection(string model)
        {
            lock (_host._settingsLock)
                if (!Safe(model, Check())) throw Unsafe();
        }

        internal string Caption()
        {
            lock (_host._settingsLock)
            {
                var secrets = Check();
                var url = new Uri(_host._settings.BaseUrl).AbsoluteUri;
                return SecretRedactor.Redact($"{_host.Profile.Name}  ·  {url}", secrets);
            }
        }

        internal ModelOptionsReview Review(AgentHost current, string? id, string? model, string? workspace,
            ModelOptionsCommand command)
        {
            lock (_host._settingsLock)
            {
                if (current != _host || command.Model == null) throw Changed();
                CheckSelection(command.Model);
                return _host.ReviewModelOptions(id, model, workspace, command);
            }
        }

        internal Task<IReadOnlyList<string>> DiscoverAsync(CancellationToken token)
        {
            lock (_host._settingsLock)
            {
                Check();
                return _host.ModelsAsync(_host._settings, token: token);
            }
        }

        internal string[] Candidates(IEnumerable<string> models)
        {
            lock (_host._settingsLock)
            {
                var secrets = Check();
                return models.Where(id => Safe(id, secrets)).Distinct(StringComparer.Ordinal).ToArray();
            }
        }

        internal string[] Read()
        {
            lock (_host._settingsLock)
                return Visible(ReadEntries(Check()));
        }

        // Set the requested state against the latest file, even when another window has
        // edited the same star in the meantime. Never toggle based on a stale screen.
        internal string[] Set(string model, bool favorite)
        {
            lock (_host._settingsLock)
            {
                var secrets = Check();
                if (!Safe(model, secrets)) throw Unsafe();
                var path = _files.Resolve("settings.lock");
                if (LibraryIdentity.Exists(path) && !FileAccessPolicy.IsRegular(path)) throw Changed();
                using var lease = _host.Profile.LockSettings();
                var identity = LibraryIdentity.Capture(_files, [FileName]);
                var previous = ReadEntries(Check());
                var target = new Entry(_route, model);
                if (previous.Contains(target) == favorite) return Visible(previous);
                if (favorite && previous.Length >= MaxEntries)
                    throw new InvalidOperationException("Remove a favorite before adding another. This profile holds up to 256.");
                Entry[] next = favorite ? [.. previous, target] : [.. previous.Where(row => row != target)];
                _files.WriteAtomic(FileName, JsonSerializer.SerializeToUtf8Bytes(next, Json),
                    LibraryIdentity.Exists(_files.Resolve(FileName)), UnixFileMode.UserRead | UnixFileMode.UserWrite, Verify);
                return Visible(next);

                void Verify()
                {
                    var current = Check();
                    if (identity != LibraryIdentity.Capture(_files, [FileName]) ||
                        !previous.SequenceEqual(ReadEntries(current)) || !Safe(model, current)) throw Changed();
                }
            }
        }

        private string[] Visible(Entry[] rows) => rows.Where(row => row.Route == _route).Select(row => row.Model).ToArray();

        private Entry[] ReadEntries(string[] secrets)
        {
            if (!LibraryIdentity.Exists(_files.Resolve(FileName))) return [];
            try
            {
                var rows = JsonSerializer.Deserialize<Entry[]>(_files.ReadBytes(FileName, MaxBytes), Json);
                if (rows == null || rows.Length > MaxEntries || rows.Distinct().Count() != rows.Length ||
                    rows.Any(row => row?.Route is not { Length: 64 } || !row.Route.All(char.IsAsciiHexDigitUpper) ||
                        !Safe(row.Model, secrets))) throw new JsonException();
                return rows;
            }
            catch (JsonException)
            {
                throw new InvalidDataException("This profile's favorite-models.json contains invalid or sensitive entries.");
            }
        }

        private static bool Safe(string? model, string[] secrets)
        {
            if (model == null || LiveReplyShare.ContainsInvitation(model)) return false;
            try { ModelOptionsCommand.ValidateId(model); }
            catch (ArgumentException) { return false; }
            return SecretRedactor.Redact(model, secrets) == model;
        }

        private static InvalidOperationException Changed() =>
            new("This provider or profile changed. Reopen the model picker.");
        private static ArgumentException Unsafe() =>
            new("Only a non-sensitive model ID on this provider can be saved.");
    }
}
