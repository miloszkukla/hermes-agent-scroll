# Attach a workspace image

In a private chat, type `/image PATH` on its own line. Hermes adds a snapshot to the current draft. The command doesn't start a conversation, contact a provider or download anything.

1. Choose the project folder in the desktop app or start an attended terminal with `hermes-dotnet chat --workspace . --vision`. To send the image later, use a model that accepts images and enable vision.
2. Enter one of the forms below. Use a relative path from that folder or an absolute path inside it.
3. Check the name, dimensions and size. In Avalonia, select the attachment to preview it. Your saved caption and earlier attachments stay in the draft.
4. Type a separate prompt when you're ready to send. To discard the image, remove its attachment in the desktop composer. In the terminal, `/detach` clears all staged files.

```text
/image diagrams/overview.png
/image "photos/first test.jpg"
/image 'photos/first test.jpg'
/image photos/first\ test.jpg
```

## What can be attached

- One static PNG, JPEG, GIF or WebP per command, with matching file extension and contents. A draft can hold five files total.
- Both the source and the resulting PNG must fit in 5 MiB. The limit is 4,096 pixels on either side and 4,194,304 pixels total. Animated, incomplete and oversized images are refused.
- Only a regular file in the selected workspace is eligible. The same protections as [workspace references](WorkspaceReferences.md) exclude hidden and ignored files, protected names, profile data, parent traversal and links. Hermes checks the selected file and directory identities again after decoding.
- Quotes enclose the entire path. Leave out prompt text, URLs, network paths, shell expressions and home-directory shortcuts. There is no shell or environment expansion.

Hermes decodes the pixels and saves them as PNG, dropping original metadata and trailing data. For example, `photos/first test.jpg` becomes `first test.png`. Later edits to the source file do not change the staged image. Check the preview for sensitive content visible in the pixels.

## Drafts, queues and privacy

Run the command directly in the idle private composer. It is unavailable from a connected client, a standalone local-model session, a busy or shared chat, batch input or an unattended terminal. Terminal `--yes` cannot authorize a file read. A restored command, history retry, queued command or steering request cannot open a new file. Clear any restored command before entering it again. A refusal keeps existing attachments intact.

Avalonia can retain unsent attachment bytes in local draft storage. The [terminal](TerminalClipboard.md#paste-an-image) keeps unsent files in memory for their original chat until exit. Sending or explicitly queueing a normal message with the staged image follows the [usual attachment rules](CLI.md). Its bytes can be stored in the profile and sent to the configured model when that message runs.

This follows the [upstream command](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_session_tools.py#L244-L267) for staging a local image. Native clients require an explicit workspace and one unambiguous path. They omit the [upstream path expansions](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_terminal_input.py#L86-L127) for environment variables, home directories and file URLs.
