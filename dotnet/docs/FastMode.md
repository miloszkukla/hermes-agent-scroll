# Review processing speed

Use `/fast` in a private desktop chat to open **Processing speed**. In the [interactive terminal](TerminalFast.md) it shows the current choice. In either client, `/fast status` checks the selection without contacting a model.

**Faster processing can increase provider charges.** Review the protocol, endpoint, model, profile and conversation before accepting. A selection is a request to the provider. It does not show whether an account qualifies, what it will cost or how quickly a reply will arrive.

| Choice | Applies to |
| --- | --- |
| `/fast normal` or `/fast off` | Clear the selection. Normal provider behavior resumes. |
| `/fast fast` or `/fast on` | Each generation in a direct turn, including subsequent tool rounds. |
| `/fast auto` | Generations that start within the first minute of each direct turn. |
| `/fast cold` | The first minute of the first turn in an empty conversation. Older user, assistant or tool messages count even after compaction. |
| `/fast ultrafast` | An additional service tier restricted to eligible models. `/fast ultra` is the short form. |

![A local review showing an example model, destination, mode, time window and price warning](images/speed-review.png)

In Avalonia the current selection appears above the composer. Use **Normal** to clear it. A model change or change of project clears the choice. Switching to another conversation gives it an independent selection. Closing or reopening the conversation does not restore an earlier permission from disk. A newly approved choice can be used in a fresh chat after its first direct message creates the chat.

![The requested mode, higher-charge reminder and Normal button remain visible after a reply](images/speed-active.png)

## Which requests change

A direct text message uses the selected route. Tool approvals and execution time count against the same one-minute window. Steering continues that turn. A timed window can expire between model requests. An in-progress request keeps its original tier.

An attachment, expanded file or skill, prompt editor submission, queue item, retry, side task, summary or automated turn does not inherit the speed request. To share the next live reply, clear the choice first. Connected sessions, the managed local model and global speed changes are outside this control. Check [transport coverage](FastTransport.md) for eligible direct routes and provider differences.

If the reviewed key, route or relevant settings change, review the mode again. When a selection is active there is no automatic retry, downgrade or provider fallback, including after a timed window closes. An error after dispatch can still incur charges. Check [usage](Usage.md) before repeating the request.

## Review usage

The [service tier breakdown](FastAccounting.md) separates requests from reported tiers and flags incomplete usage. An absent report leaves the actual tier unknown. Ordinary rate cards do not estimate the cost of faster service. Separate groups already contribute to the total token counts.

![Synthetic usage groups showing tier responses, unpriced tokens and missing counts](images/service-tiers.png)
