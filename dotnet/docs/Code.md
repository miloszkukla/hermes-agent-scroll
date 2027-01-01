# Local Python execution

`execute_code` is optional and disabled by default. It runs one Python script after you review the source and give permission.

**Only approve code you trust.** The script runs under your operating-system account. It can read or change files outside your project, contact the network and start other programs. A temporary folder and a limited environment do not sandbox Python. Review direct file access, imports, network requests and subprocesses as carefully as shell commands.

## Enable the tool

1. Install a trusted Python 3 interpreter outside your workspace and Hermes profile tree. Use an absolute path, including the `.exe` suffix on Windows. The interpreter must be a regular executable. On Unix, it must have no group or public write permission.
2. Open **Settings → Behavior** and select **Offer local Python execution to the agent**. Enter the interpreter path, timeout and callback limit. Save the settings.
3. Select a local project, choose **Ask** mode and enable the **Terminal** toolset. The tool is unavailable in Docker or SSH mode, chat-only, read-only, workspace-only and unattended turns.

The CLI supports the same profile setting. This example uses a Linux system interpreter.

```sh
hermes-dotnet config set code '{"interpreter":"/usr/bin/python3","timeoutSeconds":60,"maxToolCalls":10}'
hermes-dotnet tools --workspace ./project
hermes-dotnet chat --workspace ./project --access ask
```

Run `hermes-dotnet config unset code` or clear the desktop checkbox to turn the feature off. A missing or null `code` entry in `settings.json` also disables it.

| Setting | Default | Accepted values |
| --- | --- | --- |
| `interpreter` | Required | Absolute local path |
| `timeoutSeconds` | 300 | 1–600 seconds |
| `maxToolCalls` | 50 | 0–50 callbacks per script |

Zero disables the callback functions. Direct Python operations still have the permissions of your account.

## Review a script

Each approval shows the executable, project, enabled callbacks, limits and complete script. Check the resolved interpreter path, especially when using a link such as `/usr/bin/python3`. Hermes rechecks the interpreter after approval. Declining prevents launch.

Ask the agent to read the first four lines of a project's README through `execute_code`. The following example uses the normal workspace reader.

```python
from hermes_tools import read_file

result = read_file("README.md", limit=4)
print(result.get("content", result.get("error", "No text returned")))
```

Every invocation gets a fresh interpreter, temporary home and working directory. The working directory differs from the selected project. Use the callbacks for project-relative paths. Python starts with `-I -S -B -u -X utf8` and a small environment. The runner omits inherited API keys, Python startup settings and site packages. Use standard library imports. Input is noninteractive. Print the result to return it to the agent. Variables and temporary files are not retained between calls. The optional `reset` flag is accepted for compatibility.

## Tool callbacks

The `hermes_tools` module includes only the following functions enabled in the current turn. Every call goes through Hermes's normal dispatcher. Approving Python leaves callback permissions unchanged.

| Function | Behavior |
| --- | --- |
| `read_file` | Read within the selected project with the usual file and size checks. |
| `search_files` | Search project files or content. |
| `write_file` | Request a separate approval to write. Read an existing file before replacing it. |
| `patch` | Request a separate approval for exact replacements or a complete patch. |
| `terminal` | Request a foreground command. Background jobs and interactive terminals are unavailable. |
| `web_search` | Use the configured search service when enabled. |
| `web_extract` | Extract page text through the configured web tool. |

Callbacks return dictionaries. Inspect `error` before continuing. Independent helper functions include `json_parse(text)`, `shell_quote(value)` for POSIX shell strings and `retry(fn, max_attempts=3, delay=2)` for exceptions. Avoid retrying actions that may already have changed state.

Hermes sends requests over pipes belonging to the interpreter. It validates function names, arguments, grants and budgets in C#. The bridge opens no listening socket. Threads share one serialized callback channel. A script cannot use callbacks for interactive input, cross-profile changes, background jobs, nested Python, memory, skills or arbitrary MCP tools.

## Limits and cleanup

- Source and each callback request are limited to 64 KiB. Each reply is limited to 512 KiB, with up to 4 MiB of callback results per script. Attachments are excluded. Refused and failed tool calls count toward the dispatch limit. Repeated malformed or excess requests can end a run.
- The result records `status`, `output`, `stderr`, `exit_code`, duration, callback names, counts and errors. Standard output retains up to 50,000 input bytes and diagnostics up to 10,000. Larger streams keep the beginning and end with a truncation marker. Excess output is discarded. Avoid printing sensitive data. Automatic masking cannot recognize all secrets.
- The timeout includes time spent waiting for callback approval. Cancelling or timing out attempts to terminate the interpreter and its children and remove the temporary folder. Detached processes may survive. Confirm the state of completed operations before retrying.
- Approved file-tool edits use the conversation's normal checkpoints when enabled. Direct Python changes, shell commands and external requests have no automatic rollback.

## Offline verification

Run `dotnet test tests/Hermes.Code.Tests/Hermes.Code.Tests.csproj` from the repository root. The suite uses temporary projects and synthetic web responses. On Linux, interpreter tests use `/usr/bin/python3` by default. Set `HERMES_TEST_PYTHON` to an absolute, trusted interpreter path on other systems or to override this default. Interpreter-dependent tests are skipped if the executable is unavailable.
