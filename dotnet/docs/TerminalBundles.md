# Skill bundles in the terminal

A bundle groups up to 16 skills under one profile-local command. Start with `hermes-dotnet skills list` to find the guides you want. Definitions live in the selected profile’s `skill-bundles` folder. Back up or share them with the same care you give your private instructions.

## Create and inspect a bundle

Run these commands in a local shell. Replace the example skill names with installed guides.

```sh
hermes-dotnet bundles create "Release check" --skill first-guide --skill dev/second-guide \
  --description "Check a release" --instruction "Verify the evidence and note gaps."
hermes-dotnet bundles list
hermes-dotnet bundles show release-check
hermes-dotnet bundles reload
```

Repeat `--skill` or `-s` for each member. Omit it to enter one member per line. An empty line finishes the list, and `/cancel` leaves it unchanged. `-d` sets the description, `-i` sets the shared instruction and `-f` permits an overwrite review. The shell checks the selected profile and shows the old and new YAML before making a change.

To replace a bundle, repeat `bundles create` with its name, complete list of members and `--force`. To remove the definition, run `hermes-dotnet bundles delete release-check`. Deleting a bundle leaves its skills intact. Creation, replacement and deletion require interactive confirmation even when `--yes` is present. If another client edits a definition during review, inspect the current version and decide again.

Use `--json` with `list`, `show` or `reload` for a machine-readable report. The output can contain private text. A reload compares the new scan with the preceding scan in that process. A fresh shell command has no earlier list.

## Invoke it in chat

Open `hermes-dotnet chat` in the same profile. Type these commands at the idle prompt.

```text
/bundles
/bundles show release-check
/release-check Check the release notes for omissions.
```

`/bundles` lists the member names. `/bundles reload` refreshes the terminal’s shortcuts after file changes. Tab completes bundle names in the interactive editor. Hyphens and underscores are interchangeable in a shortcut. Built-in commands are reserved. A bundle takes precedence over an individual skill with the same name. An ambiguous definition or a displayed bundle that has disappeared stops the command. Use `/skill NAME` to select an individual guide explicitly.

The review shows the model, endpoint, workspace, loaded members, skipped members and the entire combined message. Inspect the guide text before approving. Missing or unsupported members are skipped. At least one usable guide is required.

**Approval sends and stores that exact message in the private chat.** Slash commands and references such as `@file:report.md` inside the reviewed text remain literal. Normal tool permissions apply to later model actions. The provider may charge for the request. A decline leaves no bundle command in `/draft`. Type the shortcut again for a new review. Changes to a guide or destination can invalidate approval.

## Keep the invocation separate

Use Ask or ReadOnly access with Skills enabled. Resolve staged skills, attachments, held messages and the current queue before invoking a bundle. Bundle commands cannot be stacked after a skill, sent through the queue, used for steering, or run during an active reply. Refusal leaves existing staged work in place.

Private shortcuts are unavailable in gateway chat, shared sessions, dedicated local GGUF chat, redirected input and unattended runs. The interactive editor rejects bracketed pastes as commands or confirmation. Terminals without bracketed paste cannot distinguish typing from pasted keystrokes. For literal examples, use a sentence or review an explicit [composed message](TerminalComposer.md).
