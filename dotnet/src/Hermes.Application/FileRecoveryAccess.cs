using Hermes.Storage;
using Hermes.Tools;

namespace Hermes.Application;

public sealed partial class AgentHost
{
    // Do not open the database as an ordinary file to pin it. SessionStore checks the
    // connection's original file identity on both sides of each SQLite transaction.
    private sealed class RecoveryAccess : IDisposable
    {
        private readonly AgentHost _owner;
        private readonly Preferences _settings;
        private readonly string _leasePath;
        private readonly FileStream _lease;
        private readonly FileAccessPolicy.FileStamp _stamp;
        private readonly WorktreePins _home;
        private readonly WorktreePins _project;
        private readonly CancellationToken _token;
        internal RecoveryScope Scope { get; }
        internal string WorkspaceIdentity { get; } = "";
        private readonly FileAccessPolicy? _files;
        internal FileAccessPolicy Files => _files ?? throw new InvalidOperationException("Choose the original workspace.");

        internal RecoveryAccess(AgentHost owner, string session, bool project, CancellationToken token)
        {
            _owner = owner;
            _token = token;
            _home = new(token);
            _project = new(token);
            _leasePath = owner.LeasePath(session);
            try
            {
                token.ThrowIfCancellationRequested();
                var profile = owner.Profile;
                _home.BindRoot(profile.Home);
                string identity = _home.Fingerprint;
                _home.File(profile.SettingsPath, 1024 * 1024, optional: true);
                _settings = owner.Settings;
                var saved = profile.Load();
                if (_settings.Access != AccessMode.Ask || saved.Access != AccessMode.Ask ||
                    !_settings.Allows(Toolset.Files) || !saved.Allows(Toolset.Files))
                    throw new InvalidOperationException("File recovery requires Ask access and enabled file tools in this client and profile.");
                FileAccessPolicy.RejectLinkedAncestors(_leasePath);
                if (LibraryIdentity.Exists(_leasePath) && !FileAccessPolicy.IsRegular(_leasePath))
                    throw new IOException("Unable to verify this conversation's lease.");
                _lease = owner.Claim(session);
                _stamp = FileAccessPolicy.Stamp(_leasePath);
                _home.Bind(Path.GetDirectoryName(_leasePath)!);
                var selected = owner.Store.SelectPrivate(session, idOnly: true, exact: true);
                if (selected.Id != session || owner.Routines.IsRoutineSession(session) ||
                    owner.Store.ReadLiveBoundary(session) is not { Queued: false, Automatic: false })
                    throw new InvalidOperationException(FileRecoveryCommand.Hint);
                Scope = new(selected, identity);
                if (project)
                {
                    if (selected.Workspace is not { } path || !Path.IsPathFullyQualified(path) ||
                        path.Any(FileAccessPolicy.UnsafeControl))
                        throw new InvalidOperationException("Reopen the original workspace for this version.");
                    _files = new(path, Path.Combine(profile.Root, "profiles"));
                    _project.BindRoot(Files.Root);
                    Files.Resolve(".");
                    WorkspaceIdentity = _project.Fingerprint;
                }
                Verify();
            }
            catch
            {
                _lease?.Dispose();
                _project.Dispose();
                _home.Dispose();
                throw;
            }
        }

        // Safe inside the immediate writer. Never start a nested conversation transaction here.
        internal void Verify()
        {
            _token.ThrowIfCancellationRequested();
            _owner.Pause.EnsureRunning();
            lock (_owner._settingsLock)
                if (!ReferenceEquals(_owner._settings, _settings) || _owner._apiPin != null ||
                    _owner._localChat?.SessionId == Scope.Selected.Id)
                    throw new InvalidOperationException(FileRecoveryCommand.Hint);
            _home.Verify();
            _project.Verify();
            FileAccessPolicy.CheckPlanHandle(_lease.SafeFileHandle, _stamp);
            if (FileAccessPolicy.Stamp(_leasePath) != _stamp)
                throw new IOException("The conversation lease changed during review.");
            _token.ThrowIfCancellationRequested();
        }

        internal void RequireWorkspace(RecoveryMetadata row)
        {
            Verify();
            if (WorkspaceIdentity != row.WorkspaceIdentity)
                throw new InvalidOperationException("This version belongs to a different workspace. Reopen the original folder.");
        }

        public void Dispose()
        {
            _lease.Dispose();
            _project.Dispose();
            _home.Dispose();
        }
    }
}
