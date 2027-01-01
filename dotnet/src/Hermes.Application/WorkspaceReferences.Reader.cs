using System.Text;
using Hermes.Context;
using Hermes.Tools;

namespace Hermes.Application;

public static partial class WorkspaceReferences
{
    internal sealed partial class Reader
    {
        private readonly FileAccessPolicy _scope;
        private readonly string? _session;
        private readonly int _window, _input;
        private readonly string[] _secrets;
        private readonly CancellationToken _token;
        private int _remaining = 8 * 1024 * 1024;

        private static readonly HashSet<string> PrivateNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "AppData", "Application Support", "Keychains", "Keychain", "Cookies", "Login Data", "Local State",
            "authorization", "authorized_keys", "known_hosts", "ssh", "ssh_host_keys", "gnupg", "gpg",
            "secrets", "credentials", "credentials.db", "passwords", "password-store", "keys", "tokens",
            "HermesDotNet", "composer-pastes", "state.db", "conversations.db", "routines.db"
        };
        private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".env", ".pem", ".key", ".p12", ".pfx", ".jks", ".kdbx", ".keystore", ".ppk", ".gpg", ".asc",
            ".mdb", ".kdb", ".p8", ".cer", ".crt", ".der"
        };

        internal Reader(string? session, string workspace, string profiles, Preferences settings,
            string[] secrets, CancellationToken token)
        {
            _session = session;
            _window = settings.ContextWindow;
            _input = _window - settings.OutputTokens;
            _secrets = secrets;
            _token = token;
            if (workspace.StartsWith(@"\\", StringComparison.Ordinal) || workspace.StartsWith("//", StringComparison.Ordinal) ||
                OperatingSystem.IsWindows() && workspace.Contains('~') ||
                workspace.Any(char.IsControl) || UnsafeText(workspace) || SecretRedactor.Redact(workspace, secrets) != workspace)
                throw InvalidPath();
            _scope = new(workspace, profiles);
            var root = _scope.Root;
            FileAccessPolicy.RejectLinkedAncestors(root);
            _scope.Resolve(".");
            if (!Directory.Exists(root) || LocalData(root)) throw InvalidPath();
            for (var entry = new DirectoryInfo(root); entry.Parent != null; entry = entry.Parent)
                if (Private(entry.Name)) throw InvalidPath();
        }

        private static bool LocalData(string absolute)
        {
            foreach (var dir in ProtectedRoots)
                if (string.Equals(absolute, dir, StringComparison.OrdinalIgnoreCase) ||
                    absolute.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static readonly string[] ProtectedRoots =
        [
            .. new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.Windows, Environment.SpecialFolder.System }
                .Select(s => Environment.GetFolderPath(s)).Where(p => p.Length != 0),
            .. OperatingSystem.IsWindows() ? Array.Empty<string>() : ["/proc", "/dev", "/sys", "/etc"]
        ];

        internal static bool UnsafeText(string value) =>
            value.Any(c => c is not ('\n' or '\r' or '\t') && FileAccessPolicy.UnsafeControl(c) ||
                c is >= '\u200b' and <= '\u200f' or '\u2060' or '\ufeff' or '\u2028' or '\u2029');

        private static bool Private(string name)
        {
            if (name.StartsWith('.') || FileAccessPolicy.IsRestricted(name) || PrivateNames.Contains(name) ||
                SqlitePreview.IsDatabase(name) || SqlitePreview.IsSidecar(name) ||
                ProtectedExtensions.Contains(Path.GetExtension(name))) return true;
            string stem = name.Split('.', 2)[0];
            return stem.Equals("credentials", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("secrets", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("passwords", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("auth", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".db-", StringComparison.OrdinalIgnoreCase) || name.Contains(".sqlite", StringComparison.OrdinalIgnoreCase);
        }

        private bool Eligible(string name) => !string.IsNullOrWhiteSpace(name) && !Private(name) &&
            name == name.Trim() && !name.EndsWith('.') && !name.Contains('~') && !UnsafeText(name) &&
            !name.Any(c => c is '\\' or '/' or ':' or '<' or '>' or '*' or '?' or '|' || char.IsControl(c)) &&
            !name.Contains('\ufffd') && SecretRedactor.Redact(name, _secrets) == name &&
            !SystemPromptBuilder.ContainsSuspiciousInstructions(name);

        private string Resolve(string raw, bool folder)
        {
            _token.ThrowIfCancellationRequested();
            if (raw.StartsWith('/') || raw.Contains('\\') || raw.Contains(':') || raw.Length > PathLimit)
                throw InvalidPath();
            if (raw.StartsWith("./", StringComparison.Ordinal)) raw = raw[2..];
            if (folder && raw.EndsWith('/')) raw = raw[..^1];
            if (folder && raw is "" or ".") return _scope.Resolve(".");
            var parts = raw.Split('/');
            if (parts.Length > 32 || !parts.All(Eligible)) throw InvalidPath();
            var full = _scope.Resolve(raw);
            if (LocalData(full) || folder && !Directory.Exists(full) || !folder && !FileAccessPolicy.IsRegular(full))
                throw new InvalidDataException("A selected file or folder is missing, protected or of the wrong kind.");
            if (!folder && Ignored(new FileInfo(full), Rules(Path.GetDirectoryName(full)!))) throw InvalidPath();
            return full;
        }

        private string Read(string path, Selection selection)
        {
            try { WorkspaceCandidate.CheckTarget(path, ""); }
            catch (InvalidDataException) { throw new InvalidDataException("Choose a UTF-8 text file for a workspace reference."); }
            string text;
            if (selection.StartLine is { } first)
                text = Range(path, first, selection.EndLine!.Value);
            else
            {
                var bytes = _scope.ReadBytes(path, Math.Min(PayloadLimit, _remaining));
                _remaining -= bytes.Length;
                text = FileAccessPolicy.Decode(bytes);
            }
            _token.ThrowIfCancellationRequested();
            if (UnsafeText(text) || SystemPromptBuilder.ContainsSuspiciousInstructions(text) ||
                SecretRedactor.Redact(text, _secrets) != text || text.StartsWith("%PDF-", StringComparison.Ordinal))
                throw new InvalidDataException("A selected excerpt contains unsafe data or possible credentials. Choose another range.");
            return text;
        }

        private string Range(string path, int first, int last)
        {
            if (!FileAccessPolicy.IsRegular(_scope.Resolve(path))) throw InvalidPath();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int line = 1, left = Math.Min(4 * 1024 * 1024, _remaining);
            bool cr = false;
            while (line <= last || cr)
            {
                _token.ThrowIfCancellationRequested();
                if (left == 0 && file.Position < file.Length)
                    throw new InvalidDataException("The selected line range exceeds the workspace scan limit.");
                int read = file.Read(buffer, 0, Math.Min(left, buffer.Length));
                left -= read;
                _remaining -= read;
                if (read == 0) break;
                for (int i = 0; i < read; i++)
                {
                    byte value = buffer[i];
                    bool second = cr && value == '\n';
                    int current = second ? line - 1 : line;
                    if (current > last)
                    {
                        cr = false;
                        break;
                    }
                    if (value == 0) throw InvalidPath();
                    if (current >= first)
                    {
                        if (output.Length >= PayloadLimit) throw TooLarge();
                        output.WriteByte(value);
                    }
                    cr = value == '\r';
                    if (cr || value == '\n' && !second) line++;
                }
            }
            if (output.Length == 0) throw new InvalidDataException("The selected line range is empty.");
            return FileAccessPolicy.Decode(output.GetBuffer().AsSpan(0, (int)output.Length));
        }
    }
}
