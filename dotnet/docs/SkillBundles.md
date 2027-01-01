# Skill bundles

A skill bundle gives several guides one slash command. It belongs to the selected profile and loads its members in order for one private chat turn. The review shows the full message, the model and endpoint, and any missing or disabled members. **Approving sends the guide text to the selected provider and saves it in this chat.** Normal model charges and tool permissions apply.

## Try a debugging bundle

Use a private local profile with the Skills toolset enabled and either Ask or ReadOnly access. The following example uses two packaged guides. In an interactive terminal, run the command and review the proposed YAML before saving.

```sh
hermes-dotnet bundles create "Bug Hunt" \
  --skill codebase-inspection --skill systematic-debugging \
  --description "Inspect the code and trace a bug." \
  --instruction "Explain the cause before suggesting a fix."
hermes-dotnet bundles show bug-hunt
```

At the idle prompt of a private chat, type the following.

```text
/bug-hunt Why does the export omit the last row?
```

The review should show `codebase-inspection` first and `systematic-debugging` second. Check the destination and read the complete prompt. Declining leaves the chat and skill usage counts unchanged. Loading a guide reads its `SKILL.md`. It does not install dependencies, execute scripts, expand file references or grant additional tools. A guide may describe prerequisites that are unavailable on this machine.

![The message review lists the destination and which guides loaded](images/bundle-message.png)

## Manage definitions

The [desktop editor](Desktop.md#combine-skills-in-one-command) supports creation, search, replacement and removal. See [terminal commands](TerminalBundles.md) for interactive confirmations and JSON output. A [profile backup](Backup.md) preserves local definitions and reports them separately from personal guides.

| Task | Local shell | Private terminal chat |
| --- | --- | --- |
| List commands and discovery issues | `hermes-dotnet bundles list` | `/bundles` |
| Inspect a definition | `hermes-dotnet bundles show bug-hunt` | `/bundles show bug-hunt` |
| Refresh the command list | `hermes-dotnet bundles reload` | `/bundles reload` |
| Remove the definition after review | `hermes-dotnet bundles delete bug-hunt` | Use the local shell |

For an explicit replacement, repeat the create command with `--force`. Review the old and new YAML. Replacing a definition writes UTF-8 without a byte order mark and drops comments. Removing one deletes only its definition. The member skills and existing chats remain. See [the CLI guide](CLI.md) for profile selection.

Reload compares commands with the previous scan in the current process. The first scan can report every bundle as added. A command in both scans counts as unchanged even if the description or instruction changed. Listing, showing and invoking check current file contents, including edits that preserve size and modification time.

## YAML format

The example can also be stored as `skill-bundles/bug-hunt.yaml` under the profile home.

```yaml
name: Bug Hunt
description: Inspect the code and trace a bug.
skills:
  - codebase-inspection
  - systematic-debugging
instruction: Explain the cause before suggesting a fix.
```

- Use one UTF-8 YAML mapping in a regular `.yaml` or `.yml` file. A UTF-8 byte order mark is accepted. The catalog reads the profile folder directly and ignores environment directory overrides.
- Only `skills` is required. It takes 1–16 native identifiers, as a block list or inline list such as `[codebase-inspection, systematic-debugging]`. Use a lowercase skill name or `category/name`. Each segment is up to 64 ASCII letters, digits, underscores or hyphens and starts with a letter or digit.
- The display name defaults to the filename without its extension. Spaces and underscores become hyphens, repeated hyphens collapse and other punctuation is removed from the command. `/Bug_Hunt` and `/bug-hunt` select the same command. Use up to 128 UTF-16 code units for the name and 64 for its command.
- An optional one-line `description` is limited to 512 UTF-16 code units. The optional bundle `instruction` and each invocation’s user instruction can each contain up to 4,000. Use a YAML block scalar for multiple instruction lines.
- A definition can occupy up to 32 KiB. A profile can hold 256 definitions in a folder with at most 1,024 entries. The composed prompt must fit within 64,000 UTF-16 code units. Long guides are refused in full, so a review never authorizes unseen text.

## Resolving a command

Built-in commands are reserved. A bundle takes precedence over an ordinary skill with the same slash name. If two definitions claim one command, both are unavailable until the conflict is resolved. Rename one definition and reload.

Member names always resolve to skills. They cannot invoke another bundle. Profile guides take precedence over packaged guides. If the same bare name matches multiple guides at one level, select an explicit `category/name`. Repeated references to the same guide load once. The review lists missing members and those disabled by policy or unsupported on this platform. At least one enabled member must resolve. No guide is counted as used just because it was previewed.

The parser rejects unknown and duplicate keys, aliases, anchors, explicit tags, extra YAML documents and nested objects. Links and non-regular files are unavailable. Keep credentials out of filenames, comments, instructions and guide text. Detected credentials or hidden controls can block discovery or invocation. These checks complement manual review.

If a definition, source guide, profile or destination changes during review, reopen the command and review the new result. Native writers use the shared library lock and compare file identity and contents again before publication. Usage is recorded after chat admission, at most once per loaded guide for that review. Recording skips a guide if its name now points to a different file or has become ambiguous.

## Source and compatibility

The catalog follows [the pinned skill-bundle implementation](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/skill_bundles.py) and its [multi-skill message header](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/skill_commands.py), copyright © 2025 Nous Research, under the [MIT license](../LICENSE). The native implementation requires private review, blocks ambiguous commands and uses literal guide text. It omits Python’s dynamic preprocessing, directory hints and automatic script or configuration expansion.
