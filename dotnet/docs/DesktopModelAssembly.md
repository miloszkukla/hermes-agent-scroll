# Assemble and verify local models

Enter `/local` in a private desktop chat on this device to open model setup. Assembly and verification read files you already have. They make no network requests and leave the chat, draft and default provider in place.

If a local model is already running, `/local` returns to its chat or offers to stop the server. Open setup again after stopping it.

## Assemble a split GGUF

1. Keep all parts in the same folder. Select **Assemble parts…** and browse to the first file. For example, a set of three starts with `guide-00001-of-00003.gguf` and ends with `guide-00003-of-00003.gguf`. Use the lowercase `.gguf` extension. Hermes looks for the other numbered files automatically.
2. Select **Review parts**. Hermes reads the set, checks the GGUF metadata and computes SHA-256 checksums for the inputs and the proposed output. This can take several passes over large files.
3. Check each numbered path, size and digest. Scroll down to check the destination in the current profile, output size and checksum, free disk space and estimated RAM. Select **Deny** to return without making a copy.
4. Choose **Assemble copy** to authorize that one local copy. Hermes checks the sources again, writes a standalone GGUF and verifies it before publishing. The original parts stay in place. Hermes refuses to replace an existing file.
5. After success, the new file is selected in setup. Choose **Inspect file** to check its header and estimated memory use. On a supported Linux host, choose a trusted `llama-server` executable and **Review launch** separately. Only **Launch once** authorizes starting the server.

![Review the combined file and its destination before assembly](images/model-assembly-destination.png)

The progress percentage applies to the current step. **Cancel** stops an unfinished operation and returns to the previous selection. If cancellation coincides with completion, check **Model library… → Profile copies** for the finished file. A missing, changed or invalid part requires a fresh review.

![Inspect the digest and size of a verified copy](images/model-assembly-verified.png)

Use **Copy to profile…** for a single existing GGUF. You can also inspect that file in place. In the [model catalog](ModelCatalog.md), **Assemble first** means the estimate assumes one combined file. A memory estimate neither downloads the model nor guarantees it will run.

## Verify a profile copy

Choose **Model library… → Profile copies → Verify copy** beside an assembled model or a previously copied single file. Hermes reads the entire file and compares its size and SHA-256 to the saved copy identity. You can cancel this check. A successful check displays a selectable digest for comparison with a trusted source.

Verification checks file integrity. It cannot establish who published the model or whether it is safe to run. If a check fails, reopen the library and check the file before proceeding. Verification leaves the setup selection unchanged and grants no launch permission. **Use file** returns to inspection.

## Limits

Assembly supports local text GGUF v2 or v3 sets of 2–32 numbered parts totaling at most 1 TiB. Keep at least the output size plus 512 MiB free on the destination volume. Files must be ordinary, readable and stable through approval. A set of unrelated files, an adapter, a projector or an extra prediction head cannot be used as parts of the text model. The complete review must fit within 64 KiB of UTF-8 text. If paths make it too long, use a shorter local folder.
