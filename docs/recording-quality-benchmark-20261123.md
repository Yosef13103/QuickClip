# 2026-11-23 — Shared-MKV duration fix and native benchmark

Isolated worktree: bench/quality-storage-20261122, based on feat/replay-overlap-timeline 563cfdd5a90488ecd31e55c0c13cf6ee9ad5d17e. No original shared branch/Development HEAD changed.

Verified defect: in isolated native HEVC P2 live capture, a valid 8.017s 2576x1080 MKV decoded 481 frames but SaveReplay returned ReplaySpan.DurationUs=0 because Matroska AVStream.duration was missing. Native Engine::Save now uses AVFormatContext.duration (in microseconds) when per-stream duration is absent. Fresh native MKV benchmark passed after rebuilding; opt-in SharedReplayCaptureAcceptanceTests gained positive span duration assertion. The opt-in regression has not been rerun after the later GPU TDR.

Opt-in VideoBenchmark SaveMedia and SaveFormat=mkv provide scratch-only original MKV save/probe without changing actual capture settings. The test runs use an explicit QUICKCLIP_BENCH_OUTPUT_ROOT and isolated data profile.

HEVC P2 high-motion FurMark scene: 8.067s MKV 22,294,644 bytes, 22.109Mbps, 31.57ms save, 60 submitted FPS, zero missing slots; P3: 22.167Mbps, 0 missing; P4 two runs 22.298/22.664Mbps, 5/1 missing slots, FurMark 177/175 avg FPS vs P2/P3 179 (not reliable game FPS). Strict Personal Release focused tests 30/30 pass, 0 build warnings/errors. Raw 24-case synthetic SSIM/PSNR/VMAF suite and actual FurMark/PresentMon/native files are archived externally at workspace .local/benchmarks/output/quality-20261123-REPORT.md.

**GPU stop**: FurMark no-recorder baseline-c caused new NVIDIA OpenGL TDR on 2026-11-23 01:52:20 local (driver Event 1 error 7, System nvlddmkm 153, nvoglv64.dll 0xc0000409). No additional GPU stress until resolved. Avoid claiming stable game 1% lows or generalizing synthetic codec VMAF.

Do not merge/push/PR/release/install without owner approval.
