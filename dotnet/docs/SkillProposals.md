# Review skill proposals

Use a private desktop or local terminal chat to hold the agent’s skill edits for later review. The setting belongs to the active profile and is separate from memory approval. In the terminal, type these commands at an idle prompt.

| Command | Result |
| --- | --- |
| `/skills approval status` | Show the profile’s current setting. |
| `/skills approval on` | Confirm that future skill changes from the agent should wait in the review inbox. |
| `/skills pending` | List proposals and their full IDs. |
| `/skills diff ID` | Inspect an exact proposal without applying it. |
| `/skills approve ID` | Review the changes, then confirm publication. |
| `/skills reject ID` | Confirm rejection of a pending proposal or dismissal of an interrupted one. |
| `/skills approval off` | Return future edits to the usual inline approval flow. Existing proposals stay in the inbox. |

Replace `ID` with the full 32-character ID from the listing. Use `/skills approve all` or `/skills reject all` to review the initial list one item at a time. Each decision needs its own confirmation. Applying requires the profile’s Ask access and Skills toolset. A staged change is still pending until you approve it.

## What to check

Each proposal covers one local skill. The review shows profile-relative paths, the old and new file contents, and details such as UTF-8 byte order marks, line endings and empty or missing files. Check each path and read the complete text before approving. Stored instructions can influence future conversations.

- **Create** writes a new guide at `skills/[category/]name/SKILL.md`. Its YAML name must match the folder. The guide becomes discoverable after its supporting files are published.
- **Update** keeps the original name and category. Editing only `references/notes.md`, for example, still includes the unchanged guide for verification. A batch that leaves everything unchanged creates no proposal.
- **Lesson** appends one new paragraph of up to 800 characters to a previously used local guide. All existing bytes, including any UTF-8 byte order mark, are preserved. See [learning review](Learning.md).
- **Archive** moves the entire guide folder to `trash/skills` inside the profile. Use the `remove_file` action for a single resource. Archiving a local override can make a bundled guide visible again.

Bundled guides are read-only. Direct operator edits and [skill package transfers](../src/Hermes.Tools/README.md#transfer-a-local-skill) keep their own workflows. Reviewing and publishing text files never runs included scripts.

## Files and limits

A proposal can contain up to 64 files, including the main guide. Each version must fit in 256 KiB. The old and new versions together must fit in 1 MiB, including both copies of an unchanged guide. The existing skill tool also limits the size of an edit preview. Split large edits into smaller batches and approve each batch before preparing another change to the same files.

Supporting text belongs under `references/`, `scripts/`, `templates/` or `assets/`. The archive review also accepts `README.md`, `CHANGELOG.md`, `LICENSE`, `LICENSE.md` and `LICENSE.txt` at the guide root. Every resource must be readable, ordinary UTF-8 text. An archive cannot omit an unsupported file. If staging fails, inspect the folder for links, hidden or inaccessible files, binary content, ambiguous paths, possible credentials and size limits. Safeguard any file you need before reorganizing the guide.

## If a decision fails

**Conflict** means the proposal could not be applied to the reviewed target. A hand edit, a replaced file with identical text, a changed parent directory, a category move or an extra archive resource can invalidate it. Inspect the current files and prepare a fresh proposal.

For a new file, Hermes verifies the folders that existed when the proposal was staged. Two proposals can still create files under the same new category. Replacing an existing empty category or profile folder invalidates the proposal. Older proposals for new files that lack this directory information must be prepared again.

**Interrupted** means publication may have begun. Hermes tries to undo its own writes while leaving later edits intact. Separate files cannot be committed together atomically. Inspect the stored versions, the active skill folder and, for an archive, the profile trash. Keep any work you need before dismissing the record. Interrupted proposals cannot be applied again.

The [proposal validation](../src/Hermes.Tools/SkillPlans.cs), [file checks](../src/Hermes.Tools/SkillPlanFiles.cs) and [publication code](../src/Hermes.Tools/SkillPublication.cs) run locally. The [tests](../tests/Hermes.Tools.Tests/SkillProposalSafetyTests.cs) exercise changed targets, competing approvals and a partial batch failure.
