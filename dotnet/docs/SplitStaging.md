# Assemble local GGUF parts into a private model

Use this when you already have all the numbered parts of one text model on disk. Keep the originals in a trusted local folder. Hermes can create one standalone GGUF in your current profile. Assembly runs offline and leaves the original files in place. It does not start a program, select a provider or change a chat.

## Select the first part

For a three-part model, the folder should contain these three names.

```
forecast-00001-of-00003.gguf
forecast-00002-of-00003.gguf
forecast-00003-of-00003.gguf
```

In the [desktop model library](DesktopModelAssembly.md), choose the first file. In the [terminal](TerminalModelAssembly.md), supply the first file's absolute path.

```sh
hermes-dotnet local merge /data/models/forecast-00001-of-00003.gguf
```

Only the selected first name determines the input set. Hermes derives the remaining names in the same directory without scanning for similar files or following paths in model metadata. The part number and count each need five digits, with the lowercase `.gguf` extension. Supply 2 to 32 regular files totaling at most 1 TiB. The reader rejects missing or mismatched parts, links, special files, projectors and other companion weights. A metadata-only first file is supported. See [split file validation](SplitFormat.md) for the format checks.

## Check the review

Hermes keeps all the sources open, hashes every file and runs the actual merge writer into a SHA-256 calculator. This first pass creates no output file. Large models can take several minutes to read. The review shows each part's order, full path, length and SHA-256, then the destination, exact output length and output SHA-256. It also shows free disk space, a local model ID and an advisory CPU memory estimate.

Compare these details against a trusted source if you have one. A matching digest verifies the bytes you selected. It cannot establish authorship or guarantee the model will run. Decline if the order, hashes or destination are unexpected. A review that would hide sensitive text or exceed 64 KiB is refused.

Approval authorizes one assembly only. Hermes checks the sources again, streams the model into a private temporary file, and checks its complete hash and standalone GGUF header before publishing. The disk must have enough space for the output and at least 512 MiB left over. The originals continue to occupy their own space.

## Find the result or recover from interruption

The result appears under `models/model-<sha256>-<bytes>.gguf` in the active profile. On Unix the directory and file require owner-only permissions of `0700` and `0600`. Use the profile's model library or `hermes-dotnet local list` to find the copy. Listing inspects metadata. To recheck all bytes, use `hermes-dotnet local verify` followed by the copy's full path. Starting the model requires its own [launch review](Desktop.md#local-gguf-files).

Cancellation, a pause, a changed source or insufficient disk space before the final rename stops publication. A competing writer cannot replace an existing destination. Hermes removes its incomplete copy when the file can still be identified safely. A forced shutdown may leave a hidden `.import-*.part` file. The library ignores these files and never resumes assembly automatically. Check that no import is running before removing an abandoned temporary file. To retry, select the first part and review the newly computed details again.

Keep the profile and source folder under your control. These checks detect ordinary edits and replacements during assembly. A process with the same account privileges can still change files outside Hermes.
