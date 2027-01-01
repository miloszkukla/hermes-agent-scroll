# Verify a profile model

In the desktop app, open `/local` → **Model library…** → **Profile copies** and select **Verify copy** beside a model. **Use file** is a separate action. Verification leaves the selected model, active runtime and provider settings alone. See [Desktop model assembly](DesktopModelAssembly.md).

In a [terminal](TerminalModelAssembly.md), use the same profile that holds the copy. Replace `FILE.gguf` with the absolute path of an existing profile copy.

```sh
hermes-dotnet -p research local verify FILE.gguf
hermes-dotnet -p research local verify FILE.gguf --json
```

The result includes the model ID, filename, byte count and full SHA-256. JSON uses `model`, `fileName`, `fileBytes` and `sha256`. The standalone verifier opens no chat databases. The check works while dispatch is paused. It reads the whole file in small blocks and can take time on large models. Cancelling leaves the file untouched.

## What gets checked

- A staged or assembled copy belongs directly in the active profile’s `models` folder. Its name must be `model-<64 lowercase SHA-256 hex digits>-<decimal bytes>.gguf`. The byte count must match the file exactly.
- The model directory and file must belong to the current user. Unix permissions must be `0700` for the directory and `0600` for the file. On Windows Hermes checks the owner SID. Keep the profile under a private access policy.
- Hermes rejects links, special files, nested copies and unsupported GGUF roles. It holds the opened file and directory identities while checking the content and rechecks them before returning.
- The library list uses metadata to stay responsive. Appearance in the list does not certify the tensor bytes. Verification compares a fresh digest of the entire file with the digest in its name.

## Launch checks

The shared local launch path checks a managed copy before showing the launch review, even for a manually entered path. The review shows the model SHA-256 separately from the executable’s digest. Once you approve, Hermes hashes the model again and checks the approved identities at startup. A new launch always repeats these checks. Verification alone gives no execution permission.

Ordinary external GGUF files still use the external-file inspection and approval flow. A backup moved outside profile storage with its original staged filename keeps the size and SHA-256 checks at launch. Only a copy in the chosen profile is eligible for `local verify`. To launch a model still held in a sibling profile’s library, select that profile first.

A matching digest confirms consistency with the filename. A person able to replace both the file and its name could supply a different matching pair. Check the original source and compare with a trusted publisher digest when available. If verification fails, stop and check the original file, permissions and path. Stage a trusted copy again. Hermes never repairs a mismatch, renames the file, downloads a replacement or starts a server during verification.
