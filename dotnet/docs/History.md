# Find earlier conversations

Ask Hermes a question such as *What did we decide about the installer last week?* In an interactive chat with **Ask** permissions and the **History** toolset enabled, Hermes can request permission to run `session_search`. Review the arguments before approving. The search runs locally. The selected excerpts become tool results in the current chat and may be sent to its model.

Search uses the current profile's SQLite database. By default, summaries combine short excerpts from the beginning and end of the selected text. They require no additional model call. Treat them as a way to find the original messages.

## Search directly

On the desktop, choose **Recall earlier chats** beside the conversation list, use **Ctrl+Shift+H** or enter `/recall` followed by a query. Filter by start time or speaker and choose **Open chat** or **Open beside**. Copy a result link to return to the same conversation and message. Search results stay local until you choose to share them.

In the terminal, use `hermes-dotnet sessions recall "installer signing" --after 7d` or `/recall installer signing` in a chat. The [CLI](CLI.md) lists additional filters.

## Request a cited model summary

This optional extension is off by default. In desktop **Settings → Behavior**, enable **Offer model summaries of earlier chats**. Direct searches still run offline. During an interactive chat, you can ask Hermes to summarize an earlier decision and cite the messages behind it.

1. Review the initial `session_search` request. The agent can add `"summarize": true` to a query, session read or message window.
2. Hermes selects user and assistant excerpts locally. A second dialog shows exactly which excerpts would go to the selected model. Approval makes one additional request, which may incur provider charges. Declining withholds the excerpts from both the summary request and the returned tool result.
3. Check each numbered point against its source. Hermes verifies that the quoted phrase appears in the approved excerpt, then adds the original session link and message ID locally. Paste the link followed by a space and `#` plus the message ID into **Recall earlier chats** to open that passage. This check cannot establish whether the model interpreted the quote correctly.

The extra request includes up to 12 excerpts of at most 1,000 characters each. It replaces profile links, common contact details and other recognized private values with masks. The request uses temporary source numbers and omits titles, stored IDs, tool results, attachment data and hidden fields. The model receives no tools. The serialized excerpts fit within 12,000 characters and the entire request within an estimated 4,096 input tokens or the remaining model budget, whichever is smaller.

Hermes waits up to 60 seconds for the provider. It accepts up to five points of 400 characters each, with an exact quote of 8 to 180 characters for every point. If a source is missing, a quote fails the check or the response is malformed, the tool withholds the summary and excerpts. Approved summaries and their supporting quotes can appear in the current transcript.

## Choose a search

| Request | Example arguments | Result |
| --- | --- | --- |
| Browse recent conversations | `{}` | Up to ten recent chats, with titles, dates, previews and session links |
| Discover matching conversations | `{"query":"installer signing","after":"7d"}` | Up to three matching conversation families by default |
| Search one conversation | `{"session_id":"…","query":"signing","role_filter":"user"}` | Matching user messages and their stable IDs |
| Read a transcript | `{"session_id":"…"}` | Up to 30 messages, or the first 20 and last 10 of a longer transcript |
| Read around a message | `{"session_id":"…","around_message_id":125,"window":4}` | The selected message and up to four neighbors on each side |

Use the returned `session_id` or `@session:profile/id` link in place of `…`. To inspect a result, pair its owning session ID with its `match_message_id`. To move through the transcript, use the first or last returned message's `id` as the next `around_message_id`. The anchor wins if a query is also provided. The window defaults to five messages on each side and allows up to 20.

## Narrow the results

- Ordinary words are matched together. Use double quotes for an exact phrase. Uppercase `AND`, `OR` and `NOT` combine terms, for example `installer NOT windows`. A final asterisk in `deploy*` finds words beginning with that prefix. An unquoted, multiword discovery query with no matches can retry once with any of its terms. The response flags that retry with `relaxed`.
- Discovery uses the SQLite trigram index for matching text and also checks conversation titles. Short terms such as `CI` can use a literal scan. Set `sort` to `newest` or `oldest` for chronological results. Set `limit` from 1 through 10.
- `after` includes the given start time. `before` excludes it. Both apply to the conversation's creation time. A date like `2026-07-01` means midnight UTC. ISO timestamps with offsets and relative durations such as `24h`, `7d` and `2w` also work.
- `role_filter` defaults to `user,assistant`. To read tool text, explicitly include `tool`, for example `"user,assistant,tool"`. Keep the same role filter when following a message ID.
- A user-role message marked `automatic_goal: true` contains a recognized standing-goal reminder. It stays visible in the transcript. Hermes excludes marked rows from the optional model summary request.
- The transcript includes approved [local workspace references](WorkspaceReferences.md). Hermes removes those attached sections before selecting source text for an optional model summary.
- With `detail` set to `adaptive`, the top result includes context around the match and short excerpts from the ends of the chat. Other results include their anchors. Choose `full` to request context for every result. An oversized response can reduce excerpts and context to keep each anchor available.

## Branches and compaction

Discovery groups native branches by their oldest available ancestor. The hit identifies the owning session, its parent when present, and the lineage root. Supply up to 20 previously seen IDs in `exclude_session_ids` to omit their families from browsing or discovery.

A direct read or message window stays in the selected session. Searching a specific session also stays there by default. With both `session_id` and `query`, setting `include_lineage` to `true` includes ancestor conversations. A parent can contain turns added after branching. Descendant and sibling conversations remain outside that search.

When the agent requests a search, the current chat's live messages are already in its context and are excluded. Direct operator searches can include those messages. Originals retired by [context compaction](Context.md) remain available for recall. The hidden summary used for model replay stays private. Archived chats are excluded until restored.

## Privacy and limits

The reader omits system and developer messages, drafts, separate reasoning fields, raw tool arguments, attachment data and previous `session_search` tool results. It removes common hidden reasoning tags and masks recognized credentials and configured secrets before presenting excerpts or confirming matches. These filters cannot identify every confidential fact. Only approve searches whose results can be shared with the current model.

Queries accept up to 512 characters and 12 terms. Candidate selection considers up to 300 title and 300 message hits, prioritizing distinct chats. Individual message bodies over 128 KiB are omitted before display or matching. JSON responses are limited to 24,000 characters, and the reader interrupts a long-running search after eight seconds. A missing result can reflect these limits, the current profile, or the selected filters.

The five local modes follow [Hermes session search](https://github.com/miloszkukla/hermes-agent-scroll/blob/3adeaf6889d7de273a430f43b72c1df0ed474d2e/tools/session_search_tool.py). This implementation uses native session IDs and profile-local reads. Model-assisted summaries are an extension of the native port. Run `dotnet test tests/Hermes.History.Tests/Hermes.History.Tests.csproj` to exercise temporary SQLite databases and fake providers offline.
