# Choose a conversation model and reasoning effort

Use the idle composer in a private desktop or terminal chat. These controls use the selected provider. They leave the provider configuration and default model unchanged.

```console
/model
/model org/model-name --session
/reasoning medium --session
/reasoning status
/reasoning reset
/model reset
```

| Command | Effect |
| --- | --- |
| `/model` | The terminal shows the current model. The desktop opens **Model for this conversation**. |
| `/model pick` | Open the existing terminal model picker or the desktop conversation form. The terminal picker can request the configured provider’s model list. |
| `/model ID [--session]` | Choose a model on the current provider. Use the complete ID, including any organization prefix or version tag. |
| `/model ID --reasoning LEVEL [--session]` | Review the model and direct-message reasoning together. A refusal leaves both choices intact. |
| `/model reset` | Review a return to the saved profile model, keeping the transcript. No flags are accepted. A missing default or different provider requires an explicit model choice. |
| `/reasoning` or `/reasoning status` | Show the current effort selection. |
| `/reasoning LEVEL [--session]` | Review an effort override for direct messages in the current private chat. |
| `/reasoning reset` or `/reasoning default` | Clear the effort override. The configured effort applies again, including a terminal invocation’s `--reasoning` value. |

The model is stored on the conversation when one exists. A choice for a new composer takes effect when the chat is created. In the terminal, `--session` ensures that `/new` uses the invocation’s normal model. A combined model and effort choice has this scope too. A plain `/model ID` retains the terminal’s existing behavior of carrying that model into a new chat. A resumed conversation keeps its saved model unless a startup override applies.

![Model and reasoning settings for a private chat](images/model-picker.png)

## Choose a level

The recognized levels are `none`, `minimal`, `low`, `medium`, `high`, `xhigh` and `max`. Use `none` or `off` to request disabled reasoning where supported. Use `reset` to remove the override. For example, a profile configured for `low` returns to `low` on reset.

The review shows the setting the native adapter would send. A provider can reject a level, impose its own limit or charge differently. Some adapters translate the level into a different name or a thinking budget constrained by the output limit. If the adapter would omit the setting, substitute a provider default or send only a verbosity preference, Hermes refuses the selection. The review does not query a vendor catalog.

The native controls decline unsupported options such as `--global`, `--provider`, `--once`, `--refresh`, runtime changes, `ultra` and `persistent`. There is no hidden reasoning viewer. `show`, `hide`, `full` and `clamp` leave the choice unchanged.

## Review and scope

![A review showing the destination, exact effort setting and possible charges](images/model-review.png)

![Reasoning indicator and reset action in the private chat](images/model-active.png)

The desktop shows the destination, model, applied setting and possible charges before applying a change. Use **Reset** above the composer to clear the active effort without replacing your draft. The terminal requires a separate response for a new effort, model reset, changed or unknown destination, or a known local rate increase. `--yes` cannot answer the review. Simple same-provider terminal switches retain their existing direct behavior. A review requiring confirmation needs the full terminal editor.

[Local rates](Usage.md) come from the selected profile’s optional `pricing.json`. Missing rates mean that Hermes cannot estimate those costs. The provider determines actual charges. A review expires after five minutes. Changes to the selected chat, queue, provider, credentials or applicable rates can invalidate it. If that happens, reopen the chat and review the current settings.

The effort override lives only in the current composer. It applies to ordinary direct text and its tool rounds. Reopening the chat, switching models or starting a new conversation requires a fresh selection. The terminal labels the prompt with the current effort. The desktop shows it above the composer.

Queued work, recalled or retried messages, file and skill submissions, automation, background jobs and other clients receive no effort grant. Resolve a held queue before changing the model or selecting an effort. In the terminal, resolve pending input with `/draft` or `/draft discard` first. A reviewed effort request disables automatic retries and provider fallback. Clear [processing speed](FastMode.md) before selecting effort and clear the effort before selecting speed. A connected owner, a shared conversation and a local GGUF server cannot use these private controls.
