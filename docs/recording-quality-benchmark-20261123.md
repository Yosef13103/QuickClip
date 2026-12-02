# 2026-11-23 — Development native recording benchmark checkpoint

Isolated worktree: bench/dev-quality-20261123, based on Development 76a45ae731a8034a47a766dd0c9fa90b209cc386. This branch is NOT the original Development worktree.

Opt-in benchmark-video options SaveMedia and SaveFormat=mp4 allow a bounded native D3D11/HEVC capture and scratch-only output file size/duration/save time measurements when QUICKCLIP_BENCH_OUTPUT_ROOT is explicitly set. No normal app startup or recorder defaults changed.

Dev HEVC P2, target 20 Mbps, short-side 1080, 60 fps: static 8.050s MP4 1,838,557 bytes (1.827Mbps). FurMark OpenGL moving scene with concurrent native replay: 8.050s MP4 22,367,380 bytes (22.228Mbps), native save 39.83ms, 60 submitted FPS, 0 missing capture timeline slots; FurMark average 179 fps. This does not show game FPS.

Strict Personal Release focused tests 13/13 pass, zero warnings/errors. All raw evidence and runner source external at workspace .local/benchmarks/output/quality-20261123-REPORT.md. No pushes, installs, PRs, merges, original branch modifications.

**GPU stop**: FurMark baseline-c on 2026-11-23 01:52:20 local triggered new NVIDIA OpenGL TDR, error 7, Event ID 153 and nvoglv64.dll 0xc0000409. Do not rerun intentional GPU stress pending review.
