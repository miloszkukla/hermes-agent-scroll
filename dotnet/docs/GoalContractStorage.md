# Saved goal contracts

A completion contract describes the expected result, the evidence to check, any constraints, the allowed scope and when to ask for help. Verification text is a description. Saving it does not run a command or grant permissions.

In the private chat, use `/goal contract` to inspect the saved terms. To remove one field, enter `/goal contract clear verification` or substitute `outcome`, `constraints`, `boundaries` or `stop_when`. Use `/goal contract clear` to remove all terms. Check the preview and approve the save. The objective and checklist remain. Clearing the last field restores the ordinary goal format. Removing the entire goal with `/goal clear` is a separate action.

## What survives a change

* A new or replacement goal starts paused with a fresh turn budget. Saving a proposal leaves the transcript, unsent draft and queued inputs untouched. The chat needs a separate [run approval](Goals.md).
* Ordinary edits and checklist changes preserve the contract. A reviewed contract edit pauses the goal, keeps its turn counts and last answer reference, and clears its previous verdict and wait. Changing the budget resets the count for the current run. The lifetime count remains.
* Running, waiting, pausing, resuming, completing and reopening a goal preserve its terms. A client that exited during a run may leave a running goal behind. Check its last effects and explicitly pause it before editing. A restart cannot resume the run on its own.
* Changes in another client can invalidate a review. Reopen the current status and review again. A newly queued message, active loop or running goal blocks publication. Removing a queued message or clearing a newly created goal does not restore a prior approval.

## Storage and compatibility

The active private profile stores the goal in `session_goals` in its local conversation database. The `criteria` column remains a JSON array for ordinary goals. This example shows the versioned object stored with a contract.

```json
{
  "version": 1,
  "criteria": ["Include the measured result"],
  "contract": {
    "outcome": "A concise comparison",
    "verification": "Check the reported totals",
    "stop_when": "Ask if the source is missing"
  }
}
```

Empty fields are omitted. The five contract fields accept one readable line each, up to 1,000 UTF-16 units per field and 3,000 combined. The checklist has at most 16 entries and 4,000 units combined. The stored JSON has a 48 KiB limit including escaping. Reads reject oversized columns, malformed UTF-8, unknown versions, duplicate keys and invalid fields. A damaged goal blocks replacement and execution. Preserve the affected database for recovery.

Saving checks the reviewed chat, chat revision and goal revision in one SQLite write transaction. Creation also advances the chat revision, even if the new goal is cleared before a second client saves. An interrupted or failed write rolls back the replacement.

An older client expecting only arrays cannot read a contracted goal. Before downgrading, use a current client to review and remove all contract fields, then verify the result with `/goal contract`. No automatic migration runs when opening a profile. [Profile backups](Backup.md) omit local goal state, including the contract.
