# Keep a public page open across turns

The connected reader can return to a documentation page, continue scrolling or follow a link on another explicitly attached turn. Its history holds the current page and up to seven previous pages in memory. Disconnecting drops the history and its link references. A new connection starts empty.

## Start a reading session

1. Enable the Web tool group and use **Ask** access. In **Settings → Connections**, open **Web search and extraction** and enable public page navigation.
2. In an idle private chat with normal processing, enter `/browser connect`. Review the model and destination. In a terminal, type the command directly. Omit `--yes`.
3. Ask the model to open a public HTTPS page. Review the address and the result separately. Then try “Follow the link to the installation guide” or “Go back and show me the previous section.”
4. Check `/browser status` to see how many pages are open. Use `/browser disconnect` or select **Disconnect** in the composer to clear the pages. Disconnecting during a reply also stops the attached turn.

![Avalonia with one page in the public reader](images/reader-active.png)

Use direct text messages while connected. Finish queued work, remove attachments and turn off fast processing before connecting. Disconnect before switching models, sharing replies, staging files or starting other work. Each connection is local to one private chat in the current client. Edits from another client can require a new review. Reopening the app or reloading a chat from storage never restores a connection.

Use a provider configured with an API key or a local API endpoint. This feature does not use a Portal sign-in, a managed GGUF, a gateway, a batch or a scheduled run. The model still decides which available tools to request. An accepted reader result may be used in later turns, summaries or exports like any other saved tool result.

## Configuration

Enable the browser in the active profile’s `web.json`. This example limits documents and links to a documentation site and its subdomains.

```json
{
  "enabled": true,
  "browser_enabled": true,
  "allowed_domains": ["docs.example.org"]
}
```

Enabling browser tools alone keeps the [usual one-turn behavior](Web.md#browse-public-links). The host must explicitly connect and attach a reader. Ordinary browser turns have their own history. Search and direct extraction still use their own approvals and per-turn caches, even while the reader is connected.

## What you approve

1. Review the action and address. Navigation and link clicks can send a public HTTPS GET. A redirect to a new host needs another decision. Back, scroll and snapshot use the retained copy without reloading.
2. Review the exact redacted snapshot and its listed links before sharing them with the model. This decision covers that one result. Text from a site is untrusted, including anything that looks like an instruction or approval prompt.

![A synthetic page, included link and exact model result before approval](images/reader-review.png)

Declining the second review keeps the previous page, scroll position and authorized links. A site may already have received the approved GET. An unsuccessful action returns only `{"success":false}` to the tool caller. Caller cancellation propagates. No response body, URL or internal error is included in a withheld result.

**Approved tool results can remain in the chat transcript and reach the selected model.** Disconnecting cannot recall those results. Redaction covers known secret values and common credential patterns. Check the preview for personal information and other sensitive text.

## Scope and limits

- [Main connects to a Chromium browser over CDP](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/hermes_cli/commands.py#L304-L306). This client provides a public HTTPS text reader. It cannot attach to or control a signed-in tab.
- The five supported actions are `browser_navigate`, `browser_click`, `browser_snapshot`, `browser_scroll` and `browser_back`. Each accepted snapshot replaces the prior link references, even after returning to an earlier page. Only references shown in the latest approved snapshot can be followed.
- A screen covers at most 4,000 source text characters and 32 links. A page can expose up to 250 link references. A full snapshot can cover up to three consecutive screens within a 48,000-character serialized result. Control and formatting characters, including bidirectional overrides, appear as visible escapes. Unsafe link destinations are omitted.
- The [web address checks](Web.md#restrict-destinations) apply to the initial page, links and each redirect. The reader runs no scripts, submits no forms, keeps no cookies and loads no embedded resources. It has no access to desktop browser tabs, saved credentials or remote debugging endpoints.
- A retained page is a copy from the approved visit. Navigate again to check for updates. Reader history has no disk cache. Disconnect when finished.

## Host integration

Create one disposable `WebReader` with `WebReader.CreateAsync` for the selected profile and secret set. Pass a new `ReaderTurn` to `WebTools.OpenAsync` on each authorized turn. Its `CheckAuthority` callback must verify the live route and permissions, throw if stale, and return the current secret values. Its `ReviewSnapshot` callback receives a `browser_publish` request whose `Details` contains the exact JSON result. Display all of it and require a fresh decision.

Opening a stale attachment fails before the first tool call. Use `EnsureReaderAsync` again immediately before dispatch. `ReaderAttached` indicates a successful attachment that has not been closed. Attached native turns disable automatic retries, fallbacks and automatic learning. The provider rechecks the grant immediately before each HTTP request, including summaries. These checks cannot recall a request that has already begun. The transport checks the active web policy, resolved search configuration, credentials and host authorization around approvals and before each GET. Reader operations share one navigation gate. Only a successful review can replace published state. Disposing a turn releases its HTTP client. Disposing the reader revokes attached turns and discards all pages.

Run `dotnet test tests/Hermes.Web.Tests -c Release` for offline HTTP fixtures, including simultaneous turns, denied and cancelled reviews, stale link references, changed credentials, redirects and disconnects.
