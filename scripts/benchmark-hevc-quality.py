"""Compare two HEVC NVENC P2 bitrate targets on one generated reference."""

import argparse
from fractions import Fraction
import hashlib
import json
import math
from pathlib import Path
import re
import shutil
import statistics
import subprocess
import tempfile


FPS = 60
SECONDS = 3
FRAME_COUNT = FPS * SECONDS
WIDTH, HEIGHT = 1280, 720
# RecordingPresets.High HEVC at 1280x720/60, truncated as in VideoKbps.
BASELINE_KBPS = 10886
COLOR = ["-color_range", "tv", "-colorspace", "bt709",
         "-color_primaries", "bt709", "-color_trc", "bt709"]


def bitrate(value):
    target = int(value)
    if not 500 <= target <= 250_000:
        raise argparse.ArgumentTypeError("target must be 500–250000 kbps")
    return target


def run(directory, command):
    with (directory / "commands.jsonl").open("a", encoding="utf-8") as log:
        log.write(json.dumps(command) + "\n")
    result = subprocess.run(
        command, cwd=directory, capture_output=True, text=True,
        encoding="utf-8", errors="replace", timeout=120,
    )
    with (directory / "stderr.log").open("a", encoding="utf-8") as log:
        log.write(result.stderr)
    result.check_returncode()
    return result


def probe(directory, ffprobe, filename, *options):
    result = run(directory, [
        ffprobe, "-v", "error", "-threads", "2", "-of", "json", *options, filename,
    ])
    if result.stderr:
        raise ValueError(f"{filename}: ffprobe reported a decoding or probing error")
    return json.loads(result.stdout)


def validate_timeline(stream, frames, filename):
    geometry = tuple(stream.get(key) for key in (
        "width", "height", "pix_fmt", "sample_aspect_ratio",
    ))
    if geometry != (WIDTH, HEIGHT, "yuv420p", "1:1"):
        raise ValueError(f"{filename}: unexpected video format {geometry}")
    time_base = Fraction(stream["time_base"])
    if len(frames) != FRAME_COUNT or any(
        int(frame["pts"]) * time_base != Fraction(index, FPS)
        for index, frame in enumerate(frames)
    ):
        raise ValueError(f"{filename}: expected {FRAME_COUNT} decoded frames on the exact {FPS}-fps grid")


def video_frames(directory, ffprobe, filename):
    data = probe(directory, ffprobe, filename, "-select_streams", "v:0",
                 "-show_streams", "-show_frames", "-show_entries",
                 "stream=codec_name,width,height,pix_fmt,sample_aspect_ratio,color_range,"
                 "color_space,color_primaries,color_transfer,time_base,duration_ts"
                 ":frame=pts,key_frame,pict_type")
    frames = data["frames"]
    stream = data["streams"][0]
    validate_timeline(stream, frames, filename)
    return stream, frames


def audio_packets(directory, ffprobe, filename):
    data = probe(directory, ffprobe, filename, "-select_streams", "a", "-show_streams",
                 "-show_packets", "-show_data_hash", "sha256", "-show_entries",
                 "stream=codec_name,channels,sample_rate,time_base,extradata_hash"
                 ":packet=pts,dts,duration,size,data_hash:packet_side_data")
    streams = data["streams"]
    if len(streams) != 1 or streams[0]["codec_name"] != "aac" or not data.get("packets"):
        raise ValueError(f"{filename}: expected one populated AAC stream")
    return data


