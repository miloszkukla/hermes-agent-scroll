# Terminal skins

At the idle prompt, enter `/skin` to see the current selection and all nine palettes. Try `/skin slate` for a dark terminal or `/skin daylight` for a light one. The next editor frame uses your choice. In the full editor, Tab after `/skin ` completes a name. Tab and Shift+Tab cycle through matching names.

| Name | Colors | Prompt |
| --- | --- | --- |
| `default` | Classic Hermes gold | ❯ |
| `ares` | Crimson and bronze | ⚔ |
| `mono` | Neutral gray | ❯ |
| `slate` | Slate and sky blue | ❯ |
| `daylight` | Blue on a light background | ❯ |
| `warm-lightmode` | Warm paper and brown | ❯ |
| `poseidon` | Ocean blue and sea foam | Ψ |
| `sisyphus` | Graphite and silver | ◉ |
| `charizard` | Orange and amber | ✦ |

## Scope

A new profile keeps the plain `you ›` prompt until you choose a skin. `/skin default` explicitly selects the gold palette. In a private or local GGUF chat the selected name is saved in that profile’s `display.json` alongside any [timestamp and status preferences](TerminalDisplay.md). A connected chat starts plain and applies the choice only to that terminal. It sends no skin command to the owner.

The skin changes the prompt label, [status bar](TerminalDisplay.md) and [command picker](TerminalPalette.md). Typed text keeps the terminal’s own foreground and background. Approval prompts, conversation content and the [desktop appearance](Desktop.md) stay unchanged. Choose a skin while idle. Pasted message text, steering and queued prompts cannot change the selection.

## Color support

Set `NO_COLOR=1` before launching Hermes to keep the plain prompt even with a saved skin. The full editor still uses cursor movement and paste protection. `TERM=dumb` uses the simple text prompt. Redirected and JSON output receive no skin colors.

The renderer uses fixed RGB colors, with a 256-color approximation when `TERM` ends in `256color` and `COLORTERM` does not advertise true color. On a light background reported by `COLORFGBG` as 7, 15 or 231, `default` uses darker text. At small sizes the editor shortens the prompt and can hide the bar. The picker still marks the selected command when space permits.

Only the names above are supported. The terminal does not load YAML skins, external artwork or custom escape sequences.
