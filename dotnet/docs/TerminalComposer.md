# Compose a message in an external editor

Use `/prompt` or `/compose` at the idle prompt in a [private or connected chat](CLI.md). The editor runs on the computer where you started the CLI. Text following the command becomes the initial draft.

```text
/prompt Compare the two proposed migrations.
/compose
```

1. Write your message in the temporary Markdown file. Save it and exit the editor. Clear the file to cancel.
2. Check the message, destination and staged items in the terminal. Type `y` or `yes` to send one ordinary message. Press Enter to decline. `--yes` does not skip review.
3. In a private chat, [workspace references](TerminalReferences.md) need a separate approval of the expanded text. A gateway composition cannot expand workspace references. Connected prompts go to the gateway owner and can be visible to others with access to that chat.

The reviewed text always becomes message content. A first line of `/quit` or `/q clear` reaches the model literally. The usual model costs, permissions and tool approvals apply.

## Choose a foreground editor

Hermes uses `VISUAL`, then `EDITOR`, then `nano` on Linux and macOS or `notepad.exe` on Windows. Set a trusted local executable. For example, on Linux you can start a session with a specific editor.

```sh
VISUAL="nano -I" hermes-dotnet chat --workspace ./project
```

Use an absolute executable path or an executable name on `PATH`. Hermes skips relative search directories. Quote executable paths or individual arguments that contain spaces. Hermes appends the filename as one argument and starts the program directly in the private temporary directory. Shell substitutions, pipelines and shell fallback are unavailable.

For a graphical editor, use its wait option so the process exits only when you finish. The editor and its plugins run with your account's permissions and environment. They can have their own history, backup and synchronization settings.

## File format and safety

- Save UTF-8 with or without a byte order mark. The complete file, including the header, must fit in 64 KiB. Hermes converts CRLF to LF, removes lines beginning with `#!` in column one and trims surrounding whitespace. Ordinary Markdown headings remain.
- An empty message, editor failure, interrupted process, unreadable file or declined review sends nothing. Remove hidden controls or detected credentials before composing. Review the text yourself as credential detection is limited.
- The terminal checks the directory and file identities, rejects links and special files, and checks the exact saved bytes again after approval. On Linux and macOS the directory and file must belong to your account with no group or other access. A private regular file saved by atomic rename is accepted before review on those platforms. Windows editors must write in place. The command removes its temporary file and tries to remove the directory. Separate editor backups can remain.
- A saved desktop draft is never used as the seed or overwritten. A concurrent change to that draft or the conversation can cancel submission. Pending files and staged skill instructions survive a cancelled edit. Resolve a pending `/draft` or [queued input](TerminalQueue.md) first.
- This command requires an interactive terminal. One-shot prompts and piped text cannot launch the editor. Finish the current turn before composing. The separate `local chat` GGUF console does not offer these commands.

Linux testing used plain and full-screen pseudo-terminals, GNU nano, Vim, a local editor fixture and a loopback model endpoint. Windows and macOS editor integration remains unverified.
