# Image generation and the local gallery

Image generation is off by default. When enabled, `image_generate` can send one text prompt to an OpenAI-compatible image service after you approve it. You can view, export and remove saved results offline even when generation is disabled.

## Set up the provider

1. Open **Settings → Images** and select **Offer image generation to the agent**.
2. Enter the image API root including its version prefix, the exact model ID and the name of the environment variable containing the image credential. Leave the key variable blank only when the endpoint accepts anonymous requests. Changing the endpoint in the desktop app clears this field. The generator does not automatically reuse chat credentials.
3. Keep **Provider default** for quality unless your model supports a specific value. Leave **Request b64_json explicitly** off for GPT image models. Enable it for compatible servers that require `response_format`. See the [Images API reference](https://developers.openai.com/api/reference/resources/images/methods/generate).
4. Save the settings. Use **Ask** mode and enable **Image generation** in the tools list. The agent cannot generate images in chat-only, read-only, workspace-only or unattended turns.

You can also configure the profile's `images` field in `settings.json`. Replace the reserved example host, model and variable name with your own settings. The key value belongs in the environment.

```json
{
  "images": {
    "baseUrl": "https://images.example.invalid/v1",
    "model": "example-image-model",
    "keyVariable": "MY_IMAGE_KEY",
    "quality": null,
    "requestBase64": false,
    "timeoutSeconds": 120
  }
}
```

Set `images` to `null` to disable generation. Use HTTPS, or HTTP for a loopback server such as `http://127.0.0.1:8080/v1`. The client appends `/images/generations` if needed. Addresses containing credentials, queries or fragments are rejected. The time limit can range from 1 to 600 seconds.

## Review a request

Ask for a new image and describe the desired framing. The approval shows the complete prompt, endpoint, credential variable, model, size, quality, time limit and storage location. Review what will leave your device. Denying a request prevents the image service call. An approved request may incur a separate charge, even if you later cancel or the client times out. Hermes does not automatically retry a failed image request.

The tool accepts a text `prompt` up to 32,000 characters and an optional `aspect_ratio`. The model cannot select another endpoint, credential, output path, image count or quality. This tool does not support reference images, edits, upscaling or downloads from provider-supplied URLs.

| Aspect | Requested size |
| --- | --- |
| `landscape` (default) | 1536 × 1024 |
| `portrait` | 1024 × 1536 |
| `square` | 1024 × 1024 |

The generator requests one image. It accepts a JSON response with exactly one inline `data[0].b64_json` value. Redirects are disabled. The result in chat contains the profile-relative ID, model and image metadata, including actual dimensions. It does not automatically attach the generated image to the chat model's next request. The original prompt can still appear in chat history as part of the tool call.

## Use the gallery

Open **Artifacts** or type `/images`. Use **Newer** and **Older** to browse the current profile. **Save as…** exports a PNG. **Attach to draft** adds an image up to 5 MiB to an editable message when room is available. Sending that message may share the image with the selected chat provider. **Delete…** asks for confirmation before removing the cached file. It leaves exported copies and chat history intact.

For the CLI, copy an identifier from the list and substitute it for `IMAGE_ID`. Export to a new file.

```sh
hermes-dotnet images list --limit 20
hermes-dotnet images export IMAGE_ID ./saved-image.png
hermes-dotnet images delete IMAGE_ID
```

## Storage and validation

The cache lives in `cache/generated/images/` under the profile. It uses random filenames and atomic writes. Unix files are owner-readable and owner-writable. Gallery operations accept only the generated identifier format and reject linked directories and symbolic links. Keep the profile in a private local directory you control.

- JSON responses are limited to 12 MiB. The decoded source and normalized PNG must each fit within 8 MiB.
- The decoder accepts still PNG, JPEG and WebP files with at most 4,194,304 pixels and no dimension above 4,096 pixels. It re-encodes decoded pixels as PNG and omits provider metadata and trailing data.
- The cache holds up to 512 files or 512 MiB. The client checks for room for an 8 MiB result before sending a request. It never silently evicts an image. Export and delete unneeded results to make space.

## Offline verification

From the solution directory, run the focused tests with the .NET 11 SDK.

```sh
dotnet test tests/Hermes.Images.Tests/Hermes.Images.Tests.csproj -m:1
```

The tests use an in-memory HTTP handler, temporary profiles and a synthetic single-pixel fixture. They check approval sequencing, request fields, response and storage limits, malformed responses, cancellation, isolation and deletion. They require no service account or live provider.
