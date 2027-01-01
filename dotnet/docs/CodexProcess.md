# Isolated Codex process

Each account action and each new attended text chat requires a separate launch review. Check the operation, Hermes profile, model for a new chat, full executable path, SHA-256 digest and private state path. Declining the first launch creates no account directory. Hermes never runs a candidate to detect its version.

Approve only a trusted static Codex binary. **The approved process can use the account in this profile and the network**, including local services. Its network access has no destination allowlist. Model use can incur charges or consume account limits. The digest identifies the reviewed bytes. Verify the publisher separately.

## Requirements

Use an ordinary non-root Linux x64 or arm64 account with a private profile directory owned by that account and mode `0700`. Use a direct, absolute path to the native executable. Hermes rejects scripts, dynamically linked programs that require an interpreter, symbolic links, hard links, set-ID files, group or world writable binaries and images over 512 MiB. The executable must belong to this user or root.

The host needs a root-owned `/usr/bin/bwrap` that supports user, mount, IPC, PID and UTS namespaces, blocking nested user namespaces, descriptor mounts and JSON status. The process also requires Linux process descriptors, sealed memory files, mount identity checks, file locks and glibc spawn actions for closing unrelated descriptors. Policy that blocks user namespaces can prevent startup. Hermes refuses the launch if isolation cannot be established. There is no option to run with the normal CLI home or to bypass bubblewrap.

Hermes rereads the held executable after consent and checks its contents against the reviewed digest. It supplies sealed bytes to bubblewrap for a read-only private copy at `/usr/bin/codex`. Allow memory for both copies briefly during startup, plus the running process. Replacing the selected binary requires a new review.

## What the process receives

| Resource | Scope |
| --- | --- |
| Working directory and home | Empty, temporary `/work`, `/home/hermes` and `/tmp` |
| App-server state | One profile's `codex-app-server/state`, mounted read-write at `/data` as `CODEX_HOME` |
| Temporary state | Private temporary mounts for skills, plugins, sessions, memories, logs directory, shell snapshots and app-server scratch |
| Runtime | Private PID namespace and process view, minimal devices and fixed environment, no host executable search path |
| Network | The host network for approved use, system nameserver addresses and the single system CA bundle at `/etc/ssl/certs/ca-certificates.crt` |
| Communication | Standard input and output pipes. Standard error goes to the null device. |

The app-server controls its own file credentials. Hermes does not open or copy account credentials, inherit API keys, mount the user's CLI home, share a keychain or expose the workspace. The launcher checks names, ownership, file modes, size limits and physical identities. It keeps its profile ownership marker outside the mount. Copied roots, unexpected entries such as configuration files, links and foreign mounts block access. Use a new private profile rather than importing another account directory. Protect the entire profile. The app-server can retain its own installation data and SQLite databases, including diagnostics, between launches. A temporary thread does not imply erasure of the signed-in state or the local Hermes transcript.

The sandbox limits accidental access to host files. It relies on a trusted host, trusted executable and control of the local account. It is not a defense against a malicious administrator or an attacker already running as this user.

## Sessions and shutdown

Only one process can own the profile during review, use and shutdown. Another profile can operate independently. The launch uses a fixed stdio command with forced ChatGPT login, file credential storage, read-only execution settings and disabled tools. The [wire](CodexWire.md), [account](CodexAccount.md) and [thread](CodexThread.md) checks enforce the text-only protocol. A fresh chat has no previous thread, tools, attachments or ambient working tree.

Hermes rechecks the held process and state for sensitive requests. Closing input requests shutdown. If necessary Hermes terminates its exact supervisor using a process descriptor. Bubblewrap's parent-death handling and private PID namespace contain descendants. The profile remains locked until the sandbox releases its state descriptor. A timeout does not authorize another process to reuse a live account. After interruption, check account status before beginning a new operation.

## Offline checks

From the repository root, run the focused .NET 11 tests with one build node.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet test tests/Hermes.Codex.Tests/Hermes.Codex.Tests.csproj \
  -c Release -m:1 --disable-build-servers -warnaserror --filter FullyQualifiedName~CodexProcess
```

The process fixtures compile a temporary static stand-in with the system C compiler and run it inside a separate network namespace. They use synthetic files and no account. Linux integration cases require a static C runtime and working bubblewrap. The independent lock probe also requires the system `flock` and `true` utilities. Argument tests can run on other platforms. These checks cover isolation, stale approval, file substitution, competing clients, blocked pipes, cancellation, exit and descendant cleanup. They do not authenticate or make model requests.
