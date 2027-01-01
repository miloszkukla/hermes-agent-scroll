# Reading a Mixture of Agents receipt

A mixture is a single private, text-only turn. The first approval covers two or three advisor requests. A second approval covers one aggregator request that includes the advisor replies. A new chat appears only after the first approval. Declining the second review leaves the advisors’ requests in the account history.

Only a successful final commit adds the original question and the aggregator’s answer to the chat. The receipt contains no advisor text, assembled prompt, credential, tool output or draft. The approved providers receive the text shown in their respective reviews. Existing drafts and the ordinary chat provider stay unchanged.

## Run outcomes

| Receipt | Meaning |
| --- | --- |
| Incomplete | The owner has not recorded a final outcome. The work may still be running or the process may have exited. |
| Completed | All reviewed calls succeeded and both chat messages were saved together. |
| Declined | The operator declined the aggregator request after the advisor phase. |
| Cancelled | The foreground operation ended. A provider may still return usage or charge the request. |
| Failed | No answer was committed. Check individual requests for reported usage. |

Each request has a separate status. **Unconfirmed** means a request was reserved immediately before dispatch but no outcome has been recorded. A crash at this boundary can leave the client unable to tell whether the provider received it. **Succeeded** and **Failed** describe individual requests, independently of whether the whole turn was saved. No receipt authorizes a retry.

## Reading the numbers

- Request counts include unconfirmed reservations. If a provider reports usage late, its tokens update that same request on its original UTC day. Cancellation cannot turn the late reply into a new message.
- Unknown usage is distinct from a measured zero. Token totals and any estimates include only reported figures. An estimate can therefore understate the final bill.
- The model totals already include advisor and aggregator requests. The route breakdown groups those same calls by provider identity and model. Adding the two views together would count them twice.
- A local route shows only its network origin. The route ID distinguishes configured destinations that share an origin. Native profile backup keeps the model, outcome, measured tokens and unknown counts while removing both the origin and route ID.

## Retrying or branching

Ordinary retry refuses a mixture prompt. Rewind stages an editable `/moa --` command, including when the original question began with a slash. Sending again requires new reviews and may incur new charges. A branch carries the prompt marker with its copied message. Its usage starts independently of the original request. A native profile backup preserves these markers.

A restored receipt is historical. It carries no active connection, provider selection or permission to resume unfinished work. A separately exported transcript is not a native profile backup and should not be used to reconstruct accounting or replay permissions.