def measure(directory, ffmpeg, ffprobe, filename, audio):
    stream, frames = video_frames(directory, ffprobe, filename)
    keys = [index for index, frame in enumerate(frames) if frame["key_frame"]]
    color = tuple(stream.get(key) for key in (
        "color_range", "color_space", "color_primaries", "color_transfer",
    ))
    if color != ("tv", "bt709", "bt709", "bt709"):
        raise ValueError(f"{filename}: unexpected video color metadata {color}")
    if (stream["codec_name"] != "hevc" or keys != list(range(0, FRAME_COUNT, FPS))
            or any(frame["pict_type"] == "B" for frame in frames)):
        raise ValueError(f"{filename}: expected HEVC, one-second keyframes and no B-frames")
    duration = int(stream["duration_ts"]) * Fraction(stream["time_base"])
    if duration != SECONDS or audio_packets(directory, ffprobe, filename) != audio:
        raise ValueError(f"{filename}: unexpected duration or AAC packets/timing")

    packets = probe(directory, ffprobe, filename, "-select_streams", "v:0",
                    "-show_packets", "-show_entries", "packet=size")["packets"]
    video_bytes = sum(int(packet["size"]) for packet in packets)
    audio_bytes = sum(int(packet["size"]) for packet in audio["packets"])
    file_bytes = (directory / filename).stat().st_size
    psnr_log = f"{filename}.psnr.log"
    ssim_log = f"{filename}.ssim.log"
    # Probed PTS must already agree. NUT/FFV1 does not preserve color tags in all
    # FFmpeg builds. Declare the reference interpretation without changing pixels.
    filters = (
        "[0:v]settb=1/60,split[vp][vs];"
        "[1:v]settb=1/60,setparams=range=limited:color_primaries=bt709:"
        "color_trc=bt709:colorspace=bt709,split[rp][rs];"
        f"[vp][rp]psnr=stats_file={psnr_log}:shortest=1:repeatlast=0[p];"
        f"[vs][rs]ssim=stats_file={ssim_log}:shortest=1:repeatlast=0[s]"
    )
    log = run(directory, [
        ffmpeg, "-nostdin", "-hide_banner", "-nostats", "-xerror",
        "-threads", "2", "-i", filename, "-threads", "2", "-i", "reference.nut",
        "-filter_complex_threads", "2", "-filter_complex", filters,
        "-map", "[p]", "-map", "[s]", "-fps_mode", "passthrough", "-f", "null", "-",
    ]).stderr
    for stats in (psnr_log, ssim_log):
        indices = re.findall(r"^n:\s*(\d+)", (directory / stats).read_text(), re.MULTILINE)
        if list(map(int, indices)) != list(range(1, FRAME_COUNT + 1)):
            raise ValueError(f"{filename}: {stats} did not score every aligned frame")
    psnr = float(re.search(r"PSNR .*?average:(\S+)", log)[1])
    ssim = float(re.search(r"SSIM .*?All:(\S+)", log)[1])
    return {
        "file": filename,
        "video_seconds": float(duration),
        "decoded_frames": len(frames),
        "keyframe_indices": keys,
        "file_bytes": file_bytes,
        "video_packet_bytes": video_bytes,
        "audio_packet_bytes": audio_bytes,
        "container_other_bytes": file_bytes - video_bytes - audio_bytes,
        "video_mbps": video_bytes * 8 / (SECONDS * 1_000_000),
        "overall_mbps_per_video_second": file_bytes * 8 / (SECONDS * 1_000_000),
        "psnr_db": psnr if math.isfinite(psnr) else "inf",
        "ssim": ssim,
    }


