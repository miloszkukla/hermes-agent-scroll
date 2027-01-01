# Recovering interrupted local operations

## If you are upgrading

Close every Hermes desktop window, terminal, gateway and background service that uses this profile. Wait for any detached provider calls or file writes to exit. If you need a rollback copy, save the whole profile directory privately while it is closed. Use the same current build for every client before reopening the profile.

The first new client opens a version-one native conversation database and upgrades it to version two. Older builds cannot reopen the upgraded database. Mixed versions are unsupported. Existing conversations, drafts and usage remain intact. [Portable backups](Backup.md) from both versions restore to a fresh profile without operation ownership.

If an old worker, side job or write still appears active, inspect the selected profile from the new CLI.

```sh
hermes-dotnet -p work sessions recover-legacy status
hermes-dotnet -p work sessions recover-legacy status --json
```

Replace `work` with your profile name. The counts cover private and API-owned operations within that profile. A side job and its provider slot can describe the same request. The command displays counts without prompts, findings or proposed file contents.

After verifying that **all older clients and their work have stopped**, use an interactive terminal.

```sh
hermes-dotnet -p work sessions recover-legacy interrupt
```

Read the counts again and confirm only if they match what you expect. The command ignores `--yes` and requires interactive approval. A changed set requires another review. The decision marks the reviewed workers and side jobs interrupted and releases their legacy execution slots. It retains interrupted [write proposals](WriteInboxStorage.md) so you can inspect the files and dismiss each record. It never repeats a request, publishes a proposal or undoes a file change. Check possible provider charges before starting another request.

## How current clients detect an exit

Keep `conversations.db` and its `.hermes-live-…` neighbors together on a private local filesystem with reliable file locking. Each owner has an exclusive kernel lock. A provider call and a library publication have their own locks so closing the chat store cannot release a still-running operation. Markers contain random identifiers and file identity data, with no prompts or credentials.

The next relevant lookup or admission checks the original file against the registration in SQLite. An exact unlocked marker permits recovery. Live locks take precedence even when clients have different Linux runtime directories. Completed operations release unused markers, and reopening the database checks a bounded set of leftovers.

**Do not delete, replace or copy marker files to force a release.** An absent, changed, linked or unreadable marker keeps the operation busy. The legacy command cannot override that protection. If this happens, close all clients and check that the original profile directory and permissions are intact. Keep any damaged profile for inspection. You can [restore a known-good portable backup](Backup.md) to a fresh profile and inspect the old workspace separately.

The [Linux client lifetime check](ClientLifetimes.md) exercises orderly shutdown and forced process exit with separate runtime directories and a disposable profile.
