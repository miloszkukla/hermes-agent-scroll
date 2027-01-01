# Quote an earlier message

In an idle private chat on this device, choose the arrow beside Copy. The button reads **Reply to this response** on a Hermes answer or **Reply to this message** on your own text.

1. In **Quote a message**, select the part you want to quote. Leave the selection empty to use the whole message. The read-only view shows the original text, including any Markdown.
2. Check **Quote sent with your next reply**. Hermes collapses whitespace to a single line and shortens long excerpts with an ellipsis. The preview has room for 240 UTF-16 units and keeps surrogate pairs intact.
3. Choose **Use quote** or **Replace quote**. The composer shows **Replying to Hermes** or **Replying to yourself**.
4. Type your own reply and choose **Send**. To keep just your draft, click **Remove quote** (×) first.

![After selecting part of a reply, review the exact single-line quote](images/quote-selection.png)

Selecting a quotation does not contact a model or change your saved draft. Each window can keep pending selections in up to eight open local tabs. Closing a tab forgets the selection and preserves the ordinary draft. A saved reply shows a header above your words. Click it to open the original message.

## What is sent

The model sees a short note with the excerpt and whether you quoted your own words or a previous answer. The note precedes the text you typed. Embedded reply delimiters are neutralized. The quotation is context, never a tool approval.

The same note accompanies tool rounds in this turn. It counts against the input budget each time, so a long conversation may need compression sooner. If the note and request cannot fit together, Hermes stops instead of quietly dropping the quote. Automatic and manual summaries use the ordinary transcript. The note is excluded from subsequent turns, retries, history searches, learning and delegated work.

The original message and your answer are still ordinary conversation history. The model may already see the original in that history, and its answer can repeat words it saw. Removing a pending quote does not delete the original message.

## Availability and privacy

- Choose a complete, saved text message of up to 64 KiB in UTF-8. Attachments, expanded workspace snapshots, automatic prompts, hidden reasoning, tool records, reviewed mixture questions and detected credentials are excluded. Check sensitive details yourself before sending.
- Send plain text through the chat’s existing provider and model. Finish active or queued work first. Keep files, commands, workspace references, steering, live viewing, browser connections, temporary speed or reasoning selections and [input history](InputHistory.md) separate. Quoted sends do not retry failed requests or switch to fallback providers.
- If the message, account, model, provider or local conversation changes, check the chat and select the quote again. Moving a tab to another profile or copying a conversation database cannot transfer a pending selection.
- The private database stores a small display header separately from your unchanged message. The two are saved together before generation. A failed provider call can therefore leave a visible unanswered message. Review the conversation before trying again.
- The header remains local to that conversation and database. It survives ordinary reloads and context compression. Branches, imports and [portable profile backups](Backup.md) carry ordinary conversation text without the quote header. A quote does not create a reusable instruction or grant.
