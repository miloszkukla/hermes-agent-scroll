# Saving a public split GGUF

Choose the first numbered part of a complete text model in the [desktop model library](DesktopModelHub.md) or the [terminal](TerminalModelHub.md). The collection must describe one repository revision. You can also [assemble files you already have](SplitStaging.md) entirely offline.

## Two separate decisions

1. **Download the parts.** Check the publisher and license, repository, commit, paths, byte counts and SHA-256 digests. Approving this step permits those downloads into private temporary storage. It does not publish a model.
2. **Save the assembled model.** After verifying every part, Hermes computes the exact bytes that a standalone GGUF would contain. The final review shows the source list again, the destination in the active profile, output size and SHA-256, peak disk space and a RAM estimate. Check these values before approving. Declining discards the temporary parts. A future attempt downloads them again.

Transfers finish before the second review. Approving the save requires no further network access. The model stays in the private library until you remove it. Installation does not run an executable or change a chat provider.

## Storage and validation

The initial estimate covers the download, an output copy, up to 64 MiB for the header and extra space for tensor alignment. For a build with many small tensors, the padding allowance can approach 512 MiB. Hermes also requires 512 MiB to remain free. During transfer, the check includes outstanding bytes and space for the output. Once the layout is known, the review uses the actual part and output sizes. Other applications can consume disk or RAM in the meantime, so Hermes checks free space again before publication.

Hermes keeps all temporary files open on the same filesystem as the selected profile. Remote paths are labels only. No shard becomes a named GGUF in the library.

- **Linux x64 and arm64** require a local filesystem supporting `O_TMPFILE`. Shards have no directory entry, no access permission bits and no link that can be published later.
- **Windows** uses newly created random temporary names with exclusive sharing and delete-on-close handles under the pinned folder.
- **Other systems** refuse split downloads before requesting any model bytes. Metadata browsing and importing supported local files are separate actions.

Closing the temporary handles releases the shards, including after process termination. The [GGUF reader](SplitFormat.md) checks split numbering, model role, metadata and tensor ranges. Hermes hashes each held file again after approval, writes a private staging file, reads it back and verifies the planned header, size and digest. Only then can it publish the final filename. A competing installer keeps its own file. Cancellation, pause, an invalid part or a failed integrity check stops publication. An abrupt shutdown during the last copy can leave a staging file without a GGUF name.

A matching digest confirms the reviewed bytes. A publisher can supply both a model and its digest, so this check cannot establish authorship, safety, license terms or compatibility with your inference engine.
