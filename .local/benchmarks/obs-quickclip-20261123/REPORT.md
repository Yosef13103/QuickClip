# HEVC NVENC P2 bitrate A/B

## Baseline and scope

The original workspace report recorded 60.550 s / 253.564 MB / 33.501 Mb/s for QuickClip and 59.370 s / 211.869 MB / 28.549 Mb/s for OBS. Both recordings included GravityMark. Effective rate control and captured frames differed, and there was no frame-aligned reference. The figures establish file size and bitrate for those replays. Equal-quality efficiency remains unknown.

At source baseline `aa1d67604f02ccd07080226b33490b736a08f586`, [Engine.cpp](../../../src/QuickClip.Capture/Engine.cpp) selects NVENC P2/HQ with VBR for `FastestP2`. The configured peak is 1.5× target and VBV capacity is twice the target in bits. GOP length is one second at configured FPS, B-frames are disabled, and the capture loop forces IDRs on the frame clock even when capture skips time slots.

[RecordingPresets.cs](../../../src/QuickClip/Recording/RecordingPresets.cs) derives High HEVC from 20,000 kbps at 1920×1080/60, scales by the pixel-rate ratio to the power of 0.75, clamps, and truncates. That gives 24,932 kbps at 2576×1080/60 and 10,886 kbps at 1280×720/60. The historical OBS target was 24,932 kbps with a 37,398 kbps ceiling. [VideoBenchmark.cs](../../../src/QuickClip/Recording/VideoBenchmark.cs) requires explicit desktop consent and samples an audio-free RAM ring. It exposes no saved frames for a reference comparison.

## Reproduce

Use Python 3.11+ and FFmpeg/ffprobe with `hevc_nvenc`, FFV1, AAC, PSNR and SSIM. Run from the checkout root with other capture, encoding and GPU workloads stopped. Builds and app launches are unnecessary. Use absolute `--ffmpeg` and `--ffprobe` paths to select another installed build.

```powershell
python.exe scripts/benchmark-hevc-quality.py --candidate-kbps 8000
```

The [harness](../../../scripts/benchmark-hevc-quality.py) generates one 3 s lossless FFV1 reference from 1344×768 testsrc2 with a fixed 1280×720 crop and seeded temporal noise, at 60 fps. Both arms encode the same post-crop YUV420P frames and copy the same generated stereo 48 kHz AAC track. A uses the High-derived target and B uses 8,000 kbps. Both use P2/HQ VBR, the same ceiling and VBV ratios, forced IDRs every second, and zero B-frames.

The runner verifies decoded geometry, square pixels, color tags on HEVC, exact frame count and PTS, keyframe positions, no B-frames, and matching AAC payload hashes and timing. PSNR and SSIM compare each encode against the lossless reference after the timeline checks. The comparison normalizes filter time bases without shifting timestamps and verifies all 180 pairs were scored. Actual video bitrate is the sum of video packet bytes divided by the exact video duration, expressed in bits per second. Overall bitrate includes audio and MP4 overhead over the same duration. [FFmpeg filters](https://ffmpeg.org/ffmpeg-filters.html#psnr), [ffprobe options](https://www.ffmpeg.org/ffprobe.html).

Each run writes commands, tool versions, reference SHA-256, raw metric logs and JSON results to a fresh ignored `.quickclip-local/benchmarks/hevc-quality-*` folder. No input media paths are accepted. `--baseline-kbps` and `--candidate-kbps` are offline research controls. `--pairs` allows one to three sequential pairs, defaulting to three in AB/BA/AB order.

## Results

Windows 10 build 19045, RTX 3070 driver 621.24, Python 3.12.10, FFmpeg and ffprobe `2023-09-07-git-9c9f48e7f2-essentials_build-www.gyan.dev`. Final evidence directory `.quickclip-local/benchmarks/hevc-quality-m8xewflg/`. Reference SHA-256 `0bea759ef445bdb667d9c571c868ffa1a7015f9315097c9f3efcd0e68c45c537`.

| Arm | Target kbps | File bytes | Video packet bytes | Video Mb/s | Overall Mb/s | PSNR dB | SSIM |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| A | 10,886 | 4,523,723 | 4,458,325 | 11.888867 | 12.063261 | 31.678781 | 0.633781 |
| B | 8,000 | 3,411,563 | 3,346,165 | 8.923107 | 9.097501 | 31.537119 | 0.622986 |

All three final pairs gave the same values within each arm and matched the earlier successful three-pair run. Every file contained 180 decoded frames at 3.000 s, keyframes at indices 0, 60 and 120, and 60,516 identical AAC payload bytes. FFmpeg `trace_headers` confirmed three IDR NAL units in the first MP4 from each arm. Negative checks rejected a missing frame, duplicate PTS, a one-frame shift, incorrect crop geometry and a different AAC packet hash. Invalid target, equal targets and missing executable returned CLI exit code 2.

B saved 24.59% of file bytes and 24.95% of video bytes, with PSNR down 0.141662 dB and SSIM down 0.010795. The chosen lower target failed to preserve both objective scores on this fixture. No app settings or encoder defaults changed.

This measures offline FFmpeg NVENC on one short, noise-augmented fixture. Perceptual equivalence, the pinned QuickClip FFmpeg/D3D11 path, actual QuickClip-versus-OBS efficiency, native replay slicing at boundaries, and real capture performance remain unverified. The file-level keyframe and IDR checks cover the generated MP4s. App build and test suites were outside this harness-only verification.
