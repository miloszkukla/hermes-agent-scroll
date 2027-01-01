# How Hermes assembles split GGUF files

Start with the first file of an already downloaded set, for example `weights-00001-of-00004.gguf`. Follow [Review and stage a split model](SplitStaging.md) to check the sources and approve the destination. A single part cannot be used directly, even if it is renamed to look like a complete model.

## What qualifies as a set

- Use 2 to 32 ordered files of the same little-endian GGUF version, either v2 or v3. The first file carries model metadata. It may also contain weights. All later files must contain weights.
- Every file must contain the three control fields below, each exactly once. Hermes rejects unknown `split.` controls.
- Later files may contain just these controls and their tensor descriptors. If a later file repeats a model field, its key, type and encoded value must match the first file byte for byte. Extra fields and conflicts stop assembly.
- A projector, adapter or auxiliary prediction head cannot be assembled as a standalone model.

| Field | Encoding | Check |
| --- | --- | --- |
| `split.no` | UINT16 | Zero-based position in the set. File `00001` has index `0`. |
| `split.count` | UINT16 | Number of supplied parts, identical on every part |
| `split.tensors.count` | INT32 | Positive total number of tensors across all files, identical on every part |

The input set and the assembled file are each limited to 1 TiB. The aligned input headers together and the final header each have a 64 MiB limit. The model can have at most 16,384 non-split metadata entries and 131,072 tensors. Standalone limits on strings, arrays, dimensions and supported tensor types also apply.

## How the file is rewritten

Hermes checks every descriptor against its own part before copying weights. Each offset is relative to that part’s aligned data start. The part’s `general.alignment` sets the boundary, with 32 bytes as the default. Supported boundaries are powers of two from 8 through 4,096. Ranges must fit the file without overlap, and quantized rows must contain whole blocks. Tensor names must be unique across the full model.

The writer preserves the version, original model metadata bytes and field order. It drops the three split controls, concatenates descriptors in part order and recalculates offsets using the first part’s alignment. It copies only named tensor bytes, discards gaps and writes zero padding after the header and each tensor. The same operation is used for preview and staging. Its result can differ from another merger that retains split controls or copies existing padding.

## What verification covers

The preview checks the planned header with the standalone reader. It then streams the output into a hash calculation without creating a model file. Copying uses chunks of at most 64 KiB, so the model need not fit in memory.

After approval, the staging operation verifies the source files and completed output digest. A fresh read checks the standalone model, total length and exact planned header. These checks detect malformed structure and changes from the reviewed inputs. They cannot establish who published the weights, whether the parts came from one training run, or whether the local inference engine will support that model. Use files from a trusted source and compare published checksums when available.
