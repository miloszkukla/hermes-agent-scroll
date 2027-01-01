# Find and save a public model

Hermes can search Hugging Face for GGUF text models and save a reviewed build to the active profile. It does not need a configured provider or a Hugging Face account. If you have the files already, use the [offline model library](ModelCatalog.md).

| Task | [Desktop](DesktopModelHub.md) | [Terminal](TerminalModelHub.md) |
| --- | --- | --- |
| Find public models | `/local` → **Model library… → Hugging Face…** | `hermes-dotnet local search "inkling"` |
| Inspect a repository | Enter `OWNER/REPO` and choose **Inspect repository** | `hermes-dotnet local remote OWNER/REPO` |
| Review one build | Choose **View files** and then **Review download** | `hermes-dotnet local download OWNER/REPO PATH.gguf` |
| Check a saved file | **Profile copies → Verify copy** | `hermes-dotnet local verify PATH_TO_COPY` |

Replace the capitalized values with the exact repository and relative path from inspection. A split set uses its first numbered file. The terminal checks the repository again before asking to download anything.

## Before you approve

**Keep search terms public.** Each online action sends the reviewed text or file selection to [Hugging Face](https://huggingface.co/docs/hub/api). The host can see your network address. Downloads may also contact `us.aws.cdn.hf.co`. [Connection details](ModelHubNetwork.md) explain the allowed routes, the fixed client name and why authentication, proxies and other delivery hosts are unavailable.

**Check the publisher and license.** Anyone can publish a model and a matching digest. A successful integrity check tells you that the downloaded bytes match that revision. Review the [repository metadata](https://huggingface.co/docs/huggingface_hub/package_reference/hf_api) and license separately before choosing to use a model.

**Check available space.** The memory estimate is advisory. Disk space for [split assembly](ModelHubAssembly.md) includes all the temporary parts plus space to build a single model. The exact combined size and digest get a separate approval after download. A refusal at that stage discards the parts.

## After a transfer

The resulting file belongs to this Hermes profile. A verified copy does not change the default provider or open a chat. To use it on Linux, [inspect it and review a trusted local server](LocalTerminal.md). No engine is installed by this workflow.

- If the build is missing, check the exact case of the path, the [file eligibility rules](ModelHubMetadata.md) and whether the repository requires accepting terms or signing in.
- If an approval has expired or the repository changed, inspect it again. Hermes uses the reviewed full commit for each [download](https://huggingface.co/docs/huggingface_hub/guides/download). It never substitutes the latest revision.
- If a transfer stops, check **Profile copies** or `local list` before retrying. There is no automatic resume. If a valid copy already exists, [verify it](ModelIntegrity.md) before use.
