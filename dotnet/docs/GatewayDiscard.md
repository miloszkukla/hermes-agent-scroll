# Reconciling a lost gateway turn

After an owner restarts, an admission marked `unknown` can block later prompts. A tool may already have changed a file or contacted another system. Check the original conversation and any external effects before deciding. Never resubmit the prompt to test whether it ran.

Open the exact chat on the original gateway and profile. In the [connected terminal](TerminalDiscard.md), use `/discard ADMISSION_ID` with the full, case-sensitive admission ID. The desktop also offers a picker with `/discard`. Review the whole execution. **Choosing one ID can settle several admissions.** A stored answer may be committed, or the execution may be marked interrupted. Neither outcome undoes external work.

The original Python owner can start waiting and newly arriving work immediately. Its protocol checks the selected admission and execution generation. It cannot atomically freeze the waiting list between confirmation and resolution. The native owner also checks the reviewed group, waiting IDs, queue hold, current generation, subscription and owner epoch. Explicitly held native work stays held.

## Client integration

1. Call `ReadDiscardAsync` on an idle, mounted operator chat. The client polls the owner without replacing the displayed transcript. It refuses hidden, incomplete, automated, live or ambiguous work.
2. Select an exact ID with `snapshot.Review(id)`. Display the connected profile, owner and all of `review.Details`. Ask the operator for an individual decision. A declined review needs no write.
3. Call `ResolveUnknownAsync(review)` once. The client rechecks the full evidence and verifies the returned terminal receipt. Refresh the conversation after confirmation. A user message in `InterruptedSequences` retains its text. A live `InterruptedSequence` identifies the same row.
4. On `GatewayDiscardUncertainException`, **do not retry**. Reconnect to the same authority if necessary. Use `ReadDiscardReceiptAsync` for every reviewed admission, then refresh the original chat. Verify that every receipt agrees with the others and the new pending state. If all are still unknown, a new review and decision are required. If evidence conflicts or the original authority cannot be verified, leave the outcome unresolved.

This operation applies only to owner-identified gateway admissions. Local drafts, active turns, HTTP run records, detached workers and ordinary waiting inputs use separate controls.
