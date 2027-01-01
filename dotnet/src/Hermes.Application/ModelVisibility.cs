using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    internal sealed partial class FavoriteModels
    {
        internal ModelVisibility Visibility() => new(this);

        /// <summary>One open model list, bound to the exact saved provider and the filter revision it displayed.</summary>
        internal sealed class ModelVisibility
        {
            internal const int DefaultCount = 50;
            internal const int CatalogLimit = 16_384;
            private const int ManualLimit = 256, KnownLimit = 32_768, MaxFileBytes = 3 * 1024 * 1024;
            private sealed record Settings(int Version, string Scope, bool HideAll, string[] Shown, string[] Hidden, string[] Manual);
            private sealed record Source(string Identity, string? Digest);
            private static readonly JsonSerializerOptions Format = new(Json)
            {
                RespectRequiredConstructorParameters = true,
                RespectNullableAnnotations = true
            };

            private readonly FavoriteModels _owner;
            private readonly string _name;
            private Source _source;
            private Settings _settings;
            private string[] _local = [], _catalog = [];
            private Dictionary<string, string> _keys = new(StringComparer.Ordinal);
            private HashSet<string> _shown = new(StringComparer.Ordinal);
            private HashSet<string> _manual = new(StringComparer.Ordinal);
            internal IReadOnlyList<string> Models { get; private set; } = [];

            internal ModelVisibility(FavoriteModels owner)
            {
                _owner = owner;
                _name = "model-visibility-" + owner._route + ".json";
                lock (owner._host._settingsLock)
                {
                    var secrets = owner.Check();
                    _source = Inspect(out var bytes);
                    try
                    {
                        _settings = bytes == null ? Defaults([]) :
                            JsonSerializer.Deserialize<Settings>(bytes, Format) ?? throw new JsonException();
                        Validate(_settings, secrets);
                    }
                    catch (JsonException)
                    {
                        throw new InvalidDataException("This provider’s model visibility file contains invalid or sensitive data.");
                    }
                }
                Rebuild();
            }

            internal bool IsHidden(string id) => _keys.TryGetValue(id, out var key) && !_shown.Contains(key);
            internal bool IsManual(string id) => _manual.Contains(id);

            internal void Populate(IEnumerable<string> local, IReadOnlyList<string> catalog)
            {
                if (catalog.Count > CatalogLimit)
                    throw new InvalidDataException("This catalog exceeds 16,384 models. Enter an exact model ID instead.");
                var approved = _owner.Candidates(catalog);
                var known = _owner.Candidates(local);
                if (catalog.Count > 0 && approved.Length == 0)
                    throw new InvalidDataException("The provider returned no usable model IDs.");
                _catalog = approved;
                _local = known;
                Rebuild();
            }

            // The provider returns IDs only. The first 50 are the default shown set.
            // Remember prior decisions when the list is reordered or a model temporarily disappears.
            private void Rebuild()
            {
                var defaults = _catalog.Take(DefaultCount).Concat(_local).Concat(_settings.Manual)
                    .ToHashSet(StringComparer.Ordinal);
                _manual = _settings.Manual.ToHashSet(StringComparer.Ordinal);
                var ids = _settings.Manual.Concat(_local).Concat(_catalog).Distinct(StringComparer.Ordinal).ToArray();
                var hidden = _settings.Hidden.ToHashSet(StringComparer.Ordinal);
                _shown = _settings.Shown.ToHashSet(StringComparer.Ordinal);
                var keys = new Dictionary<string, string>(ids.Length, StringComparer.Ordinal);
                foreach (var id in ids)
                {
                    if (!_keys.TryGetValue(id, out var key)) key = Key(id);
                    keys.Add(id, key);
                    if (!_settings.HideAll && !hidden.Contains(key) && defaults.Contains(id)) _shown.Add(key);
                }
                _keys = keys;
                Models = Array.AsReadOnly(ids);
            }

            internal void Set(string id, bool visible)
            {
                if (!_keys.TryGetValue(id, out var key)) throw Stale();
                var shown = new HashSet<string>(_shown, StringComparer.Ordinal);
                if (visible) shown.Add(key);
                else shown.Remove(key);
                Save(shown, _settings.Manual, shown.Count == 0);
            }

            internal void SetAll(bool visible)
            {
                // A picker opened offline has only local IDs. Keep this command useful
                // for previously reviewed catalogs without asking the provider again.
                HashSet<string> shown = visible ? _shown.Concat(_settings.Hidden).Concat(_keys.Values).ToHashSet(StringComparer.Ordinal) : [];
                Save(shown, _settings.Manual, !visible);
            }

            internal void Reset() => Commit(Defaults(_settings.Manual));

            internal void Add(string id)
            {
                _owner.CheckSelection(id);
                if (_manual.Count >= ManualLimit)
                    throw new InvalidOperationException("Remove a manual model ID first. This provider holds up to 256.");
                if (_manual.Contains(id)) throw new InvalidOperationException("That manual model ID already exists.");
                var shown = new HashSet<string>(_shown, StringComparer.Ordinal) { Key(id) };
                Save(shown, [.. _settings.Manual, id], false);
            }

            internal void Remove(string id)
            {
                if (!_manual.Contains(id)) throw Stale();
                var key = Key(id);
                var shown = new HashSet<string>(_shown, StringComparer.Ordinal);
                shown.Remove(key);
                Save(shown, [.. _settings.Manual.Where(item => item != id)], _settings.HideAll, key);
            }

            private string Key(string id) =>
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_owner._route + "\n" + id)));

            private Settings Defaults(string[] manual) => new(1, _owner._route, false, [], [], manual);

            private void Save(HashSet<string> shown, string[] manual, bool hideAll, string? forget = null)
            {
                var hidden = _settings.Hidden.Concat(_settings.Shown).Concat(_keys.Values)
                    .Where(key => key != forget).Except(shown, StringComparer.Ordinal).ToArray();
                if (shown.Count + hidden.Length > KnownLimit)
                    throw new InvalidOperationException("Reset visibility before storing more model choices.");
                Commit(new(1, _owner._route, hideAll, [.. shown], hidden, manual));
            }

            private void Validate(Settings settings, string[] secrets)
            {
                if (settings.Scope != _owner._route) throw new JsonException();
                if (settings is not { Version: 1, Shown: not null, Hidden: not null, Manual: not null } ||
                    settings.HideAll && settings.Shown.Length != 0 ||
                    settings.Manual.Length > ManualLimit || settings.Manual.Distinct().Count() != settings.Manual.Length ||
                    settings.Manual.Any(id => !Safe(id, secrets))) throw new JsonException();
                var all = settings.Shown.Concat(settings.Hidden);
                int count = settings.Shown.Length + settings.Hidden.Length;
                if (count > KnownLimit || all.Distinct().Count() != count ||
                    all.Any(key => key is not { Length: 64 } || !key.All(char.IsAsciiHexDigitUpper)))
                    throw new JsonException();
            }

            private Source Inspect(out byte[]? bytes)
            {
                var files = _owner._files;
                var identity = LibraryIdentity.Capture(files, [_name]);
                bytes = LibraryIdentity.Exists(files.Resolve(_name)) ? files.ReadBytes(_name, MaxFileBytes) : null;
                if (identity != LibraryIdentity.Capture(files, [_name])) throw Stale();
                return new(identity, bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes)));
            }

            private void Commit(Settings next)
            {
                lock (_owner._host._settingsLock)
                {
                    var files = _owner._files;
                    Verify();
                    var path = files.Resolve("settings.lock");
                    if (LibraryIdentity.Exists(path) && !FileAccessPolicy.IsRegular(path)) throw Stale();
                    using var lease = _owner._host.Profile.LockSettings();
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(next, Format);
                    if (bytes.Length > MaxFileBytes) throw new InvalidDataException("The model visibility file is too large.");
                    files.WriteAtomic(_name, bytes, _source.Digest != null,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite, Verify);
                    var current = Inspect(out _);
                    if (current.Digest != Convert.ToHexString(SHA256.HashData(bytes))) throw Stale();
                    _source = current;
                    _settings = next;
                    Rebuild();
                }

                void Verify()
                {
                    var secrets = _owner.Check();
                    if (Inspect(out _) != _source) throw Stale();
                    try { Validate(next, secrets); }
                    catch (JsonException) { throw Unsafe(); }
                }
            }

            private static InvalidOperationException Stale() =>
                new("The model visibility list changed. Reopen the picker to edit the current list.");
        }
    }
}
