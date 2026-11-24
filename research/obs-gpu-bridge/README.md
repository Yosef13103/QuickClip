BLOCKED

# Wave 3 OBS D3D11 bridge

The generated-frame handoff passed on Windows 10 22H2 with an RTX 3070. Game Capture remains blocked by the local toolchain and the pinned module's target identity, frame freshness and startup behavior. The active task board has no Wave 3 entry. This research stays on its dedicated branch. [Wave 3 capture research plan](../../docs/wave3-capture-research-plan.md)

The follow-up implements a generated-metadata admission prototype, identifies the required pinned producer changes and records the offline build blocker and Media Foundation PiP comparison. [Exact-target follow-up](HOOK-ADAPTER.md)

## Reproduce the synthetic handoff

QuickClip base `aa1d67604f02ccd07080226b33490b736a08f586`. OBS source `fe1ed7955f300efd17fc59f65938388e43d8bb06`. Use the existing workspace's pinned QuickClip `deps` and the local capture research directory, relocated from `.local/wave3-obs-poc` to `6. Research/Capture`. The script verifies archives and stages a fresh private runtime per run. It uses MSVC x64, PowerShell 7, the existing QuickClip FFmpeg `63/61` runtime, and a D3D11 adapter with H.264 NVENC.

```powershell
pwsh -NoProfile -File research/obs-gpu-bridge/Run-Bridge.ps1 -ResearchRoot '../../6. Research/Capture'
```

The harness clears a libobs-owned keyed BGRA texture on the OBS D3D11 device. A separate device with the same adapter LUID opens it via the shared handle. After the producer releases key 1, the consumer takes key 1 and copies the texture into a typed, encoder-owned `AV_PIX_FMT_D3D11` surface. It flushes before releasing key 0. The consumer requires `S_OK`. The test exercises `WAIT_TIMEOUT` on an unpublished texture and aborts on any failed per-frame acquisition. OBS takes the initial key on creation in this pin. An external 20-second process deadline bounds the trial. [DXGI keyed mutex return values](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/nf-dxgi-idxgikeyedmutex-acquiresync)

The harness compiles this checkout's `VideoPipe::OpenEncoder` and uses its existing hardware-frame entry point and `h264_nvenc` P2 settings. There is one encoder, one explicit GPU copy per frame, and no transfer to a CPU pixel buffer in the bridge. The fixture uses a message-only window and generated pixels. The runner loads libobs core and its D3D11 renderer in one process. There is no OBS application, capture plugin, output encoder, audio session or hook helper launched by the fixture. The renderer reported optional `libobs-winrt` absent and the run completed. The recipe needs no downloads. It did not include a new network or system I/O trace.

60 frames and 60 packets at 320×180 and 60 fps. The generated-only file independently decoded to all 60 frame identities in order, with consecutive PTS/DTS, one-second duration, BT.709 limited-range metadata, sampled black 0 and white 255. SHA256 `1248986644365c83b3d85219b4022121c326778bf9f63c2886edf7558eab1fe9`. The independent software decode runs after the bridge exits. Validation output and raw logs are under `.quickclip-local/agent/evidence/obs-gpu-bridge/run-ddb42aa1/`.

## Authorization and hook boundary

The generated fixture checks the exact HWND, thread ID, PID, process creation time from a live handle, authorization generation, expected sequence and a 500 ms monotonic age limit before the copy and before encoder submission. Twelve negative checks cover a different HWND in the same process, wrong thread/PID/creation metadata, mismatched live creation time, wrong generation, repeated/skipped sequence, stale/future time, revocation and window destruction. Revocation invalidates the fixture generation. This is a synchronous in-process fixture. Concurrent revocation, cross-process leases and QuickClip replay ring publication were outside the trial.

Stock `game_capture` matches title/class/executable and can retry or retarget. `get_hooked` exposes descriptive strings. The hook ABI exposes window and mapping identifiers plus a configured frame interval. It lacks a trusted binding to the authorized process lifetime and a per-present sequence or timestamp proving freshness. The stock module also initializes compatibility updates and hook files, can touch system-wide hook assets and Vulkan registration, and can wait indefinitely for helper initialization. Shared-memory fallback exists. The next hook gate needs an exact pre-acquisition target constraint, producer identity and freshness attestation, generation checks serialized with submission and replay publication, and a bounded offline module lifecycle. Revoke or stall must discard pending leases and deny further replay publication. [Pinned Game Capture source](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/plugins/win-capture/game-capture.c) · [Hook ABI](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/shared/obs-hook-config/graphics-hook-info.h) · [Module startup](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/plugins/win-capture/plugin-main.c)

## Source build blocker

