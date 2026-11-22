# 2026-11-23 â€” Shared-MKV duration fix and native benchmark

Isolated worktree: bench/quality-storage-20261122, based on feat/replay-overlap-timeline 563cfdd5a90488ecd31e55c0c13cf6ee9ad5d17e. No original shared branch/Development HEAD changed.

Verified defect: in isolated native HEVC P2 live capture, a valid 8.017s 2576x1080 MKV decoded 481 frames but SaveReplay returned ReplaySpan.DurationUs=0 because Matroska AVStream.duration was missing. Native Engine::Save now uses AVFormatContext.duration (in microseconds) when per-stream duration is absent. Fresh native MKV benchmark passed after rebuilding; opt-in SharedReplayCaptureAcceptanceTests gained positive span duration assertion. The opt-in regression has not been rerun after the later GPU TDR.

Opt-in VideoBenchmark SaveMedia and SaveFormat=mkv provide scratch-only original MKV save/probe without changing actual capture settings. The test runs use an explicit QUICKCLIP_BENCH_OUTPUT_ROOT and isolated data profile.

HEVC P2 high-motion FurMark scene: 8.067s MKV 22,294,644 bytes, 22.109Mbps, 31.57ms save, 60 submitted FPS, zero missing slots; P3: 22.167Mbps, 0 missing; P4 two runs 22.298/22.664Mbps, 5/1 missing slots, FurMark 177/175 avg FPS vs P2/P3 179 (not reliable game FPS). Strict Personal Release focused tests 30/30 pass, 0 build warnings/errors. Raw 24-case synthetic SSIM/PSNR/VMAF suite and actual FurMark/PresentMon/native files are archived externally at workspace .local/benchmarks/output/quality-20261123-REPORT.md.

**GPU stop**: FurMark no-recorder baseline-c caused new NVIDIA OpenGL TDR on 2026-11-23 01:52:20 local (driver Event 1 error 7, System nvlddmkm 153, nvoglv64.dll 0xc0000409). No additional GPU stress until resolved. Avoid claiming stable game 1% lows or generalizing synthetic codec VMAF.

Do not merge/push/PR/release/install without owner approval.

## Real 62-second source measurement after owner clarified display event

User reports prior FurMark TDR occurred during an accidental display disconnect; MSI Afterburner overclocking was then disabled. We subsequently ran bounded GravityMark D3D12 without a new nvlddmkm event. These facts do not establish the earlier TDR root cause.

To obtain a real full-minute physical size, isolated benchmark-video gained a strictly lab-gated 5–70-second duration when SaveMedia=true and QUICKCLIP_BENCH_ALLOW_LONG=1. This does not alter normal app or benchmark duration defaults. Runner passes the environment gate only for explicit >30s requests.

Native replay: 2576x1080 60fps HEVC P2 High-equivalent target 24.932Mbps, 62.334s MKV 109,301,642 bytes (14.027868 Mbps); 3,738 decoded video frames, 2 missing capture slots, 76.823ms native save. One-minute-ish file is *measured*, not an extrapolation. No audio. Precise evidence in external lab output/gravitymark-20261123/FULL-MINUTE-NATIVE-20261123.md and adjacent result.json/provenance.json. Case not generalizable to other game content or bitrate settings.

Lab-only full-minute test runner accepts --native-seconds in gravitymark_recording.py. Restore normal 5–30-second validation if porting bench instrumentation into the shipped app. No release, push or merge performed.
