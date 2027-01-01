# Terminal clipboard

In a local interactive [private chat](CLI.md), type `/copy` to copy the latest assistant reply, or `/paste` to stage a clipboard image. Both commands require an idle prompt. Neither command starts a model turn.

## Copy a reply

| Command | Result |
| --- | --- |
| `/copy` | Select the latest assistant reply with copyable text, skipping failed-turn notices. |
| `/copy 2` | Select the second assistant response from the start of this chat. |

The number counts assistant responses, including ones with no copyable text. If the selected response is empty or unavailable, the clipboard stays unchanged. Hermes copies the [selected response text](ResponseSelection.md) up to 1 MiB in UTF-8. Markdown, spacing and line breaks are preserved. Terminal styling, hidden reasoning, tool output and attachment bytes are excluded.

**Review the reply for sensitive information before copying.** A reply may include credentials or personal data. Other applications, clipboard history and system synchronization services may keep the copied text.

## Paste an image

1. Start `hermes-dotnet chat --vision` with an image-capable model, or enable vision in the profile.
2. Copy an image that offers PNG data. At the idle chat prompt, type `/paste` and press Enter.
3. Check the displayed attachment name, size and count. Type a message to send it, or use `/detach` to remove all staged files.

Hermes reads one PNG. It decodes the pixels and re-encodes them as `clipboard.png`, discarding source metadata and trailing data. Both the input and normalized image must fit within 5 MiB. The maximum dimensions are 4,096 pixels per side and 4,194,304 pixels total. Animated images are unsupported. The draft can hold up to five attachments in all. A failed paste leaves the previous attachments intact.

An unsent image stays in terminal memory. Switching from an existing chat parks its staged files there. Resume that same chat and use `/draft` to restore them. A new chat with no saved identity requires sending or detaching pending files before switching. Exiting forgets unsent, unqueued items.

Sending or explicitly queueing a message uses the normal [attachment and queue rules](CLI.md). The message and image can be stored in the profile, and sending makes them available to the selected provider. An idle `/q TEXT` with an empty queue sends immediately. Restoring a staged file or resuming queued work uses the stored image and never reads the clipboard again.

## Local desktop requirements

| Platform | Clipboard interface |
| --- | --- |
| Linux, X11 | System `/usr/bin/xclip` and a local numbered display such as `:0` or `:0.0`. |
| Linux, Wayland | System `/usr/bin/wl-copy` and `/usr/bin/wl-paste` from the wl-clipboard package, with a local Wayland socket. |
| Windows | Native Unicode clipboard text and the registered `PNG` clipboard format. |
| macOS | System pasteboard text and `public.png` image data. |

Some image applications offer only bitmap, TIFF or file-reference formats. Save the image and use `/attach PATH` if PNG is unavailable. Text pasted with the terminal’s usual shortcut remains ordinary editor input.

On Linux, Hermes checks fixed system executables, passes text through a pipe and supplies only the local display settings and locale. It never searches `PATH`, invokes a shell, sends terminal clipboard escape sequences or stores a clipboard image in a temporary file. The desktop selection owner can remain active after copying, as required by the local clipboard protocol.

Controls entered through scripts, redirected streams, `--yes`, bracketed paste, queues, restored steering, gateway chats and the separate local model terminal cannot operate the clipboard. Recognized remote sessions including SSH, WSL and Windows Remote Desktop are refused. Detection depends on the operating system and session environment. Use these commands only on a trusted local desktop. If an operation times out, inspect the clipboard before retrying.

This implements the [pinned main terminal commands](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/cli_commands_session_tools.py#L196-L242) with explicit local clipboard access.
