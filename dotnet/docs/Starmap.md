# Star Map and learning journey

Open **Star Map** from the desktop command menu or type `/journey`. Select a point to see its date and connections. Scroll to zoom, drag to pan, or move the timeline to see earlier activity. **Refresh** rereads the current profile.

![Star Map with example skill and memory activity in a disposable profile](images/star-map.png)

The command line can show the same data offline.

```sh
hermes-dotnet journey
hermes-dotnet journey list
hermes-dotnet journey --reveal 0.5
hermes-dotnet journey --include-memory --json
```

The last command prints local memory text. Only use it where the terminal and any redirected output are private. The map itself is read-only. Use the skill library or memory editor to change the underlying entries.

## Reading the map

- A skill appears when you teach it to Hermes, approve a newly generated guide or activate it. A bundled or imported guide appears only after use. This includes a bundled guide actually used in this profile, an extension to [the upstream graph](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/agent/learning_graph.py).
- Explicit skill activation and a successful main-guide `skill_view` count as use. Browsing the library, previewing a package and reading a linked resource leave that count unchanged. A use shows that instructions were loaded. It does not establish that the agent followed them.
- The category comes from `category` or `metadata.hermes.category` in the guide header, then the containing category folder, then `general`. A related-skill line comes from `related_skills` and appears once when both guides are visible. Archived, missing, external and unsupported guides are omitted.
- The activity date uses the first valid value among `last_activity_at`, `last_used_at`, `last_viewed_at`, `last_patched_at` and `created_at`. An undated profile guide falls back to its file modification time. An undated bundled guide keeps an unknown date. Each guide appears once, at its latest recorded position on the timeline.
- Each memory card can connect to four skills. An exact name within the card scores six points, with an additional point per shared word of at least three ASCII letters or digits. A tie favors the alphabetically earlier skill. These lines indicate shared wording. They do not prove that a skill was used in a conversation.

## Profile and privacy

**Show memory** is off by default. When you enable it, the graph reads `memories/MEMORY.md` and `memories/USER.md` from the selected profile. Each section separated by a line containing `§` becomes a card. All cards in one file share its actual modification date, since the files lack individual creation dates. The graph redacts known credentials and common secret formats before deriving labels, links or fingerprints. Other personal details may still be visible.

With memory off, the graph does not read either note file. Neither mode reads session transcripts, tool results, prompts or project files. Building the graph sends no requests to a provider. The graph omits absolute paths, descriptions, guide bodies and arbitrary usage metadata. Skill names, categories, dates and counts can still reveal details of your work.

Each profile records native activity in `skills/.usage.json`. A new operator-authored guide or approved explicit `/learn` suggestion carries `created_by = learn`. An approved agent creation or automatic learning suggestion carries `created_by = agent`. Local package imports and Hub installs carry `import` and `hub`, respectively. The ledger contains activity counts, dates, source and state. Native writers preserve unrelated existing fields and use the profile's library lock. If the file is damaged, linked, oversized or unavailable, the completed skill action still succeeds and its activity may be missing from the map.

[Profile backups](Backup.md) preserve selected activity fields for matching profile and bundled guides. Copying a guide alone cannot reconstruct its activity. If an imported guide has no usage record, activate it to start counting uses in that profile.

## Limits

The graph contains at most 512 nodes and 2,048 lines. Enabling memory reserves space only for the cards actually shown, up to 64 per file. The remaining places go to the most recently active skills. Card titles show 80 characters and bodies show 1,200. A short fingerprint represents the whole redacted entry, including text beyond the preview. It is not a permanent key for editing notes.

The reader accepts a usage file up to 2 MiB and 8,192 records. It considers the newest 1,024 eligible records and visits up to 4,096 skill or category folders. `stats.truncated` indicates a limit or unreadable source. Skill density and isolation statistics count declared skill relationships only.
