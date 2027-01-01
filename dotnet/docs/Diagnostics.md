# Local version and diagnostics

Use `/version` or `/v` for the short version report. It shows the shared Hermes application version, the running .NET version, the operating system family and the process architecture. The application version comes from numeric assembly metadata. It excludes branch names, commit IDs, build paths and release labels.

Use `/debug` for the same report plus a snapshot of the current client's in-memory settings. A connected chat omits the settings section and marks it unavailable. In Avalonia, you can also use **Ctrl+K → Local diagnostics** or **About Hermes**. The command displays the summary locally. It makes no provider request, sends no telemetry and uploads nothing.

| Field | What you can infer |
| --- | --- |
| Access | The configured mode is Ask, Read only or Chat only. |
| Default workspace and primary model | Each is marked set or unset. The report does not verify the folder or test the model. |
| Tool groups | The number enabled in settings. Actual availability also depends on access, platform and the active conversation. |
| Fallback routes | The number of configured alternatives, from zero to three. |
| Optional settings | The number of configured sections for a separate worker route, voice input, voice output, images, code execution or an alternate terminal. |
| Context capacity and response limit | Broad token ranges for configuration limits. These are independent of current token usage. |
| Turn limit | The range containing the configured maximum number of rounds. |

An unsupported setting is shown as `unknown`. If settings are unavailable, the version report still works. A configuration count does not establish that a connection works or a credential exists.

## What stays private

The summary uses a fixed list of fields. It omits profile and account names, paths, URLs, credentials, provider and model names, tool identifiers, custom keys, instructions, messages, drafts and log text. Building the summary does not open a workspace, read logs or a session database, inspect environment variable values or run external commands. The version and platform can still identify a build or platform family. Review the report before copying it into a support request.

The pinned [upstream summary](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/debug_summary.py) also collects configuration key shapes, selected component names and aggregate log counts for a sharing workflow. The native command has no log scanner or sharing destination.
