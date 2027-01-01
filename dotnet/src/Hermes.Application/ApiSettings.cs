using System.Security.Cryptography;
using System.Text;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    private ApiPin? _apiPin;

    /// <summary>Keep a running local API on the exact profile settings reviewed at start.</summary>
    public IDisposable PinApiSettings(Preferences expected, IReadOnlyCollection<string> apiSecrets)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(apiSecrets);
        lock (_settingsLock)
        {
            if (_apiPin != null)
                throw new InvalidOperationException("The local API is already running on this agent.");
            if (_settings with { LastSession = expected.LastSession } != expected)
                throw new InvalidOperationException("This agent changed. Review the API settings again.");
            if (apiSecrets.Count == 0 || apiSecrets.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("Supply separate API and enabled route secrets.", nameof(apiSecrets));
            var pin = new ApiPin(this, apiSecrets);
            pin.CheckSecrets(KnownSecrets(_settings, _temporaryKey));
            _apiPin = pin;
            return pin;
        }
    }

    private void CheckApiSettings(Preferences settings, string? temporaryKey)
    {
        if (_runningAutomations != 0 && (temporaryKey != null || _settings with { LastSession = settings.LastSession } != settings))
            throw new InvalidOperationException("Pause active goals and loops before changing this agent’s settings.");
        if (_apiPin != null && (temporaryKey != null || _settings with { LastSession = settings.LastSession } != settings))
            throw new InvalidOperationException("Stop the local API before changing this agent’s settings.");
    }

    private sealed class ApiPin(AgentHost owner, IReadOnlyCollection<string> apiSecrets) : IDisposable
    {
        private readonly byte[][] _protectedKeys = apiSecrets.Select(Hash).ToArray();

        private static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

        internal void CheckSecrets(IEnumerable<string> values)
        {
            foreach (var value in values)
            {
                var hash = Hash(value);
                if (_protectedKeys.Any(key => CryptographicOperations.FixedTimeEquals(hash, key)))
                    throw new InvalidOperationException("Use separate credentials for inference, the API and webhook routes.");
            }
        }

        public void Dispose()
        {
            lock (owner._settingsLock)
                if (owner._apiPin == this) owner._apiPin = null;
        }
    }
}
