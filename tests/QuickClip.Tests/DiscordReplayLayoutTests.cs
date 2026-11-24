using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using QuickClip.Media;
using QuickClip.Recording;

namespace QuickClip.Tests;

public sealed class DiscordReplayLayoutTests
{
    [Fact]
    public async Task Replay_mkv_rebases_layout_transitions_to_the_retained_video_packets()
    {
        if (Environment.GetEnvironmentVariable("QUICKCLIP_CI") == "1") Assert.True(CaptureEngine.IsAvailable);
        if (!CaptureEngine.IsAvailable) return;
        CaptureEngine.Initialize();
        string ffmpeg = Assert.IsType<string>(Deps.FFmpeg);
        string ffprobe = Assert.IsType<string>(Deps.FFprobe);
        var scratch = Directory.CreateTempSubdirectory("qc-layout-");
        try
        {
            string input = Path.Combine(scratch.FullName, "generated.mkv");
            string output = Path.Combine(scratch.FullName, "replay.mkv");
            var generated = await Proc.RunAsync(ffmpeg,
                ["-hide_banner", "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                    "testsrc2=size=320x180:rate=10:duration=1.2", "-c:v", "libx264", "-threads", "2",
                    "-preset", "ultrafast", "-g", "2", "-keyint_min", "2", "-sc_threshold", "0", "-bf", "0", input]);
            Assert.True(generated.ExitCode == 0, generated.StdErr);
            Assert.Equal(1, qc_test_discord_replay_layout(input, output));
            var probe = await Proc.RunAsync(ffprobe,
                ["-v", "error", "-select_streams", "v:0", "-show_entries",
                    "format_tags=QUICKCLIP_DISCORD_LAYOUT:packet=pts_time", "-of", "json", output]);
            Assert.True(probe.ExitCode == 0, probe.StdErr);
            using var media = JsonDocument.Parse(probe.StdOut);
            var root = media.RootElement;
            using var timeline = JsonDocument.Parse(root.GetProperty("format").GetProperty("tags")
                .GetProperty("QUICKCLIP_DISCORD_LAYOUT").GetString()!);
            var data = timeline.RootElement;
            Assert.Equal(1, data.GetProperty("version").GetInt32());
            Assert.Equal(new[] { 320, 180 }, Integers(data.GetProperty("canvas")));
            Assert.Equal(new[] { 1, 1000 }, Integers(data.GetProperty("timeBase")));
            var events = data.GetProperty("events").EnumerateArray().ToArray();
            Assert.Equal(new[] { 0, 200, 400 }, events.Select(e => e.GetProperty("pts").GetInt32()));
            Assert.Equal(new[] { "main", "placeholder", "main" }, events.Select(e => e.GetProperty("type").GetString()));
            var packetPts = root.GetProperty("packets").EnumerateArray().Select(p =>
                decimal.Parse(p.GetProperty("pts_time").GetString()!, CultureInfo.InvariantCulture) * 1000).ToArray();
            Assert.Equal(new decimal[] { 0, 100, 200, 300, 400, 500, 600 }, packetPts);
            Assert.All(events, e => Assert.Equal(1, e.GetProperty("slots")[0].GetProperty("id").GetInt32()));
            Assert.False(events[1].GetProperty("slots")[0].GetProperty("displayed").GetBoolean());
            var restored = events[2].GetProperty("slots")[0];
            Assert.Equal(new[] { 2560, 1080 }, Integers(restored.GetProperty("native")));
            Assert.Equal(2, restored.GetProperty("blackBars").GetArrayLength());
            Assert.Equal(0.125, restored.GetProperty("fitted")[1].GetDouble(), precision: 8);

            var audioProbe = await Proc.RunAsync(ffprobe,
                ["-v", "error", "-select_streams", "a", "-show_entries",
                    "stream=index:stream_tags=title:stream_disposition=default:packet=stream_index,pts", "-of", "json", output]);
            Assert.True(audioProbe.ExitCode == 0, audioProbe.StdErr);
            using var audio = JsonDocument.Parse(audioProbe.StdOut);
            var streams = audio.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            Assert.Equal(new[] { "QuickClip Full Mix", "Game", "Chat", "Mic" },
                streams.Select(stream => stream.GetProperty("tags").GetProperty("title").GetString()));
            Assert.Equal(new[] { 1, 0, 0, 0 }, streams.Select(stream =>
                stream.GetProperty("disposition").GetProperty("default").GetInt32()));
            foreach (var stream in streams)
            {
                int index = stream.GetProperty("index").GetInt32();
                int[] pts = audio.RootElement.GetProperty("packets").EnumerateArray()
                    .Where(packet => packet.GetProperty("stream_index").GetInt32() == index)
                    .Select(packet => packet.GetProperty("pts").GetInt32()).ToArray();
                Assert.InRange(pts.First(), 0, 21);
                Assert.InRange(pts.Last(), 579, 600);
                Assert.All(pts.Zip(pts.Skip(1), (a, b) => b - a), step => Assert.InRange(step, 21, 22));
            }
        }
        finally { scratch.Delete(recursive: true); }

        static int[] Integers(JsonElement element) => element.EnumerateArray().Select(value => value.GetInt32()).ToArray();
    }

    [DllImport("QuickClipCapture.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int qc_test_discord_replay_layout(string input, string output);
}
