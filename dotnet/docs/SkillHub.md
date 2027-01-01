# Skills Hub

Open **Skills Hub** from the desktop skill library or enter `/hub` in a local session. Search by name, topic or tag, then narrow the results by category. Browsing works offline and leaves the profile unchanged.

1. Choose **Download preview** to read the selected package from GitHub.
2. Check the source URL, commit, destination and every file in **Review skill**. A profile skill can take precedence over a bundled skill. The review flags this conflict and any included scripts.
3. Choose **Install skill** to save those files in the current profile, or cancel to discard the preview. The installer never executes scripts, runs setup steps or installs dependencies. Treat skill instructions as code you are choosing to trust. They can guide future agent actions.

### Command line

```sh
hermes-dotnet skills search decision --category communication
hermes-dotnet skills inspect official/communication/one-three-one-rule
hermes-dotnet skills install official/communication/one-three-one-rule
```

`inspect` shows the files without installing. Interactive `install` downloads a fresh preview and asks for confirmation. For automation, see [how to pin the reviewed revision](CLI.md#official-skills-hub). A changed revision requires a new review.

### Where the data comes from

The application includes metadata for 142 guides from [the port's source snapshot](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/optional-skills). Four entries point to third-party repositories. They appear in search with the reason they are unavailable. The Hub also disables installation when the current profile already contains a skill with the same name.

**Refresh online** or `hermes-dotnet skills refresh` retrieves [the official index](https://hermes-assets.nousresearch.com/api/skills-index.json), with [a second Nous Research host](https://hermes-agent.nousresearch.com/docs/api/skills-index.json) as a fallback. Only official entries are retained. The next launch can reuse the selected profile's `skillhub-catalog.json` for six hours. An expired or damaged cache falls back to the bundled catalog without a network request. A failed refresh preserves the previous catalog.

Each preview resolves [the official repository's main branch](https://github.com/NousResearch/hermes-agent/tree/main/optional-skills) to a commit on `api.github.com`. It requests directory listings and raw files from that same commit, verifies file sizes and Git object IDs, and shows the commit in the review. The catalog snapshot and the downloaded revision can differ. The client sends anonymous HTTPS requests to the catalog hosts, `api.github.com` and `raw.githubusercontent.com`. It ignores third-party download URLs and uses no redirects, cookies, credentials or proxy. If GitHub refuses a request, check the public API rate limit. If a guide has moved, refresh the catalog and search again.

### Package limits

A preview accepts up to 128 files, 32 directories including the root, 256 KiB per file and 4 MiB in total. The package must have one root `SKILL.md` with a matching name. The Hub rejects links, submodules, ambiguous paths, external source pointers, deeply nested YAML and YAML aliases. The [native skill importer](../src/Hermes.Tools/README.md#transfer-a-local-skill) also checks UTF-8 text, hidden control characters, possible credentials, platform compatibility and resource locations. Some official guides may fail these checks.

The review is valid once, in the profile that created it. After approval, the installer validates the retained bytes again, checks for intervening edits and stages the change before publishing it. It does not download the package again during that decision. On Unix, installed files have no executable permission.

The offline tests in `tests/Hermes.SkillHub.Tests` use local HTTP fixtures and temporary profiles. They do not require a GitHub account or test live service availability.

### Snapshot compatibility

An offline Linux check replayed the files in the [source snapshot](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e/optional-skills) through the GitHub download and preview flow. Of 142 catalog entries, 76 passed preview. Four pointed outside the official repository. Each row below counts the first reason a package stopped.

| Result | Packages |
| --- | ---: |
| Preview succeeded | 76 |
| Credential check flagged a file | 47 |
| Unsupported resource location | 9 |
| External repository | 4 |
| File size or count exceeded a limit | 3 |
| Unsafe or unsupported path | 1 |
| Non-UTF-8 data | 1 |
| Hidden or directional control characters | 1 |

A credential warning can indicate a placeholder or source expression such as Python's `key=lambda`. For 20 of the 76 accepted packages, 25 files were reviewed individually and found to contain examples or ordinary code. The Hub lists those files during approval. An exception applies only to a verified official download whose full identifier, file set, relative paths and SHA-256 file digests match the embedded `ReviewedExamples.json` manifest. Every other check still applies. Any change restores the usual credential check. Local imports have no Hub exceptions.

The offline check installed those 20 packages and `one-three-one-rule` in a temporary profile and compared each installed guide with its preview. Live results can vary with platform, repository changes and the contents of the current profile.