def benchmark(directory, ffmpeg, ffprobe, baseline, candidate, pairs):
    versions = {
        tool: run(directory, [path, "-version"]).stdout.splitlines()[0]
        for tool, path in (("ffmpeg", ffmpeg), ("ffprobe", ffprobe))
    }
    common = [ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-n"]
    run(directory, common + [
        "-filter_threads", "1", "-f", "lavfi", "-i", "testsrc2=size=1344x768:rate=60",
        "-vf", "crop=1280:720:32:24,noise=alls=12:all_seed=407:allf=t,setsar=1",
        "-frames:v", str(FRAME_COUNT), "-an", "-c:v", "ffv1", "-threads", "2",
        "-pix_fmt", "yuv420p", *COLOR, "reference.nut",
    ])
    video_frames(directory, ffprobe, "reference.nut")
    run(directory, common + [
        "-f", "lavfi", "-i", "sine=frequency=997:sample_rate=48000",
        "-t", str(SECONDS), "-c:a", "aac", "-b:a", "160k", "-ac", "2", "audio.m4a",
    ])
    audio = audio_packets(directory, ffprobe, "audio.m4a")
    targets = {"A": baseline, "B": candidate}
    results = []
    for pair in range(1, pairs + 1):
        for arm in ("AB" if pair % 2 else "BA"):
            filename = f"{pair}-{arm}.mp4"
            target = targets[arm]
            run(directory, common + [
                "-threads", "2", "-i", "reference.nut", "-i", "audio.m4a",
                "-map", "0:v:0", "-map", "1:a:0", "-c:a", "copy",
                "-c:v", "hevc_nvenc", "-preset", "p2", "-tune", "hq", "-rc", "vbr",
                "-b:v", str(target * 1000), "-maxrate", str(target * 1500),
                "-bufsize", str(target * 2000), "-g", str(FPS), "-bf", "0",
                "-force_key_frames", "expr:gte(t,n_forced)", "-forced-idr", "1",
                "-pix_fmt", "yuv420p", *COLOR, "-fps_mode", "passthrough",
                "-video_track_timescale", str(FPS * 1000), filename,
            ])
            row = {"pair": pair, "arm": arm, **measure(directory, ffmpeg, ffprobe, filename, audio)}
            results.append(row)
            print(f"{filename}: {row['video_mbps']:.3f} video Mb/s, "
                  f"PSNR {row['psnr_db']} dB, SSIM {row['ssim']}", flush=True)
    medians = {
        arm: {
            key: statistics.median(
                float(row[key]) for row in results if row["arm"] == arm
            )
            for key in ("file_bytes", "video_mbps", "overall_mbps_per_video_second", "psnr_db", "ssim")
        }
        for arm in targets
    }
    for median in medians.values():
        if math.isinf(median["psnr_db"]):
            median["psnr_db"] = "inf"
    with (directory / "reference.nut").open("rb") as reference:
        reference_hash = hashlib.file_digest(reference, "sha256").hexdigest()
    with (directory / "results.json").open("w", encoding="utf-8") as output:
        json.dump({
            "versions": versions,
            "reference_sha256": reference_hash,
            "targets_kbps": targets, "results": results, "medians": medians,
        }, output, indent=2, allow_nan=False)
        output.write("\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--candidate-kbps", type=bitrate, required=True)
    parser.add_argument("--baseline-kbps", type=bitrate, default=BASELINE_KBPS)
    parser.add_argument("--pairs", type=int, choices=(1, 2, 3), default=3)
    parser.add_argument("--ffmpeg", default="ffmpeg")
    parser.add_argument("--ffprobe", default="ffprobe")
    args = parser.parse_args()
    if args.baseline_kbps == args.candidate_kbps:
        parser.error("choose different A and B targets")
    ffmpeg, ffprobe = (shutil.which(tool) for tool in (args.ffmpeg, args.ffprobe))
    if ffmpeg is None or ffprobe is None:
        parser.error("FFmpeg and ffprobe are required; use PATH or provide their executable paths")
    root = Path(__file__).resolve().parents[1] / ".quickclip-local" / "benchmarks"
    root.mkdir(parents=True, exist_ok=True)
    directory = Path(tempfile.mkdtemp(prefix="hevc-quality-", dir=root))
    print(f"Evidence directory: {directory}", flush=True)
    try:
        benchmark(directory, str(Path(ffmpeg).resolve()), str(Path(ffprobe).resolve()),
                  args.baseline_kbps, args.candidate_kbps, args.pairs)
    except (OSError, subprocess.SubprocessError, ValueError, KeyError) as error:
        parser.exit(1, f"Benchmark failed: {error}\nSee {directory} for evidence.\n")


if __name__ == "__main__":
    main()
