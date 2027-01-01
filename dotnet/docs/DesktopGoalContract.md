# Completion contracts in the desktop app

A completion contract describes the evidence you expect and the limits a goal should respect. A verification field can describe a check. It never gives a tool permission to run.

## Write a contract yourself

Open an idle private chat and enter `/goal`. Scroll to **Completion contract** in the editor. Each field is optional. Use a single readable line per field, at most 1,000 characters per field and 3,000 overall. Leave out credentials and private values.

| Field | Example |
| --- | --- |
| Outcome | List the packages included with this release. |
| Verification | Match the package names against the manifest. |
| Constraints | Leave version numbers unchanged. |
| Boundaries | Read only the release documentation. |
| Stop when | Ask me if a package has no matching entry. |

Choose **Save goal** to review the proposed change. **Save paused** applies it locally. No run starts. **Review & run** requests separate permission to run after saving. Declining a run keeps the saved goal paused. Existing chat text and pending attachments stay separate from the goal editor.

## Ask the current model for a proposal

Type `/goal draft Check the release manifest` directly in the private chat composer. Use its saved provider and ordinary model settings. Finish other work, remove any files or references and leave temporary speed or reasoning modes first. Drafting is unavailable in connected, Codex or managed local model chats.

1. In a brand-new chat, **Create chat** creates an empty conversation called **New chat** for tracking usage. It remains if you cancel later.
2. Review the objective, provider, model, authentication method, output limit and possible charges. **Send once** requests a proposal from that model. It receives the objective and drafting instructions. It cannot read your chat history, use tools or inspect project files during drafting.
3. Review the current and proposed goals, including the turn budget and any criteria. Scroll through the complete text before deciding. Choose **Save paused** or **Cancel**. Declining leaves the old goal intact.

Use **Cancel draft** to stop waiting. A dispatched request can still incur charges. After a timeout, closure or change of chat, check usage and the saved goal before deciding to start again. The app does not automatically retry, save a partial proposal or add a drafting exchange to your transcript.

## Inspect, edit and run

- `/goal contract` displays the saved fields without contacting a model.
- `/goal contract verification Compare package names with the manifest` proposes a change to one field. Use `outcome`, `verification`, `constraints`, `boundaries` or `stop_when`.
- `/goal contract clear boundaries` removes one field after review. `/goal contract clear` removes all fields. **Clear fields** in the editor changes the form until you approve the save. Use a current client to remove a contract before opening that goal in an older version.
- `/goal resume` asks for a fresh run approval. Check the contract, provider and turn allowance. The model may use approved tools and a separate completion check during a run.

You can also type a multiline goal using Shift+Enter between lines.

```text
/goal set Check the release manifest
Outcome: List all shipped packages
Verification: Match each name against the manifest
Boundaries: Release documentation only
```

Omit `set` to request a separate run review after saving. Use `/goal --` for a literal objective that contains field-like labels. Pasted controls, queued text, retry and recalled input cannot approve these actions. Use `//` to send a literal leading slash as a regular message.
