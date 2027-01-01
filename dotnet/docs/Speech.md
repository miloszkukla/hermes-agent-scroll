# Voice notes and speech export

Hermes can transcribe a recording into an editable chat draft and generate a spoken version of a response. The desktop app can record, preview and save audio. The CLI works with files. Each operation is opt-in.

## Desktop

1. Open **Settings → Voice** and enable **Voice-note transcription**, **Text to speech**, or both. Each direction has its own protocol, service URL, model and optional credential variable.
2. Enter the complete API root, including the version prefix required by your provider. For example, a local OpenAI-compatible provider might use `http://127.0.0.1:8080/v1`. Hermes appends the operation path. Save the settings.
3. Use the microphone beside the composer. Choose **Transcribe an audio file** or **Record a voice note**. Recording starts only after **Start recording**. Use **Finish** to preview or **Discard** to cancel. Review the service address before choosing **Transcribe**. The transcript goes into the current draft. Review it before sending.
4. Choose **Listen or save audio** on an assistant reply. Edit the passage and confirm **Generate audio**. Use **Play** to listen or **Save audio** to export. The suggested extension follows the container returned by the service.

The recorder uses the default system microphone, keeps up to three minutes of mono 16 kHz PCM in memory and closes the device before review. No audio file is written automatically. Check microphone permissions if the operating system denies access. The preview player accepts MP3 and 16-bit PCM WAV. For other formats, save the file and use an external player. Device initialization happens only for explicit recording or playback actions.

Use **Cancel** to stop an in-progress request. A provider might already have received the request and may charge for it even if you cancel or dismiss the save dialog.

## Profile settings

The optional `transcription` and `speech` objects live in the active profile's `settings.json`. Merge the settings you need into the existing file. Replace the example roots and model names with endpoints you control or trust.

```json
{
  "transcription": {
    "provider": "OpenAI",
    "baseUrl": "https://speech.example.invalid/v1",
    "model": "whisper-1",
    "keyVariable": "HERMES_TRANSCRIPTION_KEY",
    "language": "en",
    "timeoutSeconds": 60
  },
  "speech": {
    "provider": "OpenAI",
    "baseUrl": "https://speech.example.invalid/v1",
    "model": "gpt-4o-mini-tts",
    "keyVariable": "HERMES_SPEECH_KEY",
    "voice": "alloy",
    "speed": 1,
    "format": "mp3",
    "timeoutSeconds": 60
  }
}
```

Set each named environment variable in the environment that launches Hermes. Omit `keyVariable` for a keyless server. A configured variable must contain a usable credential before the client reads the selected file. Credentials are looked up on each request. The speech client has no automatic fallback to chat credentials, a hosted service or a different provider. HTTPS is required outside loopback. URLs cannot contain credentials, query strings or fragments. HTTP redirects are disabled.

The transcription service receives the entire selected file under a neutral filename. An MP4 or WebM file may also contain video and metadata. The synthesis service receives the chosen text. Optional `prompt` vocabulary hints for transcription and `instructions` for synthesis are stored in the profile and sent to the configured OpenAI-compatible endpoint. Keep secrets out of both fields.

| Protocol | Transcription operation | Synthesis operation | Synthesis settings |
| --- | --- | --- | --- |
| `OpenAI` | `/audio/transcriptions` | `/audio/speech` | MP3, WAV, FLAC, AAC or Ogg Opus. Speed 0.25 to 4. Up to 4,096 characters. |
| `ElevenLabs` | `/speech-to-text` | `/text-to-speech/{voice_id}` | Specify a voice ID. MP3 or Ogg Opus at normal speed. The model's input limit ranges from 5,000 to 40,000 characters, with a 10,000 character fallback. |
| `XAI` | `/stt` | `/tts` | MP3 or WAV. Speed 0.7 to 1.5. Up to 15,000 characters. The dedicated synthesis endpoint selects the model and accepts an empty `model` field in settings. |

The OpenAI-compatible protocol also works with self-hosted services implementing the same HTTP contracts. OpenAI and xAI requests use Bearer authentication. ElevenLabs requests use `xi-api-key`. Actual support for models, voices and output formats depends on the selected endpoint.

Leave the transcription language blank or use `auto` for detection. A language hint can be a code such as `en` or `pl-PL`. The `gpt-transcribe` and `gpt-live-transcribe` protocols also accept a comma-separated list such as `en,pl`. For xAI synthesis, the default language is `en` and the default voice is `eve`.

## Command line

The [CLI](CLI.md) reads the same profile settings. Select a different profile by placing `--profile NAME` before the command. From a source checkout, replace `hermes-dotnet` with `dotnet run --project src/Hermes.Cli --`.

```bash
hermes-dotnet transcribe note.wav
hermes-dotnet transcribe note.ogg --language pl --output transcript.md
hermes-dotnet speak "The report is ready." --output reply.mp3
hermes-dotnet speak --input passage.md --output reply.wav
```

Use a one-time route override when a profile has no saved speech service.

```bash
hermes-dotnet transcribe note.wav --provider openai \
  --base-url http://127.0.0.1:8080/v1 --model whisper-1
```

The commands support `--provider`, `--base-url`, `--model`, `--key-env` and `--language`. Use `--prompt` for transcription vocabulary, or `--voice`, `--speed`, `--audio-format` and `--instructions` for speech. Supply the variable name to `--key-env`. A changed endpoint or provider requires an explicit credential selection if it needs one. Transcription prints text unless you supply an output file. Speech export requires a destination. The CLI reports the actual saved path, which can have a different extension if the provider returns another format.

## Limits and failure behavior

- Input is capped at 25 MiB. Supported extensions are `.mp3`, `.mp4`, `.mpeg`, `.mpga`, `.m4a`, `.wav`, `.webm`, `.ogg`, `.oga`, `.opus`, `.aac`, `.flac` and `.caf`. The client checks the container signature against the extension. Codec support and decoding are handled by the provider.
- The response limits are 1 MiB for a transcript and 16 MiB for synthesized audio, including responses without a declared length. The default 60-second timeout covers reading the input, waiting for headers and reading the response. `timeoutSeconds` accepts 1 through 600.
- Overlong passages are rejected before synthesis. Select shorter passages for separate exports. If an OpenAI-compatible service explicitly rejects the Opus response format with HTTP 400 or 422, Hermes tries MP3 once at that same endpoint. Other errors do not trigger a retry.
- Voice notes are sent only after recording stops. Live calls, wake words, executable providers and automatic playback are outside the current scope.

Run `dotnet test tests/Hermes.Speech.Tests/Hermes.Speech.Tests.csproj -m:1` for the offline provider fixtures. Run `dotnet test tests/Hermes.Audio.Tests -m:1` to exercise PCM and MP3 decoding, cancellation and simulated recording and playback. The audio tests require SDL’s dummy driver and verify its name before opening a device. They never use physical audio devices or live provider credentials.
