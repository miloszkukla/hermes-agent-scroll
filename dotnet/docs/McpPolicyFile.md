# Saving MCP permissions

Use `/mcp manage` in an idle private chat with Ask access. The manager reads the current native profile. Opening it does not start a server, connect to a URL or create a missing `mcp.json`. A separately approved inspection of one server can run a program or connect to a service. That approval does not grant permission to save.

Review the profile, server and exact changes in the save request. Accepting updates that profile's `mcp.json` for future turns. Running turns keep the tools they already have. Reopen the manager to make another change. If there is no configuration, use the profile's connection editor to set one up first.

## What the save checks

- The manager holds the reviewed directories and files open. It checks the physical identities of the profile and its ancestors, plus the identity and complete bytes of `settings.json` and `mcp.json`. Missing files must stay missing. Replacing a file with an identical copy invalidates the review. So can an ordinary change to profile settings from another window.
- Both files must be regular files without extra hard links. Symlinks, reparse points, pipes and devices are refused. The manager accepts strict UTF-8 with an optional leading UTF-8 byte order mark. The limits are 1 MiB for settings and 256 KiB for MCP, including the mark. A saved MCP file keeps the original choice of mark.
- Saving takes the same `settings.lock` as the normal connection editor. It writes and flushes the approved candidate to a new sibling, verifies the staged bytes, rechecks permission and confirms the files still match. Cancellation before publication abandons the edit. A cancellation that arrives after the final check may be too late.
- Publication uses a same-directory atomic exchange on Linux and macOS or file replacement with a backup on Windows. The new Unix file starts with owner-only permissions. Windows uses the profile's filesystem permissions. No direct overwrite fallback runs on an unsupported filesystem.

## A conflict or interrupted update

For a conflict before publication, reopen the manager and review the current configuration. Do not retry an old approval. A busy settings writer can also cause refusal.

The writer checks both names after replacement. It attempts rollback only while the current file still matches its candidate and the displaced file matches the reviewed original. If it cannot verify those conditions, it leaves the independent revision in place and reports a generated `.hermes-mcp-….tmp` filename for inspection. A crash may also leave a temporary file. Treat it as sensitive. Stop editing the profile, inspect the files privately, determine which revision is intended, and keep a safe copy before cleaning up. The manager never automatically imports or promotes a leftover file.

The lock coordinates cooperating local clients. An editor ignoring the lock can change a file between a check and a filesystem operation, including during rollback or cleanup. A concurrent reader may see the new file before a rollback. A process with write access to the profile can also edit it again after confirmation. Use a private local profile and avoid concurrent external edits. Atomic replacement does not guarantee recovery after power loss.
