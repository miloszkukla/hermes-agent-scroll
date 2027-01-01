# Public model hub connections

The local model library can search public GGUF listings, inspect a named repository and download one reviewed build. Each action needs its own approval. Opening the library, filtering the offline catalog and importing an existing local file stay offline.

**Review the publisher and license before downloading.** The commit identifies a repository revision. A separate LFS SHA-256 digest and byte count identify each file in that revision. A publisher can supply both a model and its digest, so a match establishes transfer integrity only. A successful transfer still needs local GGUF checks before publication. Downloading never launches a model.

## What goes over the network

| Action | Information sent |
| --- | --- |
| Search | The search text and a request for the top 20 GGUF repositories by downloads |
| Inspect | The exact owner and repository, requesting file metadata |
| Download | For each file in order, the repository, full commit and relative filename |

Use public search terms only. The destination sees the network address of the connection and the fixed client name `hermes-local-models`. Requests carry no profile ID, workspace, chat history, account sign-in, API key, cookies or trace headers. The transport bypasses proxies and never tries alternate credentials. Networks that require an authenticated proxy may block access.

Search and inspection use HTTPS on `huggingface.co` at port 443. Neither follows redirects or pagination. Search returns one page. A paginated repository response cannot establish a complete manifest. Metadata must be JSON, uncompressed and at most 4 MiB. See [Model hub metadata](ModelHubMetadata.md) for grouping and eligibility.

## File delivery

Each member starts at `https://huggingface.co/OWNER/REPOSITORY/resolve/COMMIT/FILE`. The client accepts a direct success or one 302 or 307 redirect to `https://us.aws.cdn.hf.co/xet-bridge-us/`. The latter requires matching revision, linked size and linked digest headers, two fixed-length lowercase hexadecimal path components and the supported signed query fields. The query is limited to 8 KiB and goes only to that delivery endpoint. It never becomes a download setting or progress message. A new CDN host or signing format requires a compatibility update. No extra redirects, range requests, resume, automatic retries or sign-in fallback are attempted.

For each connection, Hermes checks every resolved address and dials only addresses from that checked set. An empty answer, private address, mixed public and private answers or a different host or port stops the transfer. The TLS name remains the approved host. Each request uses a fresh connection. Before a new part or delivery redirect, Hermes checks whether a name on the approved list now matches a configured credential. A match stops the transfer.

The final response must be a complete 200 response with `application/octet-stream` and the exact reviewed content length. The reader verifies SHA-256 incrementally and checks permission and cancellation before requests and while reading. It uses chunks of at most 64 KiB. No part of an oversized chunk is written. Progress counts bytes written for the current member. A full progress bar can precede a failed digest or final validation. Only the staging owner can publish a verified file.

Connection setup has a 15-second limit. Response headers have 30 seconds and each read has 45 seconds. The overall deadlines are one minute for a metadata request and 12 hours per model file, including its redirect. Errors omit remote response bodies and signed addresses. After an interruption or failure, review the source again before starting a fresh download.

## Offline verification

From the repository root, run the focused .NET 11 tests with one build node.

```sh
DOTNET_PROCESSOR_COUNT=1 dotnet test tests/Hermes.Application.Tests/Hermes.Application.Tests.csproj \
  -c Release -m:1 --disable-build-servers -warnaserror --filter FullyQualifiedName~HubTransport
```

These tests use synthetic handlers, streams, DNS answers and socket delegates. They exercise URL validation, public address checks, redirects, framing, byte limits, digests, cancellation, timeouts and error privacy without contacting a service or transferring model weights.
