# Recording-quality benchmark checkpoint — 2026-11-22

Source baseline: `563cfdd5a90488ecd31e55c0c13cf6ee9ad5d17e` (`feat/replay-overlap-timeline`); isolated worktree `bench/quality-storage-20261122`. No default or encoder implementation changes.

Local external evidence and reusable scripts: `<workspace>/.local/benchmarks/QUALITY-RUNBOOK.md` and `<workspace>/.local/benchmarks/output/quality-20261122/REPORT.md`. These are private, untracked, excluded from installers.

- Verified source: NVENC P2/P3/P4 with HQ-tuned VBR, one-second GOP, 0 B frames, maxrate 1.5× target and VBV 2× target. Five quality labels change automatic bitrate target, not independently codec, FPS, resolution or NVENC preset. Factory Personal default High/native/60 FPS/P2.
- Strict .NET 10 Personal Release build: 0 warnings/errors; focused recording/shared-source tests: **33 passed, 0 failed, 0 skipped**.
- Generated synthetic 720p60 HEVC P2 encoder smoke (external FFmpeg, **not** native QuickClip): 3s, 180 frames, measured 2,514,778 bytes, 6.706 Mbps; SSIM 0.995662, PSNR 44.951771 dB, VMAF 95.752164. Its bitrate controls differ from native maxrate; no cross-preset inference.
- Synthetic MKV→MP4 remux (3s, H.264 + 2 AAC): 775,043→776,944 bytes (+1,901), identical decoded video; AAC aligned decoded PCM identical after accounting for 1008 leading samples (21ms) omitted on MP4 presentation. Check real stem/timeline boundaries separately.
- Shared replay baseline has previously demonstrated real 720p30 overlapping source reuse and four-/five-stem cases; no new multi-hotkey physical-byte comparison was captured.
- An existing user QuickClip process remained active; unrelated Discord PID consumed ~45.66% GPU Video Encode. Passive 20s QuickClip observation is **uncontrolled**, not recorder cost. GPU stress remains blocked by previous NVIDIA driver failures, and Portal 2 has no deterministic .dem. No valid gameplay FPS, 1%-low, p95/p99, matched P2/P3/P4 quality/storage comparison or competitive FPS figures are available. OBS 33, NVIDIA App 11 and SteelSeries GG 124 installed but **not benchmarked**; Medal unconfirmed.
- No measured, matched before/after justifies changing quality defaults, encoder implementation or UI. Keep P2 provisional and remux unedited packet-compatible files without re-encoding; defer size estimates advertised as measured until calibrated against whole-minute captures.

Reproduce under the runbook, without disturbing existing recording applications or user media. No merge, PR, push, installer or release authorized.
