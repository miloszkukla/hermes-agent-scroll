# Learning from a chat

Use **Learn from this chat** in the desktop command menu or type `/learn` in a completed conversation. Add a focus to narrow the review, for example `/learn how we verify a release`. The chat must be active, permissions must be **Ask** and both memory and skills must be enabled. Branch a shared API chat before reviewing it for private notes or guides.

A review makes one additional request to the selected model. Provider charges may apply. The desktop asks for confirmation first. In the interactive [command line](CLI.md), entering the command authorizes that request. Each proposed write needs a separate decision. Read the text before accepting it, since an accepted suggestion can influence later chats.

## When to approve changes

The default is live review. To defer the decision, use `/memory approval on`, `/skills approval on` or both before the review. The [desktop](Desktop.md#review-memory-and-skill-proposals) and [terminal](TerminalWrites.md) share these settings. The review still needs permission to send conversation excerpts. Each deferred suggestion counts as staged until you decide it. Returning to live review does not apply or discard earlier proposals.

## Automatic offers

Automatic review is off by default. In desktop **Settings → Behavior**, enable **Offer memory and skill reviews after useful work**. The equivalent profile setting in the CLI is `hermes-dotnet config set auto-review true`. Use `false` to turn it off.

Hermes checks for an opportunity after an interactive reply. The check runs locally. If a review is due, Hermes shows the proposed excerpts and asks permission to send them. Declining sends nothing and marks that opportunity as reviewed. You can still use `/learn` at any time after a completed turn.

- A memory review normally follows ten user turns. Direct use of the memory tool resets the counter.
- Automatic standing-goal turns do not advance the review counters. Hermes skips their prompts and answers when selecting review excerpts. Send an ordinary chat message before asking for a review after a goal run.
- When a request uses [local workspace references](WorkspaceReferences.md), the reviewer can see the typed request. Hermes strips the attached file text or folder listing before selecting excerpts.
- In a chat of up to 80 messages, a skill review can follow ten tool rounds, five rounds with a follow-up, or evidence of useful rework. Examples include revisiting a file written on a previous turn, recovering from two failed attempts, or hitting a problem while using a guide. Parallel tool calls in a single model reply count as one round.
- In longer conversations, a skill review normally requires ten rounds and evidence of rework, or forty rounds without that signal. Direct use of the skill management tool resets the counter.
- An early skill review can also look for memory suggestions. That combined review leaves the normal memory interval in place.

Hermes records the last reviewed reply for each type in the session database. These positions survive restarts and [context compression](Context.md). A branch has its own counters. An invalid provider response leaves the review eligible for a retry.

## What the model receives

The reviewer draws from recent user and assistant text. It omits system and developer instructions, context summaries, attachment data, tool calls, tool results and separate reasoning fields. Local signals identify patterns such as recovery from failed attempts. The model receives the signal labels, the selected excerpts and any review focus.

When the latest turn used one eligible guide, Hermes also tells the model that it can suggest a lesson for `guide-1`. That reference applies only to the current review. Hermes keeps the mapping to the real skill and its files on this device. It strips matching guide prefixes inserted by desktop shortcuts, CLI shortcuts and `--skills`. If it cannot separate a shortcut's guide from your request, it skips the excerpt. A skill name or quotation you or the assistant included in ordinary chat text can still be part of an excerpt.

The input includes at most 20 excerpts of up to 1,200 characters each and a focus of up to 400 characters. The serialized excerpts and metadata are limited to 16,000 characters. The whole request is capped at an estimated 4,096 input tokens or the available model budget, whichever is smaller. Hermes skips the review when the latest user turn has no reviewable text.

Hermes filters known credentials, common personal identifiers, links and suspicious instructions before sending. Those filters cannot identify every confidential fact. Avoid reviewing a chat that contains information you cannot share with the selected provider.

## What can be saved

The review request offers the model no tools. Hermes accepts a structured response with up to two notes and one skill suggestion. The skill suggestion can create a guide or add a lesson to a guide used in the latest turn. Every write requires separate approval in the active profile.

| Suggestion | Destination | Limits |
| --- | --- | --- |
| Stable project convention | `memories/MEMORY.md` | 400 characters per suggestion, 2,200 total |
| Lasting user preference | `memories/USER.md` | 400 characters per suggestion, 1,375 total |
| Reusable procedure | `skills/<name>/SKILL.md` | One new guide, up to 2,400 body characters |
| Missing check or correction | The existing guide's `SKILL.md` | One plain-text paragraph, up to 800 characters on one line |

The reviewer leaves existing notes and guide text in place. Duplicates, unsafe drafts, overlong suggestions and conflicting edits are skipped. Stopping a review leaves previously approved writes in place.

Approved notes appear on the next eligible turn in local chats opened with Memory enabled in **Ask** or **Read only** mode. An imported or branched history does not qualify for live updates. Open a new local chat to use those notes there. A newly saved guide is available through `skills_list` and `skill_view` immediately. The automatic index refreshes after a successful [context compaction](Context.md#what-changes-in-an-open-chat) or when a new chat starts.

## Review a guide improvement

Suppose a release check only passed after you extracted the package into a clean directory. If you used one local release guide during that turn, `/learn` can offer to append that check. Before accepting, read the proposed addition and confirm the destination in the skill diff. Declining leaves the guide unchanged.

Hermes checks the latest user turn locally for a successful `skill_view` of the main guide or an exact shortcut activation. It compares the loaded text with the current profile copy. Listing skills, reading only a supporting file, failed loads and prior use in another turn do not select a target. A bundled guide is read-only. Multiple different guides in the same turn leave the target ambiguous, so Hermes skips the update option. The check is limited to turns of up to 80 messages.

The model cannot choose a file path or edit operation. Hermes checks the destination and original bytes before showing the diff and again under the profile's write lock after approval. If another review, editor or import changed the guide, load the updated guide before trying again. An accepted addition preserves the original bytes, including the YAML header, UTF-8 byte order mark and line endings. References, templates, assets and scripts stay untouched. The profile records the revision in the usage ledger and updates the activity date on the [learning map](Starmap.md).

The decision rules follow the upstream [review signals](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/review_signals.py) and [review evidence](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/review_evidence.py). This port adds an interactive review and approval process. Offline tests exercise the provider interface, profile writes and SQLite progress using local fixtures.
