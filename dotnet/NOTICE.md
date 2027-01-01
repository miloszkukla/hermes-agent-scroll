# Attribution and redistribution

This independent .NET port follows [miloszkukla/hermes-agent-scroll at 3adeaf6889d7de273a430f43b72c1df0ed474d2e](https://github.com/miloszkukla/hermes-agent-scroll/tree/3adeaf6889d7de273a430f43b72c1df0ed474d2e) on `main`. The original Hermes Agent is by Nous Research and contributors. See [LICENSE](LICENSE) for the upstream MIT license and the fork notice on provider credentials. This build includes no registered Google client credentials.

## Material from the source snapshot

- The desktop icon files come from `apps/desktop/assets`. The ten full-size backgrounds in `apps/desktop/src/assets` were transcoded from AVIF to JPEG for cross-platform decoding.
- The [Mona Sans](licenses/MonaSans-OFL.md) and [Oswald](licenses/Oswald-OFL.md) variable fonts were instantiated at the selected weights and renamed Hermes UI Sans and Hermes Display. [JetBrains Mono](licenses/JetBrainsMono-OFL.md) supplies code text. The fonts and license notices originate in the desktop font directories and are distributed under the SIL Open Font License.
- The initial identity comes from `SOUL.md`. The native tool library includes 43 upstream skill guides and their Markdown or YAML resources. Platform and dependency checks affect which guides appear. The guides describe upstream workflows. Some require optional third-party services or commands outside this distribution.
- The offline Skills Hub catalog contains metadata for 142 optional guides from the same snapshot. Its tests use the stock `optional-skills/media/gif-search/SKILL.md` fixture. Online previews request individual files at a resolved revision of the official repository. Each downloaded skill can carry separate requirements and license terms.
- Conversation, gateway and messaging compatibility tests use synthetic data, adapted protocol examples and fixtures. The [messaging guide](docs/Messaging.md) identifies source fixtures. The short MP3 test asset is encoded silence.

## Dependencies

[Package notices](licenses/Packages.md) list NuGet components, copyright holders and license texts. Self-contained packages include the .NET runtime, ASP.NET Core runtime, and native dependencies for the selected platform. Target frameworks, dependency versions and Debug-only tools are specified in the source projects. None of the included names or artwork indicates endorsement or official distribution by a service provider.
