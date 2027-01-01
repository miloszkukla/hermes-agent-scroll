# Verification

The source target was [Hermes Agent on main at 3adeaf6](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e). See the [coverage guide](Port.md) for implemented features and exclusions.

## Release results

The clean Linux x64 build used .NET SDK 11.0.101, runtime 11.0.1 and Avalonia 12.1.6. Restore and compilation ran with warnings treated as errors. All **2,950 tests** passed in **27 test projects**, including both optional gateway checks. There were no skipped tests or build warnings. Counts come from the individual Release TRX reports. Each data-driven case counts as one test.

| Test area | Passed | Test area | Passed | Test area | Passed |
| --- | ---: | --- | ---: | --- | ---: |
| A2A | 53 | Gateway | 145 | Runtime | 124 |
| Application | 203 | History | 92 | Server | 143 |
| Audio | 19 | Images | 67 | SessionServer | 47 |
| Backup | 59 | Learning | 107 | SkillHub | 65 |
| Board | 25 | Mcp | 40 | Speech | 77 |
| Cli | 184 | Messaging | 320 | Starmap | 31 |
| Code | 55 | Migration | 123 | Storage | 46 |
| Context | 124 | Portal | 78 | Tools | 348 |
| Desktop | 95 | Routines | 162 | Web | 118 |

## Reproduce from source

Use a .NET 11 SDK and a working NuGet package source. Run these commands from the directory with `Hermes.slnx`. The optional switch `-m:1` keeps MSBuild concurrency low.

```sh
dotnet restore Hermes.slnx -p:Configuration=Release -warnaserror -m:1
dotnet build Hermes.slnx -c Release --no-restore -warnaserror -m:1
dotnet test Hermes.slnx -c Release --no-build -m:1 --logger "trx;LogFileName=release.trx"
```

The regular test run uses isolated profiles, synthetic data and local transports. It skips two Python gateway checks unless configured below. Optional Python tool tests use `HERMES_TEST_PYTHON` or `/usr/bin/python3` on Linux. Symlink and IPv6 checks depend on the platform. Some tests start local processes or bind to random loopback ports.

To check the built CLI and desktop installation without a provider account, run the following command. Supply the executable of an extracted package to check that package instead. On Windows include the `.exe` suffix. This script uses the SDK and a short-lived .NET test server. It verifies streaming, restarts the CLI to continue the same session, checks the transcript export and discovers the matching desktop executable without opening a window.

```sh
dotnet run --file scripts/Smoke.cs -- src/Hermes.Cli/bin/Release/net11.0/hermes-dotnet
```

### Original gateway integration

These are optional developer checks. The native application itself does not need a Python installation. On Linux, supply a clean, trusted upstream checkout at the pinned revision and its prepared Python virtual environment with Hermes gateway dependencies. Do not point the check at a checkout containing credentials. The script starts a disposable process under your account. Its independent data directory and environment are for test isolation and do not provide an OS sandbox.

```sh
dotnet run --file scripts/CheckGateway.cs -- /path/to/clean/hermes /path/to/venv/bin/python
```

Add `--all` to run the full suite with the same fixture. The script generates a temporary profile and a second group member, serves a deterministic response over loopback, checks the owner PID and profile, runs the tests and cleans up its own child processes and temporary files. It writes `TestResults/gateway.trx` in each tested project, replacing any earlier report with that name. It does not install dependencies.

Alternatively, set `TEST_HERMES_EXECUTABLE` and `TEST_GROUP_EXECUTABLE` to separate isolated launchers before `dotnet test`. Each launcher must support `gateway attach --json` and return a one-use ticket. The group fixture needs two eligible local profiles. The test provider must answer “Gateway answered successfully.” The direct test creates and archives a chat. The group test creates and disbands a room. Never point them at your usual profile, an external service or a paid provider.

### Inspect the UI

Set `DESKTOP_TEST_ARTIFACTS` to an empty directory and run `dotnet test tests/Hermes.Desktop.Tests -c Release --no-build` to capture Avalonia headless Skia frames. The images in these guides use generated sample conversations and disposable profiles.

For interactive inspection on a trusted machine, build Debug and set `XAML_MCP=1` only for that process. Use a disposable `--home` and a synthetic provider. An attached debugger can inspect and change UI state. Release packages exclude XamlMcp.

```sh
XAML_MCP=1 dotnet run --project src/Hermes.Desktop -- --home /path/to/disposable/profile-root
```

## Additional checks performed

- **Linux desktop** — Ran actual Avalonia windows on an isolated X11 display with a loopback streaming provider. Used XamlMcp to test composing, file approval and undo. The file appeared only after approval and was removed by the approved undo. The inspected interactions reported no binding failures. A private D-Bus status notifier received the tray icon and five actions. The inbox opened from the menu and an active dialog took precedence over Quit.
- **Recovery** — Terminated a desktop process with a pending turn, reopened the same profile and verified the held prompt stayed unsent until an explicit resume. Separately terminated the native gateway process after a queued image received an acknowledgement. The restarted owner preserved the caption and bytes and delivered them once after resume.
- **Gateway** — Connected the Avalonia client to the original Python CLI and verified streamed replies, canonical history and group messages. Used local OpenSSH and an isolated SSH daemon with disposable keys for both native and original gateways. Unknown and changed host keys were rejected. Reconnect acquired a fresh grant, restored the session and left the owner running. Cancelling an IPv6 loopback upgrade closed its channel and both child processes.
- **Data and services** — Exercised Python-to-native SQLite migration and export with paired tool calls, local HTTP and WebSocket requests, peer tasks, signed webhook retries, and MCP over stdio and HTTP. Messaging and external provider tests use test servers, protocol fixtures or simulated responses.

## Package checks and limits

| Build | Checks |
| --- | --- |
| Linux x64 | Extracted both self-contained applications, exercised the CLI against an isolated streaming fixture and launched the native Avalonia desktop on X11. |
| Windows x64 | Cross-published a ZIP and checked PE x64 launchers, runtime metadata, native libraries and documentation. No Windows execution. |
| macOS arm64 | Cross-published a tar archive and checked the Mach-O arm64 executables, executable permissions, application bundle, property list, icon, runtime and native libraries. No macOS execution. |

The binary archives contain both clients, guides and license notices. They have no developer signing certificate, installer, updater or macOS notarization. Release output was checked for debug symbols and XamlMcp. Use the SHA-256 manifest supplied with the archives to check their integrity.

No live provider accounts, production gateways or real message recipients were used. Physical audio hardware, cloud credentials, external service policies and platform signing were not validated. Integration checks verify the specific workflows described here. They do not establish full compatibility with every upstream command, extension, adapter or hosted service.