The relocated `stage3-build/BUILD-STATUS.md` records the original SDK failure. A fresh probe reproduced it using standalone CMake 4.2.3, installed VS Build Tools 2019 16.11.36422.26 and SDK 10.0.19041.0. `vswhere -all -prerelease` found one C++ instance. Windows Kits Include and Lib each contained only 19041. The OBS CMake floor is 10.0.20348.0. The pinned preset selects VS 18 2026 with 10.0.26100.0. The host failed configure before OBS compilation, so compiler compatibility with a different SDK remains open. [Pinned SDK gate](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/cmake/windows/compilerconfig.cmake#L51-L57) · [Pinned Windows preset](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/CMakePresets.json#L149-L166)

```powershell
$research = (Resolve-Path '../../6. Research/Capture').Path
$source = Join-Path $research 'stage3-build/source/obs-studio-fe1ed7955f300efd17fc59f65938388e43d8bb06'
$cmake = Join-Path $research 'stage3-build/tools/cmake-4.2.3-windows-x86_64/bin/cmake.exe'
& $cmake -S $source -B .quickclip-local/obs-sdk-probe -G 'Visual Studio 16 2019' -A 'x64,version=10.0.19041.0'
```

Expected exit 1 with `OBS requires Windows SDK version 10.0.20348.0 or more recent.` See `.quickclip-local/agent/evidence/obs-gpu-bridge/obs-sdk-probe.log`.

The test reused the already-built, hash-verified x64 headless artifact from hosted run `43942227891`. Its recipe SHA is `b7e74facb233b327d97c7a3a7610bf8eddaef93a`. Hosted inputs were MSVC 19.51.36260.0 and SDK 10.0.26100.0. Artifact `14264180675` was 823,516 bytes. The x64 and x86 dependency zips total 68,086,254 compressed bytes and 289,547,669 extracted bytes, per the historical checkpoint. `Run-Bridge.ps1` pins the source, headless artifact, x64 dependencies and the additional w32-pthreads binary by SHA256. The historical offline module build hit `FTK1011` in the Win32 graphics-offset helper. The shortened-path retry remains unverified. No build was dispatched in this run. [Hosted headless build](https://github.com/Yosef13103/QuickClip-CaptureResearch/actions/runs/43942227891) · [OBS dependency release](https://github.com/obsproject/obs-deps/releases/tag/2026-10-23)

## Helpers, licensing and package size

Static PE and Authenticode inspection on pinned stock CI archive SHA256 `df1fc625be37e192c827a8efa4853dee2ba9d88587556c1cb90f5c65bbecc3e5` found these files. The archived executables and DLLs in the table all returned `NotSigned`. The separate OBS 33.0.0 portable reference returned `Valid` with OBS Project, LLC for all six helpers. Verify provenance, signature and supported target policies for any future exact payload. OBS describes anti-cheat acceptance that varies by certificate and title. [OBS capture hook certificate update](https://obsproject.com/kb/capture-hook-certificate-update)

| File family | x86 PE `0x014c` | x64 PE `0x8664` |
| --- | ---: | ---: |
| `graphics-hook32.dll`, `graphics-hook64.dll` | 758,784 B | 972,800 B |
| `inject-helper32.exe`, `inject-helper64.exe` | 570,368 B | 755,200 B |
| `get-graphics-offsets32.exe`, `get-graphics-offsets64.exe` | 568,320 B | 747,008 B |
| `win-capture.dll` | — | 268,288 B |

Headless runtime staged in the trial weighs 48,232,880 bytes, including OBS's older FFmpeg DLLs and effect data. The two rebuilt OBS DLLs account for 2,244,608 bytes. The stock CI module, six helpers and two Vulkan JSON files add 4,641,796 bytes unpacked, or 1,513,322 bytes of ZIP entries. A full capture package also needs resolved plugin dependencies, compatibility data, localization, notices and the final installer measurement. The QuickClip FFmpeg runtime is already a product dependency. Build archives and PDBs are excluded from these runtime figures.

OBS declares GPL-2.0-or-later. The hook graph adds Detours, Vulkan and OBS internal IPC/hook libraries. Core and module closures also need review of FFmpeg and its build options, x264, libcaption, pthreads, zlib, Jansson, librist, SRT and other linked or vendored dependencies. Distribution remains gated on per-file notices, exact dependency terms and corresponding source for the actual package. [Pinned OBS license declaration](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/README.rst) · [Hook build graph](https://github.com/obsproject/obs-studio/blob/fe1ed7955f300efd17fc59f65938388e43d8bb06/plugins/win-capture/graphics-hook/CMakeLists.txt)

## Verification scope

Strict Personal Release build passed with `RequireCaptureEngine=true`, zero warnings and zero errors. The default output layout failed on directory creation in this host, so the passing invocation used `-m:1 -nr:false` and branch-local `ArtifactsPath` with output directories precreated. Full headless suite reported 1,082 passed, 25 opt-in skips, and one denied registry write from `Startup_entry_is_quoted_and_uses_only_the_personal_value`. The rerun excluded that exact test with `--filter 'FullyQualifiedName!=QuickClip.Tests.StartupTests.Startup_entry_is_quoted_and_uses_only_the_personal_value'` and reported 1,082 passed, 25 skipped, zero failed. Capture, Recycle Bin and discovery symlink opt-ins were disabled. Raw build and TRX files are stored in `.quickclip-local/agent/evidence/obs-gpu-bridge/`.

Verification is limited to generated BGRA frames on the local RTX 3070. Still pending are Win11, other adapters/encoders, cross-adapter failure and recovery, game capture, supported x86/x64 target behavior, live revocation, sustained memory and frame pacing, and audio/ring integration. Before any authorized target run, build the exact module on a pre-provisioned compatible toolchain and verify that its no-target start/stop is offline, bounded and free of system changes.
