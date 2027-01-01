# Check split GGUF assembly with llama.cpp

Use this opt-in integration check on Linux with the .NET 11 SDK, the repository’s normal build dependencies and a trusted local CPU build of llama.cpp. It runs outside the regular test suite. It generates its own 115,744-byte model and uses no model download, Python installation, provider account or existing Hermes profile.

**Supplying the two paths authorizes the check to run those native programs with your account’s permissions.** Verify the binaries and their companion libraries first. Use direct, absolute paths to the regular files named `llama-server` and `llama-gguf-split`. Avoid symbolic links, set-ID files and executables writable by other users. Keep the libraries in the layout expected by the local build. The child processes use a clean environment.

From the repository root, substitute your local paths in this command.

```bash
DOTNET_PROCESSOR_COUNT=1 dotnet run --file scripts/CheckModelAssembly.cs -c Release --disable-build-servers -- \
  --server /opt/llama/bin/llama-server \
  --split /opt/llama/bin/llama-gguf-split
```

The check requires private temporary storage with over 512 MiB available, readable process and TCP socket information in `/proc`, and the usual managed launch utilities `setsid`, `setpriv`, `sh`, `kill` and `rm`. Local loopback must be available. The project’s first .NET restore may need its NuGet cache populated. No llama.cpp binaries or weights are bundled.

## What it checks

1. A deterministic single-block FP32 model maps ordinary tokens to `OK` and then to the end token. Its expected SHA-256 is `b2d2a473fe6422e8c1a54ceb74eb13abbfb976ac0f9f6e03a556a5e786059afa`. The script first declines and then accepts staging of the original file in a disposable profile.
2. The supplied splitter runs with `--split-max-tensors 3`. The first run produces four regular parts. The second adds `--no-tensor-first-split` and produces five parts, starting with metadata alone.
3. An independent fixture reader checks split numbering, all 23 typed metadata fields, tensor names, shapes, FP32 type, offsets, padding and every weight. The script declines and then approves each assembly in a separate disposable profile, checking the source paths, lengths, checksums and intended destination. Hermes reassembles the file. The result must match the original byte for byte and pass managed-copy verification.
4. A separate launch review checks the executable path and digest, assembled model path and verified digest. The check declines the first launch, confirms no chat was created, then approves a new CPU launch with a 4,096-token context. It requires the exact answer `OK`, checks the saved conversation and stops the server.
5. The script changes one tensor byte in each disposable assembled copy. Both verification and launch must reject the change before any new launch approval.

A successful run exits with status zero and reports `answer OK · stopped` and `changed tensor refused before launch review` for both layouts. The check removes its temporary fixtures and profiles on exit. It was exercised with llama.cpp build `b12969`. Other builds must support the same split options and managed server protocol. This small fixture checks assembly and launch behavior only. It cannot measure a real model’s quality or hardware requirements.
