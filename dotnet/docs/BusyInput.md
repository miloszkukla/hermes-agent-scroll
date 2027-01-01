# Typing during a private reply

Use `/busy` or `/busy status` in a private desktop chat or `hermes-dotnet chat` to see the current choice. Change it at an idle prompt. The terminal shows the choice beside the prompt and the desktop shows it above the composer. The command itself makes no model request.

| Choice | What happens when you submit new text during a reply |
| --- | --- |
| `/busy queue` | Save a separate prompt after the current turn. It can run after a successful reply if this client still has permission for that queue and destination. |
| `/busy steer` | Offer a correction to the running turn. Wait for the saved message before assuming the model will see it. |
| `/busy interrupt` | Ask the current turn to stop. Keep the new text for a separate decision and hold any queued work. |
| `/busy default` | Restore the original controls. Use explicit commands or buttons during a reply. This is the initial setting. |

For example, enter `/busy steer`, ask a question, then type `Use metric units` while the first answer is in progress. Submit with Enter in the terminal. On the desktop, use the submit key shown above the composer, either Enter or Ctrl+Enter. A correction can reach the model between requests, including after a complete batch of tool results. If the turn has already closed, the correction stays unsent.

## What stays in your control

- Start with an empty composer and type a fresh, single line of ordinary text. Commands such as `/q`, `/steer` and `/stop` keep their own behavior. Use the existing controls for files, workspace references, multi-line input and approval prompts. Bracketed terminal pastes and desktop clipboard pastes cannot trigger the selected action.
- The full interactive terminal editor supports typing during a reply. A line-based terminal can change the setting at an idle prompt. Piped prompts, batch runs, connected chats, group chats, live sharing and the standalone local-model client cannot change it.
- The selection does not authorize an approval, attach files, select a faster service tier or resume held work. The selected mode is inactive while the public reader is attached or a reasoning override is selected. Use `/browser disconnect` or `/reasoning reset` to restore it. Ordinary steering is refused when it would bypass a queue or use a selected speed tier. Review [the queue](TerminalQueue.md) and [speed options](FastMode.md) separately.
- A pause or a changed turn can prevent submission. An approval or question arriving while you type invalidates the earlier input. Finish the prompt and review your text again. A refusal never turns a correction into a new request.

## Recovering an interrupted draft

An interrupt targets the turn you started typing into. A provider can take time to stop. Its earlier output or completed tool actions may remain. Hermes waits for that turn to exit. If the final answer is already being saved, the draft stays separate from the completed answer.

On the **desktop**, review the retained draft, then choose **Send** to start a new turn. Pressing Enter again after the reply ends leaves it in the composer. In the **terminal**, enter `/draft` in the same chat to inspect the text and approve one ordinary send. Declining keeps the text, even with `--yes`. Use `/draft discard` to drop it. Terminal busy drafts live only in that terminal process. Commands held for inspection cannot execute from `/draft`.

If work is already waiting, use `/q` to inspect it. Resolve any [pause](TerminalPause.md), then review `/q drain` or use the queue controls to change the pending list. Stopping a reply never grants permission to run a held queue.

![A held queue and the unsent draft after an interrupt](images/interrupted-draft.png)

## Profile setting

The choice is saved separately in `busy-input.json` in this native profile. It does not write provider preferences or copy temporary credentials. A running client keeps the choice it loaded. If another client saved a different choice, reopen the profile before changing it again.

The command names follow the main Hermes CLI. The native clients keep their existing behavior until you choose a mode. They require a separate decision to restart after interruption and keep refused input separate from the queue.
