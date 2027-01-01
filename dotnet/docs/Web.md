# Search the web and read pages

Web tools are off by default. In **Settings → Connections**, select **Configure** beside **Web search and extraction**. Select **Offer web tools in Ask mode**, choose a search provider or leave search off, then enable the page actions you want. Limit domains, cache time and page length as needed. Choose **Save connection**. The editor checks the settings locally without sending a query. Use **Edit JSON** for the underlying file or to correct invalid settings.

Use **Web sources** on the right or type `/sources` to search saved excerpts from this chat. The panel groups each excerpt with its title and URL. It uses up to 64 recent successful search, extraction or browser receipts, skipping incomplete results. Reading an excerpt makes no network request. **Review link** shows the destination before you decide whether to open it in your default browser.

The desktop also offers **Reading view** for Markdown and HTML in project files and code artifacts. The HTML view extracts static text without scripts, forms or embedded media. **Back** returns to the source. **Attach excerpt** on a project file copies the displayed text without the line-number column into a new draft attachment.

You can also put `web.json` beside `settings.json` in the active profile. The default profile lives in `<LocalApplicationData>/HermesDotNet/profiles/default`. Settings take effect at the start of the next interactive turn in **Ask** mode. Read-only chats, chat-only mode, unattended jobs and workspace-only turns skip these tools.

## Read public pages

A minimal profile enables `web_extract` without a search service.

```json
{
  "enabled": true
}
```

Ask Hermes to read a public HTTPS URL. The approval dialog lists the URLs Hermes plans to request. It asks again before following a redirect to another host. Declining a call prevents the request. The model may receive page text, links and titles, so approve only pages you are comfortable sharing.

## Browse public links

Browser tools have their own opt-in. Enable them alongside direct extraction with the following profile.

```json
{
  "enabled": true,
  "browser_enabled": true
}
```

Ask Hermes to open a documentation page, follow a named link, and return to the guide. All five actions require approval. Check the actual destination in the approval prompt, since a page can give a misleading label to a link.

| Tool | Action |
| --- | --- |
| `browser_navigate` | Read a public HTTPS `url` and return the first text snapshot, including navigation links. |
| `browser_click` | Follow an ordinary link using its `ref` from the current snapshot's `links` list. |
| `browser_snapshot` | Show the current screen again. Set `full` to `true` for up to three consecutive screens. |
| `browser_scroll` | Move one screen in the requested `direction`, either `up` or `down`. |
| `browser_back` | Restore the previous page and its scroll position. |

Navigation and clicks use HTTPS GET requests with the same destination checks and redirect approvals as direct extraction. Snapshot, scroll and back use the in-memory copy. A failed or declined request leaves the previous view intact. Each screen contains up to 4,000 text characters and 32 link references. A page can expose up to 250 links. Large results can be shortened to fit a 48,000-character JSON response.

By default, Hermes keeps the last eight pages, including the current page, for the current turn. Link references apply only to the displayed snapshot. A different chat, a new turn or a reload needs fresh references. The browser keeps this temporary history even when the search and extraction cache is disabled. Normal tool results can still appear in the saved transcript.

For follow-up questions across turns, [connect a private public-page reader](ReaderTransport.md) with `/browser connect`. Each result gets a separate review before the model sees the snapshot and links. The reader retains the last approved view until it changes or you disconnect.

This text browser does not run JavaScript, render CSS, submit forms, accept cookies or load embedded resources. Text snapshots can differ from a graphical browser. The browser cannot use an existing sign-in, fill a field or control a desktop tab.

## Add search

Choose one backend. For a keyed Tavily search, set `TAVILY_API_KEY` in the environment before launching Hermes and use the following profile.

```json
{
  "enabled": true,
  "search_backend": "tavily",
  "extract_backend": "direct",
  "extract_char_limit": 15000,
  "timeout": 30
}
```

| `search_backend` | Configuration |
| --- | --- |
| `tavily` | Reads `TAVILY_API_KEY`. To explicitly request keyless access, add `"keyless": true`. Availability depends on the service. |
| `brave-free` | Reads `BRAVE_SEARCH_API_KEY`. |
| `searxng` | Set `SEARXNG_URL` or add `"searxng_url": "http://127.0.0.1:8080"` for your own instance. JSON responses must be enabled. |
| `none` or omitted | Disables search. |

For a keyed backend, `"key_variable": "MY_SEARCH_KEY"` selects a different environment variable. Keep the actual key out of the profile. A missing key disables that search backend and leaves direct extraction available. Hermes does not silently send the query to a second provider. Use `"extract_backend": "none"` for search alone.

Before each `web_search`, review the provider, query and requested result count. Hermes returns titles, URLs and snippets. Search accepts a limit from 1 to 100 and defaults to 5. Nearby limits can share a request for 10, 20, 50 or 100 results. The Brave and Tavily adapters request at most 20. Empty searches and unreadable pages return errors so the model can distinguish missing evidence from successful retrieval.

## Restrict destinations

```json
{
  "enabled": true,
  "allowed_domains": ["example.org"],
  "blocked_domains": ["private.example.org"],
  "cache_enabled": false
}
```

Domain lists apply to page requests, redirects, links and search hits. Use ASCII DNS names without schemes or wildcards. Each entry covers the domain and its subdomains. A block takes priority. The search provider itself is configured separately.

Direct extraction accepts public HTTPS pages on port 443. Hermes checks the URL for common secret patterns and refuses the entire batch if it detects credentials. It rejects private, loopback and special-use addresses, validates every DNS answer before dialing a returned IP and checks each redirect. The configured SearXNG search endpoint alone can use loopback. Web tools disable proxies, cookies and automatic redirects. Networks that require a proxy may need a different route.

## What comes back

- `web_extract` accepts one to five URLs and keeps input order, including per-page errors. HTML extraction reads the main article or page body without running scripts or fetching embedded assets. Text, Markdown, JSON and PDFs with existing text layers are supported. JavaScript-only pages, interactive logins and scanned PDFs need another reader.
- `char_limit` selects 2,000 to 90,000 characters per page. The profile default is 15,000. Large pages return both ends and a `next_offset` value. To read more, call `web_extract` on that single URL with `offset` set to the returned value. The combined JSON response stays under 100,000 characters.
- A search response can contain up to 1 MiB of decoded data. Page downloads are capped at 2 MiB for HTML or text and 4 MiB for PDFs. Extraction accepts at most 300,000 text characters and 64 PDF pages. It performs no OCR. Each search or page has a `timeout` of 1 to 120 seconds, default 30. A page may follow at most four redirects.
- Successful results can be reused during the current turn. Every call still needs approval. `cache_ttl_minutes` defaults to 20 and accepts 1 through 1,440. Set `cache_enabled` to `false` to request fresh data. The cache is in memory and expires at the end of the turn. No page text files are written to the workspace.

## Scope and verification

This port follows the [original Hermes web tool interfaces](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/web_tools.py) and a read-only subset of the [browser actions recognized by Hermes](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/acp_adapter/tools.py). It implements three search adapters, direct extraction and text navigation using [AngleSharp](https://github.com/AngleSharp/AngleSharp) and [PdfPig](https://github.com/UglyToad/PdfPig). Managed search routes, additional vendor plugins, scripted browser automation and a persistent disk cache are outside this implementation.

Run `dotnet test tests/Hermes.Web.Tests/Hermes.Web.Tests.csproj` from the repository root. Tests use synthetic DNS answers, in-memory HTTP responses and generated PDFs. They make no requests to live providers and require no real keys.
