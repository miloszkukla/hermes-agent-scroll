# Check Linux client lifetimes

Run [CheckClientLifetimes.cs](../scripts/CheckClientLifetimes.cs) from the repository root with .NET 11 and Linux util-linux `/usr/bin/setsid`. Choose a local filesystem for temporary files that supports SQLite and file locking.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet run --file scripts/CheckClientLifetimes.cs -c Release
```

The script references the existing application project. It needs the usual SDK and build dependencies. All model calls go to an in-process fixture. No account, external provider, gateway or existing profile is needed.

Each case starts an owner and an observer in separate Linux sessions under the same user. They share one disposable profile. Their working directories, `HOME`, `XDG_RUNTIME_DIR`, `TMPDIR`, `TMP` and `TEMP` are distinct. The launcher clears both child environments before setting the runtime and fixture paths. It cleans up the child processes and temporary tree on success, check failure or cancellation.

## What the observer verifies

The owner delegates a task, starts two [background jobs](SideJobs.md) and approves a staged memory proposal. It holds the library lease between claiming the proposal and writing to disk. The observer must see one running worker, two running jobs and a live publication that it cannot apply or discard.

* **Orderly exit** releases the lease and finishes the worker. The observer requests one cancellation and verifies that a duplicate stop fails. Only the owner cancels the provider token. Both fixture providers deliberately keep running, so a third job must be refused before cancellation, after cancellation and after the owner disposes its host. The owner then exits normally. The two job receipts stay cancelled, the worker stays completed and memory contains one copy of the note.
* **Crash** kills the fixture owner while the three provider calls and the publication claim are live. The observer must see interrupted worker and job records. The proposal can be inspected and dismissed. It cannot be applied again, and the memory library stays empty.

The observer checks recovery again after closing and reopening its host. There must be no automatic provider calls. Both slots must accept new, explicit work after owner exit. A successful run exits with status zero and prints four lines.

```console
orderly live worker=Running side=Running,Running library=Applying
orderly passed with capacity restored and no replay.
crash live worker=Running side=Running,Running library=Applying
crash passed with capacity restored and no replay.
```

## Regression signature

The original native implementation used .NET named mutexes for these lifetimes. On Linux, clients opening the same database could fail to see each other's mutexes. Before the fix the first check reported `worker=Interrupted side=Interrupted,Interrupted library=Interrupted` while the owner was still running.

On the .NET 11 Linux test host, sharing only `XDG_RUNTIME_DIR` made both cases pass on the old code. Sharing only the temporary directory still failed. These controls used distinct home directories and process sessions throughout. This explains why ordinary same-environment process tests missed the bug.

Keep the child environments separate when diagnosing failures. This check covers clients on one Linux machine using a shared local profile. It does not simulate network filesystems, separate operating-system users or mixed application versions.
