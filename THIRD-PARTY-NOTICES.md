# Third-party notices

QuickClip Personal is licensed under GPL-3.0 (see `LICENSE`). Components below keep their own licenses.

## Offline voice clipping (`src/QuickClip/Recording/Voice/`)

- **Kairos 1.1.2** (commit `2df7237c`), GPL-2.0-or-later. Phrase matching, segmentation, resampling,
  enrollment and trigger code is copied or adapted from `src/Kairos/Engine/Voice/` and used here under
  GPL-3.0. Each file states what changed.
- **ONNX Runtime 1.30.0** (`Microsoft.ML.OnnxRuntime` NuGet package), MIT License,
  Copyright (c) Microsoft Corporation. Every build output carries its license and third-party notices
  as `licenses\ONNX-Runtime-LICENSE.txt` and `licenses\ONNX-Runtime-ThirdPartyNotices.txt`, copied
  unchanged from the restored package.
- **openWakeWord v0.5.1** `melspectrogram.onnx` and `embedding_model.onnx`. Kairos 1.1.2 ships them as
  Apache License 2.0 (the embedding is a re-implementation of Google's speech_embedding model, Apache-2.0).
  **Unresolved:** openWakeWord's README states that its code is Apache-2.0 but that "all of the included
  pre-trained models" are CC BY-NC-SA 4.0, and upstream has not said whether these two feature models
  are covered. CC BY-NC-SA 4.0 is non-commercial and not GPL-compatible. QuickClip therefore does not
  redistribute them.
- **Silero VAD** `silero_vad.onnx` (byte-identical to snakers4/silero-vad v4.0 `files/silero_vad.onnx`,
  as also packaged by openWakeWord v0.5.1), MIT License, Copyright (c) 2020-present Silero Team.

The model files are not part of this repository or of any published package. They are accepted only with
the exact sizes and SHA-256 hashes pinned in `SpeechModels.cs`. A local build may copy them from an existing
local folder (`-p:QuickClipVoiceModelsDir`, hash-checked) into `models\voice\` together with
`licenses\Apache-2.0.txt` and `licenses\Silero-VAD-LICENSE.txt`; publishing such a build is refused until the
openWakeWord license question is settled.

`tests/QuickClip.Tests/VoiceFixtureTests.cs` is adapted from Kairos 1.1.2's voice tests (GPL-2.0-or-later,
used under GPL-3.0). Its opt-in fixtures, Kairos's synthetic Windows text-to-speech WAVs, are not in this
repository; they are read from a local folder and accepted only with the sizes and SHA-256 hashes pinned there.
