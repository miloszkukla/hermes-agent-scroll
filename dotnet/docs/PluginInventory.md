# Inspect installed plugins

Type `/plugins` in the desktop app or in an attended private terminal chat. The list shows the current native profile’s **user plugin manifests**, their declared versions and their Python configuration status. An empty profile can have an empty list even when the original Hermes app has plugins.

**The .NET client cannot load or run these plugins.** A row marked `enabled` records a Python setting. The inventory never imports code, activates commands, installs packages, checks for updates or contacts a registry. It leaves the source unchanged.

![Three sample user plugins with different Python configuration states](images/installed-plugins.png)

## Choose a home

In the desktop list, choose **Inspect another Hermes home…** and select the original Hermes home folder that contains `plugins` and, if present, `config.yaml`. Use **Return to this profile** to inspect the active agent again. This choice applies only to the open inventory.

The shell supports a one-time source selection. Substitute the absolute path to the specific original home or profile. Choose its parent home directory, not the `plugins` subfolder.

```sh
hermes-dotnet plugins
hermes-dotnet -p research plugins list --json
hermes-dotnet plugins --source-home "/path/to/original-home" --json
```

The standalone command does not create profiles or initialize databases. The slash command accepts no path arguments. Remote chats, queued prompts and batch runs cannot invoke it.

## Interpret the results

| Python status | Meaning |
| --- | --- |
| `disabled` | The plugin appears in `plugins.disabled`. This takes precedence over the enabled list. |
| `enabled` | The plugin appears in `plugins.enabled` and has no explicit disable. |
| `not enabled` | Neither list selects the plugin. |
| `unavailable` | The configuration could not be read reliably or more than one manifest uses the same registry key. |

A missing configuration means both lists are empty. Flat packages use the declared name. A nested package also matches its `category/folder` key. If a separate flat package already owns the declared name, the nested package requires its own key. Matching is case-sensitive. These settings cannot establish whether the Python process loaded anything. Provider defaults, category-specific activation, aliases from previous migrations and runtime errors are outside the inventory.

JSON includes `external`, `runtimeNotice`, `plugins` and `warnings`. Each row has `name`, optional `version`, `status`, `compatible: false` and `active: false`. Names and versions are user-supplied labels. Review them before sharing the output.

## Discovery limits

- Only the selected home’s `plugins` directory and its `config.yaml` are inspected. The scan considers flat packages and one category level. It skips hidden and double-underscore folders, bundled packages, environment overrides, workspace discovery and Python entry points.
- The first available manifest wins in the order `plugin.yaml`, `plugin.yml` and `plugin.json`. A malformed higher-priority file prevents fallback. JSON must declare the Agent Plugins 1.0.0 schema. This inspection verifies the manifest format without resolving components or fetching the schema.
- The reader requires an explicit display-safe name. It omits missing or unsafe names instead of disclosing the directory name. Unknown or unsafe versions appear as **Unknown**. Author, description, source URLs, configuration values, directory paths and parser diagnostics are omitted.
- The reader rejects links, multiply linked files, special files, duplicate mapping keys, YAML anchors, aliases, tags and multi-document YAML. Each manifest must fit in 64 KiB. Configuration must fit in 1 MiB. The read stops at 1,024 enumerated entries or 128 manifests and refuses an over-limit inventory.
- Warnings are generic. Verify a missing entry in the original Hermes app. Inventory settings and plugin installation are separate from native [skill bundles](SkillBundles.md).
