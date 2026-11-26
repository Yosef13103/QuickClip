# Third-party notices

QuickClip Personal is licensed under GPL-3.0 (see `LICENSE`). Components below keep their own licenses.

## Offline voice clipping (`src/QuickClip/Recording/Voice/`)

- **Kairos 1.1.2** (commit `2df7237c`), GPL-2.0-or-later. Phrase matching, segmentation, resampling,
  enrollment and trigger code is copied or adapted from `src/Kairos/Engine/Voice/` and used here under
  GPL-3.0. Each file states what changed.
- **ONNX Runtime 1.30.0** (`Microsoft.ML.OnnxRuntime` NuGet package), MIT License,
  Copyright (c) Microsoft Corporation. Its own third-party notices ship inside the package.
- **openWakeWord v0.5.1** `melspectrogram.onnx` and `embedding_model.onnx`, Apache License 2.0.
  The embedding model is a re-implementation of Google's speech_embedding model (Apache-2.0).
- **Silero VAD** `silero_vad.onnx`, as packaged by openWakeWord v0.5.1, MIT License,
  Copyright (c) 2020-present Silero Team.

The model files are not part of this repository or of any package yet. They are accepted only with
the exact sizes and SHA-256 hashes pinned in `SpeechModels.cs`. Any build that distributes them must
also include the full Apache-2.0 and MIT license texts.

`tests/QuickClip.Tests/VoiceFixtureTests.cs` is adapted from Kairos 1.1.2's voice tests (GPL-2.0-or-later,
used under GPL-3.0). Its opt-in fixtures, Kairos's synthetic Windows text-to-speech WAVs, are not in this
repository; they are read from a local folder and accepted only with the sizes and SHA-256 hashes pinned there.
