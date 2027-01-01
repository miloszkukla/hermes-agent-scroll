using Hermes.Messaging;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    public PlatformControls Platforms => new(Path.Combine(Profile.Home, "messaging.db"), Settings.Transcription);
}
