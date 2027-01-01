using Hermes.Storage;

namespace Hermes.Migration;

internal sealed partial class MigrationSource
{
    private void CopyDatabase()
    {
        if (InSource(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("The system temporary directory must be outside the source home.");
        _source.Resolve("state.db-journal");
        _source.Resolve("state.db-wal");
        _snapshot = HermesSnapshot.Capture(_source.Resolve("state.db"), _token);
        Include("state.db", _snapshot.MainHash);
        if (_snapshot.WalHash != null)
            Include("state.db-wal", _snapshot.WalHash);
    }
}
