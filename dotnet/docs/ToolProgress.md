# Choose how much tool progress to see

Type `/verbose` in a private terminal or desktop chat. Each use advances one step through `off → new → all → verbose → off`. The default is **all**, so the first use selects **verbose**. To select a level directly, include its name.

| Command | What appears |
| --- | --- |
| `/verbose off` | The final answer, with tool lines and intermediate assistant commentary hidden. |
| `/verbose new` | One line for each change of tool. Two consecutive file reads show one line. A read after a search appears again. |
| `/verbose all` | An entry for every tool call, including consecutive repeats. |
| `/verbose verbose` | A line for every tool result with completion or error status and elapsed time when available. |

Tool progress and logging are independent. Changing levels leaves terminal `-v` diagnostics, structured event output, approvals, stop controls, usage and the stored conversation unchanged. The native verbose display omits arguments, outputs and reasoning. It shows known built-in names and uses fixed labels for external or unrecognized tools. Time includes waiting for an approval and is measured between recorded steps. Older or partial pages can lack timing information.

## Focus view

Use `/verbose focus` to toggle, `/verbose focus on` to enter, `/verbose focus status` to inspect the setting, and `/verbose focus off` to restore the previous level. The retired `/focus` spelling only shows a hint.

Focus temporarily applies **off**. A focus indicator stays visible. After a turn the client reports the number of tool lines focus hid. From **new** it counts only changes of tool. From **off** there is no extra count. Choosing an explicit level or cycling exits focus. A cycle during focus advances from **off** to **new**.

Hermes saves the focus switch in the private profile’s `display.json`. The level lasts for this terminal or desktop window. Reopening with focus enabled starts from the default **all** level underneath. A display file with an unknown or invalid setting stays untouched.

![Focus hides the declined tool receipt while preserving the answer and count](images/focus-view.png)

## Where to change it

- **Terminal** — At the idle prompt, type the command directly. During a normal interactive reply, press `/` and enter the command in the live controls. An assistant text segment already in progress keeps its original streaming behavior, so changing levels cannot repeat or cut it off. A completed step already announced stays in scrollback.
- **Desktop** — In the idle composer, type the command or open **Ctrl+K** and choose **Cycle tool progress** or **Enter focus view**. An idle split pane updates with the current pane. A busy pane shows its effective mode and keeps it through the current turn. Returning to **all** reveals hidden receipts. Existing receipt details still require an explicit click. Attachment and generated image actions remain available.

Use a private chat on this device. Connected chats, group rooms, managed local-model sessions, batch requests, steering and queue entries cannot change this setting. Hiding progress leaves the same tool requests and results available to the model. Review the separate approval prompt before allowing any action.

## Offline checks

From the solution directory, use the .NET 11 SDK.

```sh
dotnet test tests/Hermes.Application.Tests -c Release --filter FullyQualifiedName~ToolProgress
dotnet test tests/Hermes.Cli.Tests -c Release --filter FullyQualifiedName~ToolProgress
dotnet test tests/Hermes.Desktop.Tests -c Release --filter FullyQualifiedName~ToolProgress
```
