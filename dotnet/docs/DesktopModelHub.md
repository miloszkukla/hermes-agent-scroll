# Browse public GGUF models on the desktop

In an idle private chat on this device, enter `/local` and choose **Model library… → Hugging Face…**. Opening the browser, typing, filtering the offline **Model catalog** and using **Find online…** make no network request. **Find online…** fills in a catalog repository so you can inspect it yourself.

![The browser showing two synthetic search results and an Inspect button for each](images/hub-results.png)

## Find a build

1. Enter a public keyword of 2–80 characters and choose **Search**. Check the profile and phrase in the review. Approve to see up to 20 public GGUF results. Choose **Inspect** on one result.
2. If you already know the repository, skip search. Enter its exact `owner/repository` name and choose **Inspect repository**. Use the name alone, without a URL, branch, access token or file path.
3. Review the repository lookup before it goes online. It retrieves metadata only. Public text-model builds with usable file sizes and checksums appear under the resolved commit. Use **Previous** and **Next** for additional pages.
4. Choose **View files** to see the repository, commit, file count, total size and every relative path, byte count and SHA-256. Scroll through long lists. Choose **All builds** to compare another build from the same lookup.

![Compact view of the exact relative path, byte count and hash for one synthetic model](images/hub-files-compact.png)

The initial RAM estimate uses file size plus 4 GiB. Context length, model architecture and other running apps affect actual memory use. Check the publisher and its license independently. The commit identifies a repository revision. Each SHA-256 checks bytes against the publisher’s metadata. Neither establishes that the publisher or model is trustworthy.

## Save a profile copy

Choose **Review download** and check the profile, destination, estimated peak disk space and complete file list. **Deny** has focus by default. **Download** authorizes only the selected build. Search and lookup send the reviewed text to `huggingface.co`. Downloading contacts that site and may also use `us.aws.cdn.hf.co`. These hosts can see your IP address and the requested files. Hermes sends no account credentials, cookies, chat history or local files. Repositories requiring sign-in or a gated license grant are unavailable here.

For a split build, Hermes verifies the numbered parts and calculates the assembled file’s checksum. Review the combined size, SHA-256 and destination before choosing **Assemble copy**. Declining this second review discards the temporary parts. Split downloads require supported private temporary files on Windows or Linux x64 or ARM64. For files you already have, use [Assemble parts…](DesktopModelAssembly.md).

**Cancel** stops work in progress. If a transfer ends unexpectedly, check **Profile copies** before trying again. There is no automatic retry or partial download resume. Editing the input, starting another lookup or closing the browser clears your selection. A lookup expires after 30 minutes and stays with the current profile and app instance. Inspect the repository again if it expires.

A successful download returns you to **Profile copies**. Use **Verify copy** to recheck the file or **Use file** to inspect it in model setup. Starting a model requires a separate review and an existing engine. The download leaves your provider, draft, attachments and current engine selection in place.
