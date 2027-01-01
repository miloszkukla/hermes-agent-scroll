# Named projects

A project gives related folders a name, a description and a shared conversation list. For example, a release project can group the app repository and its documentation. Each chat still has one working folder. Selecting a project does not grant access to every folder in it.

Projects belong to the current native profile. The desktop app and CLI read the same library when they use the same profile and data root. A project can be empty, which lets you save its description before the folders are ready.

## Desktop app

1. Open the folder menu in the message composer and choose **Manage projects…**. You can also enter `/projects` in a local chat.
2. Choose **New project** and enter a name and optional description. Select **Manage** beside the project, then **Add folder** to register an existing directory.
3. Use **Set primary** to choose the starting folder. Choose **Chat here** to start a chat in a particular folder or **Use as default** to save that folder for new chats in this profile. **Clear default** removes the saved choice.
4. Choose **Browse chats** in the project list to view conversations across all its folders. Under **Manage**, use **Rename** to change a name or **Remove** to detach a folder.
5. To hide a project, choose **Archive project**. To bring it back, enable **Show archived**, choose **Manage** and then **Restore project**.

## Create and organize a project in the CLI

Replace the example paths with folders on your computer. When working from source, replace `hermes-dotnet` with `dotnet run --project src/Hermes.Cli --`.

```bash
hermes-dotnet project create "Release work" ./app ./docs --description "Ship the app and guide"
hermes-dotnet project label release-work ./app --label Code
hermes-dotnet project label release-work ./docs --label Guide
hermes-dotnet project show release-work
```

The first folder becomes primary unless you select another one. The primary folder appears first in the list. You can label a folder without renaming it on disk. A label can be cleared by running `project label` without `--label`.

```bash
hermes-dotnet project add-folder release-work ./samples --label Examples
hermes-dotnet project set-primary release-work ./docs
hermes-dotnet project rename release-work "Product release"
hermes-dotnet project edit release-work --description "Review the release notes"
hermes-dotnet project remove-folder release-work ./samples
```

Renaming a project leaves its ID and slug unchanged. Use either one in commands. By default, the slug is derived from the project name. You can supply `--slug` at creation. Use 1–64 ASCII letters, digits, hyphens or underscores, starting with a letter or digit. The stored slug is lowercase. If a slug is taken, Hermes adds a suffix such as `-2`. Check the returned slug or run `hermes-dotnet project list --all` to see your existing projects.

Only one active project can designate a given folder as primary. Secondary folders may overlap. Removing the primary promotes the earliest remaining member. If another active project already uses that folder as primary, select a different primary before removing the old one. Removing the final folder leaves an empty project. Removing a folder never deletes files or moves a conversation.

## Start a chat or choose a default

```bash
hermes-dotnet chat --project release-work
hermes-dotnet project chat release-work --folder ./app
hermes-dotnet sessions new --project release-work --folder ./docs
```

A project chat starts in the primary folder unless you choose another registered member by path or unique label. The selected folder must exist. Choosing a different folder for a new chat leaves previous chats in their original workspaces. Project descriptions help organize your library and stay out of chat prompts.

Inside an interactive CLI chat, enter `/projects` to see the library. Enter `/project release-work` to start fresh in the primary folder or `/project release-work ./app` to select the app folder. The [CLI guide](CLI.md) covers the other chat options.

```bash
hermes-dotnet project use release-work --label Code
hermes-dotnet project use
```

The first command sets the profile's default workspace to the folder labeled `Code`. The second clears the default. You can also use `--folder PATH` or leave out the selector to choose the primary folder. Labels must identify one member unambiguously. `project create --use` sets the initial primary folder as the default. The profile stores a path, so changing a project's primary folder later does not change this setting.

## Browse and archive

```bash
hermes-dotnet project sessions release-work
hermes-dotnet project sessions release-work "release notes" --limit 20
hermes-dotnet project sessions release-work --archived
hermes-dotnet project archive release-work
hermes-dotnet project list --archived
hermes-dotnet project restore release-work
```

Browsing includes chats whose workspace matches a member folder or a subdirectory. A chat appears once even when several members match. A path such as `app-old` is outside `app`. Searches use literal case-insensitive text in conversation titles and visible chat messages. Unsent drafts and queued inputs remain private to their original chats. The separate workspace filter still matches one exact workspace.

Archiving a project hides it from the active library. Conversation archives, saved workspace paths, files and queued messages are unchanged. Restore the project before selecting a member for a new project chat. If a different project has since claimed the same primary folder, change one of the primary folders first.

## Local data and verification

The library uses two tables in the profile's native SQLite conversation database. Existing profiles acquire them when opened. Membership is computed from stored workspace paths, so older chats can appear immediately. Paths are absolute, with relative segments resolved and extra trailing separators removed. Comparisons ignore case on Windows. The library does not scan directories, follow symbolic links to infer membership, discover linked Git worktrees or import Python `projects.db` files.

Run `dotnet test tests/Hermes.Storage.Tests --filter FullyQualifiedName~ProjectTests` from the solution directory for offline checks of profile boundaries, duplicate paths, concurrent edits, conversation search and preservation of queues during upgrade.
