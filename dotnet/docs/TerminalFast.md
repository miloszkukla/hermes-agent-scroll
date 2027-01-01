# Choose the speed of direct replies

Open an attended private `hermes-dotnet chat` terminal and type `/fast`. The current choice starts at `normal`. Changing it never sends a test prompt, saves a profile preference or changes another window.

| Command | Request for this chat |
| --- | --- |
| `/fast` or `/fast status` | Show the current choice. |
| `/fast normal` or `/fast off` | Clear the selection immediately. |
| `/fast fast` or `/fast on` | Request fast processing for each generation in a direct turn. |
| `/fast auto` | Request fast processing for the first 60 seconds of each direct turn. |
| `/fast cold` | Use that 60-second window only for the first turn in an empty chat. |
| `/fast ultrafast` or `/fast ultra` | Request the ultrafast tier when the model and endpoint qualify. |

The command also accepts `priority` for `fast` and `standard`, `default` or `none` for `normal`.

## Review the cost

Check the profile, chat, protocol, full endpoint, model and mode in the review. Choosing a faster tier **can increase provider charges**. Eligibility uses local rules for supported direct OpenAI, Anthropic and xAI routes. Account access, pricing, actual service tier and speed depend on the provider. The prompt label shows the choice you requested. It cannot confirm which tier the provider served.

Type `y` at the fresh confirmation to accept. The editor discards queued keystrokes and ignores bracketed paste at the confirmation. `--yes` cannot approve a tier. Declining a change leaves the previous choice intact. The approved setting appears before the next prompt, for example `[auto] you ›`, even with the status bar off. Use `/fast off` to clear it.

## Which inputs use the choice

Only newly typed direct text in this conversation uses the approved mode. Each direct turn has its own window. Tool rounds and explicit `/steer` notes belong to the same turn. Time spent waiting for tools or approvals counts toward a timed window. Requests with a speed selection do not use automatic retries or provider fallback.

Pastes, recalled history, drafts, editor submissions, attachments, skill expansions, workspace references, retries, queued follow-ups, goals, loops and background operations use ordinary settings. You can still review or send these inputs. Use `/fast normal` before sharing a live reply. Commands cannot change speed during a reply or through steering or queue text.

Changing the model, switching chats, branching or closing the terminal clears the choice. If you approve a mode before the first message, only a new direct message can bind it to a new conversation. An unrelated action that creates a chat clears the pending choice. If the reviewed destination or credentials change, review again before requesting faster processing.

Global settings, unattended use, connected chats, editor protocol clients and managed GGUF chat do not accept this control. The real console needs the interactive editor and unredirected input and output. Terminal behavior was exercised on Linux using a synthetic provider without paid calls.
