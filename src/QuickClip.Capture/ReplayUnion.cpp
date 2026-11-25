#include "ReplayUnion.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <numeric>
#include <stdexcept>
#include <string_view>

extern "C" {
#include <libavutil/intreadwrite.h>
#include <libavutil/sha.h>
}

namespace
{
    constexpr int MaxPackets = 1'000'000;
    constexpr int MaxStreams = 1 + qc::PacketRing::MaxAudioStreams;
    constexpr int AacFrameSamples = 1024;
    constexpr int AacSampleRate = 48'000;
    constexpr int64_t MaxHistoryUs = 2LL * AacFrameSamples * 1'000'000 / AacSampleRate + 2;
    constexpr int MaxHistoryPacketBytes = 4096;
    constexpr int MaxHistoryPackets = 2 * (MaxStreams - 1);
    constexpr int64_t MaxTimelineUs = 604'800'000'000;
    constexpr AVRational Microseconds{1, 1'000'000};
    constexpr uint64_t LegacyMagic = 0x32304e554c504351ULL;
    constexpr uint64_t Magic = 0x33304e554c504351ULL;
    constexpr char SourcePacketLimit[] =
        "The selected clips exceed the 1,000,000 source packet limit (including overlap). Select fewer or shorter clips.";
    using Cancel = int(__stdcall*)();
    using Digest = std::array<uint8_t, 32>;

    struct Header
    {
        uint64_t magic;
        int64_t session, epoch, startUs;
        int32_t streams, packets;
    };

    struct Timing
    {
        int64_t timeUs, sequence, pts, dts, duration;
        int32_t stream, key;
        std::array<uint8_t, 16> skipSamples;
    };
    static_assert(sizeof(Header) == 40 && sizeof(Timing) == 64 && sizeof(AVRational) == 8);

    void Require(bool condition, const char* reason)
    {
        if (!condition) throw std::runtime_error(reason);
    }

    void Check(Cancel cancelled)
    {
        if (cancelled && cancelled()) throw std::runtime_error("Combining clips was cancelled.");
    }

    struct Proof
    {
        struct HistoryPacket
        {
            Timing timing;
            std::vector<uint8_t> payload;
        };
        Header header{};
        std::vector<AVRational> bases;
        std::vector<Timing> packets;
        std::vector<HistoryPacket> history;
    };

    template<typename T> void Read(std::ifstream& file, T* data, size_t size)
    {
        Require(!!file.read(reinterpret_cast<char*>(data), size * sizeof(T)), "Packet proof is incomplete.");
    }

    Proof ReadProof(const wchar_t* path, int& remaining)
    {
        const std::filesystem::path name(path);
        std::ifstream file(name, std::ios::binary);
        Proof proof;
        auto& h = proof.header;
        Read(file, &h, 1);
        Require((h.magic == Magic || h.magic == LegacyMagic) && h.session > 0 && h.epoch > 0 && h.startUs >= 0 &&
            h.startUs <= MaxTimelineUs && h.streams > 0 && h.streams <= MaxStreams &&
            h.packets > 0,
            "Packet proof is invalid.");
        Require(h.packets <= remaining, SourcePacketLimit);
        const auto regularSize = sizeof(Header) + h.streams * sizeof(AVRational) + h.packets * sizeof(Timing);
        const auto fileSize = std::filesystem::file_size(name);
        Require(fileSize >= regularSize && fileSize - regularSize <=
            (h.magic == Magic ? sizeof(int32_t) + MaxHistoryPackets *
                (sizeof(Timing) + sizeof(int32_t) + MaxHistoryPacketBytes) : 0), "Packet proof size is invalid.");
        remaining -= h.packets;
        proof.bases.resize(h.streams);
        proof.packets.resize(h.packets);
        Read(file, proof.bases.data(), proof.bases.size());
        Read(file, proof.packets.data(), proof.packets.size());
        for (const auto base : proof.bases)
            Require(base.num == 1 && base.den > 0 && base.den <= Microseconds.den, "Unsupported original timebase.");
        for (const auto& p : proof.packets)
        {
            Require(p.stream >= 0 && p.stream < h.streams && p.timeUs >= h.startUs && p.timeUs <= MaxTimelineUs &&
                p.pts >= 0 && p.pts <= MaxTimelineUs && p.dts == p.pts && p.duration >= 0 && p.duration <= 1'000'000 &&
                (p.stream != 0 || p.sequence > 0) && (p.key == 0 || p.key == 1),
                "Original packet timing or decode order is unsupported.");
            const auto time = av_rescale_q(p.pts, proof.bases[p.stream], Microseconds);
            Require(std::abs(time - p.timeUs) <= 1, "Original packet timestamps disagree.");
        }
        if (h.magic == Magic)
        {
            int32_t count;
            Read(file, &count, 1);
            Require(count >= 0 && count <= 2 * (h.streams - 1), "Packet proof audio history is invalid.");
            Require(count <= remaining, SourcePacketLimit);
            remaining -= count;
            std::array<int, MaxStreams> seen{};
            for (int i = 0; i < count; ++i)
            {
                Timing p;
                int32_t size;
                Read(file, &p, 1);
                Read(file, &size, 1);
                Require(p.stream > 0 && p.stream < h.streams && ++seen[p.stream] <= 2 &&
                    p.timeUs >= h.startUs - MaxHistoryUs && p.timeUs < h.startUs &&
                    p.dts == p.pts && p.pts >= -AacFrameSamples && p.pts <= MaxTimelineUs &&
                    p.duration == AacFrameSamples && p.sequence == 0 && p.key == 1 &&
                    av_cmp_q(proof.bases[p.stream], AVRational{1, AacSampleRate}) == 0 &&
                    std::abs(av_rescale_q(p.pts, proof.bases[p.stream], Microseconds) - p.timeUs) <= 1 &&
                    size > 0 && size <= MaxHistoryPacketBytes, "Packet proof audio history is invalid.");
                auto& history = proof.history.emplace_back(Proof::HistoryPacket{p, std::vector<uint8_t>(size)});
                Read(file, history.payload.data(), size);
            }
            Require(file.peek() == std::char_traits<char>::eof(), "Packet proof contains unexpected data.");
        }
        return proof;
    }

    struct Input
    {
        AVFormatContext* format = nullptr;
        Input(const wchar_t* path, const char* demuxer)
        {
            Require(avformat_open_input(&format, qc::Narrow(path).c_str(), av_find_input_format(demuxer), nullptr) >= 0,
                "The original replay media could not be opened.");
        }
        ~Input() { avformat_close_input(&format); }
        Input(const Input&) = delete;
        Input& operator=(const Input&) = delete;
    };

    struct Output
    {
        AVFormatContext* format = nullptr;
        ~Output()
        {
            if (!format) return;
            avio_closep(&format->pb);
            avformat_free_context(format);
        }
    };

    struct Packet
    {
        AVPacket* packet = av_packet_alloc();
        Packet() { if (!packet) throw std::bad_alloc(); }
        ~Packet() { av_packet_free(&packet); }
    };

    struct Hasher
    {
        AVSHA* sha = av_sha_alloc();
        Hasher() { if (!sha) throw std::bad_alloc(); }
        ~Hasher() { av_free(sha); }
        Digest Hash(const AVPacket* packet)
        {
            Digest digest{};
            av_sha_init(sha, 256);
            av_sha_update(sha, packet->data, packet->size);
            av_sha_final(sha, digest.data());
            return digest;
        }
    };

    std::string_view TrackTitle(const AVStream* stream, const char* key = "title")
    {
        const auto* tag = av_dict_get(stream->metadata, key, nullptr, 0);
        return tag ? tag->value : "";
    }

    std::array<uint8_t, 16> OriginalSkipSamples(const AVPacket* packet)
    {
        std::array<uint8_t, 16> skip{};
        size_t count = 0;
        const auto* data = av_packet_get_side_data(packet, AV_PKT_DATA_SKIP_SAMPLES, &count);
        if (data && count >= 10) std::copy_n(data, 10, skip.begin());
        return skip;
    }

    bool HasDiscardPadding(const std::array<uint8_t, 16>& skip)
    {
        return std::any_of(skip.begin(), skip.begin() + 8, [](uint8_t byte) { return byte != 0; });
    }

    int64_t AudioDecodeStart(int64_t origin)
    {
        return origin - origin % AacFrameSamples - AacFrameSamples;
    }

    bool Compatible(const AVStream* a, const AVStream* b)
    {
        const auto& x = *a->codecpar;
        const auto& y = *b->codecpar;
        return x.codec_type == y.codec_type && x.codec_id == y.codec_id &&
            x.format == y.format && x.width == y.width && x.height == y.height &&
            x.profile == y.profile && x.level == y.level &&
            x.sample_rate == y.sample_rate && x.frame_size == y.frame_size &&
            x.initial_padding == y.initial_padding && x.trailing_padding == y.trailing_padding &&
            av_channel_layout_compare(&x.ch_layout, &y.ch_layout) == 0 &&
            x.field_order == y.field_order && x.color_range == y.color_range &&
            x.color_primaries == y.color_primaries && x.color_trc == y.color_trc &&
            x.color_space == y.color_space && x.chroma_location == y.chroma_location &&
            x.sample_aspect_ratio.num == y.sample_aspect_ratio.num &&
            x.sample_aspect_ratio.den == y.sample_aspect_ratio.den &&
            x.extradata_size == y.extradata_size &&
            (!x.extradata_size || memcmp(x.extradata, y.extradata, x.extradata_size) == 0);
    }

    struct Source
    {
        const wchar_t* path;
        Proof proof;
    };

    struct KeptPacket
    {
        Timing timing;
        Digest digest;
    };

    bool SameTiming(const Timing& a, const Timing& b)
    {
        // Native writes a nominal duration on the final video packet only
        // after recording this timing. Compare original timing on both sides.
        return a.timeUs == b.timeUs && a.sequence == b.sequence && a.pts == b.pts &&
            a.duration == b.duration && a.key == b.key && a.skipSamples == b.skipSamples;
    }

    // MP4 has no default flag. The muxer enables every default track and, when
    // a media type has none, its first track; readback reports enabled tracks
    // as default. Model that exactly instead of accepting any disposition.
    bool Mp4Default(const AVFormatContext* format, unsigned index)
    {
        const auto type = format->streams[index]->codecpar->codec_type;
        if (format->streams[index]->disposition & AV_DISPOSITION_DEFAULT) return true;
        for (unsigned i = 0; i < format->nb_streams; ++i)
            if (format->streams[i]->codecpar->codec_type == type &&
                ((format->streams[i]->disposition & AV_DISPOSITION_DEFAULT) || i < index)) return false;
        return true;
    }

    void ValidateOutput(const wchar_t* path, AVFormatContext* reference,
        const std::vector<std::map<int64_t, KeptPacket>>& kept, const std::vector<AVRational>& bases,
        int64_t startUs, Hasher& hasher, Cancel cancelled)
    {
        Input input(path, "mov");
        auto* media = input.format;
        Require(media->nb_streams == kept.size(), "Combined replay stream count changed.");
        std::vector<std::map<int64_t, KeptPacket>::const_iterator> next;
        for (unsigned i = 0; i < media->nb_streams; ++i)
        {
            auto* original = reference->streams[i];
            auto* actual = media->streams[i];
            auto& a = *original->codecpar;
            auto& b = *actual->codecpar;
            Require(a.codec_id == b.codec_id && a.width == b.width && a.height == b.height &&
                a.sample_rate == b.sample_rate && av_channel_layout_compare(&a.ch_layout, &b.ch_layout) == 0 &&
                a.extradata_size == b.extradata_size &&
                (!a.extradata_size || memcmp(a.extradata, b.extradata, a.extradata_size) == 0) &&
                !!(actual->disposition & AV_DISPOSITION_DEFAULT) == Mp4Default(reference, i) &&
                (i == 0 || TrackTitle(original) == TrackTitle(actual, "handler_name")),
                "Combined replay codec configuration or track identity changed.");
            next.push_back(kept[i].begin());
        }
        Packet holder;
        int read, count = 0;
        while ((read = av_read_frame(media, holder.packet)) >= 0)
        {
            const auto* p = holder.packet;
            const auto s = p->stream_index;
            Require(s >= 0 && s < static_cast<int>(next.size()) && next[s] != kept[s].end(),
                "Combined replay contains an unexpected packet.");
            const bool first = next[s] == kept[s].begin();
            const auto& expected = (next[s]++)->second;
            const auto base = bases[s];
            const int64_t pts = expected.timing.pts - av_rescale_q(startUs, Microseconds, base);
            const auto outputBase = media->streams[s]->time_base;
            const auto skip = OriginalSkipSamples(p);
            Require(p->pts != AV_NOPTS_VALUE && p->dts == p->pts &&
                av_compare_ts(pts, base, p->pts, outputBase) == 0 &&
                (s == 0 || av_compare_ts(expected.timing.duration, base, p->duration, outputBase) == 0) &&
                AV_RL32(skip.data()) == (s && first ? -pts : 0) && AV_RL32(skip.data() + 4) == 0 &&
                !!(p->flags & AV_PKT_FLAG_DISCARD) == (s && pts + expected.timing.duration <= 0) &&
                hasher.Hash(p) == expected.digest, "Combined replay changed encoded data or exact timing.");
            av_packet_unref(holder.packet);
            if ((++count & 255) == 0) Check(cancelled);
        }
        Require(read == AVERROR_EOF, "Combined replay could not be read back.");
        for (size_t i = 0; i < next.size(); ++i)
            Require(next[i] == kept[i].end(), "Combined replay is missing encoded packets.");
    }

    void Combine(const wchar_t* const* media, const wchar_t* const* proofs, int count,
        int64_t epoch, int64_t fromUs, int64_t toUs, const wchar_t* destination,
        int64_t& decodeStartUs, Cancel cancelled)
    {
        Require(media && proofs && count > 0 && count <= 128 && epoch > 0 &&
            fromUs >= 0 && toUs > fromUs && toUs <= MaxTimelineUs &&
            toUs - fromUs <= 3'600'000'000LL && (destination || count == 1), "Invalid replay union bounds.");
        int remaining = MaxPackets;
        std::vector<Source> sources;
        int64_t startUs = -1;
        for (int i = 0; i < count; ++i)
        {
            Check(cancelled);
            Require(media[i] && proofs[i], "A recorded packet proof is missing.");
            auto proof = ReadProof(proofs[i], remaining);
            Require(proof.header.epoch == epoch && (sources.empty() ||
                proof.header.session == sources.front().proof.header.session), "The capture session or source changed.");
            for (const auto& p : proof.packets)
                if (p.stream == 0 && p.key && p.timeUs <= fromUs) startUs = std::max(startUs, p.timeUs);
            sources.push_back({ media[i], std::move(proof) });
        }
        Require(startUs >= 0, "No original keyframe covers the selected start.");
        std::stable_sort(sources.begin(), sources.end(), [](const Source& a, const Source& b) {
            return a.proof.header.startUs < b.proof.header.startUs;
        });
        const auto& bases = sources.front().proof.bases;
        Input reference(sources.front().path, "matroska");
        auto* original = reference.format;
        Require(original->nb_streams == bases.size(), "The original stream layout changed.");
        Require(bases.size() == 1 || destination, "AAC history must be packed with a playback edit.");
        for (const auto& source : sources)
            Require(bases.size() == 1 || source.proof.header.magic == Magic,
                "An original replay lacks verified AAC decoder history. The clips remain separate.");
        Output output;
        if (destination)
        {
            Require(avformat_alloc_output_context2(&output.format, nullptr, "mp4", qc::Narrow(destination).c_str()) >= 0 &&
                output.format, "Could not create staged replay media.");
            if (const auto* captured = av_dict_get(original->metadata, "creation_time", nullptr, 0))
                av_dict_set(&output.format->metadata, "creation_time", captured->value, 0);
            for (unsigned s = 0; s < original->nb_streams; ++s)
            {
                auto* a = original->streams[s];
                auto* b = avformat_new_stream(output.format, nullptr);
                Require(b && avcodec_parameters_copy(b->codecpar, a->codecpar) >= 0, "Could not copy replay stream parameters.");
                b->codecpar->codec_tag = 0;
                if (s > 0 && b->codecpar->codec_id == AV_CODEC_ID_AAC)
                    b->codecpar->frame_size = AacFrameSamples;
                b->time_base = bases[s];
                b->avg_frame_rate = a->avg_frame_rate;
                b->disposition = (a->disposition & ~AV_DISPOSITION_DEFAULT) |
                    (Mp4Default(original, s) ? AV_DISPOSITION_DEFAULT : 0);
                av_dict_copy(&b->metadata, a->metadata, 0);
                if (auto title = TrackTitle(a); !title.empty()) av_dict_set(&b->metadata, "handler_name", title.data(), 0);
            }
            int64_t scale = 1;
            for (auto base : bases)
            {
                scale = std::lcm(scale, static_cast<int64_t>(base.den));
                Require(scale <= INT_MAX, "The original clocks cannot share an exact container timebase.");
            }
            AVDictionary* options = nullptr;
            av_dict_set_int(&options, "movie_timescale", scale, 0);
            // Negative audio timestamps are decoder pre-roll. The edit list
            // presents sample zero with the first video frame.
            output.format->avoid_negative_ts = AVFMT_AVOID_NEG_TS_DISABLED;
            av_dict_set_int(&options, "use_editlist", 1, 0);
            int ret = avio_open(&output.format->pb, qc::Narrow(destination).c_str(), AVIO_FLAG_WRITE);
            if (ret >= 0) ret = avformat_write_header(output.format, &options);
            av_dict_free(&options);
            Require(ret >= 0, "Could not open staged replay media.");
        }

        std::vector<std::map<int64_t, KeptPacket>> kept(bases.size());
        std::vector<int64_t> origins;
        for (auto base : bases) origins.push_back(av_rescale_q(startUs, Microseconds, base));
        Hasher hasher;
        Packet holder;
        auto keep = [&](AVPacket* p, const Timing& timing, AVRational savedBase)
        {
            const int s = timing.stream;
            const auto base = bases[s];
            const auto origin = origins[s];
            const auto firstPts = s == 0 ? origin : AudioDecodeStart(origin);
            if (timing.pts < firstPts || timing.timeUs > toUs) return;
            const auto digest = hasher.Hash(p);
            auto& stream = kept[s];
            const auto found = stream.find(timing.dts);
            if (found != stream.end())
            {
                Require(SameTiming(found->second.timing, timing) && found->second.digest == digest,
                    "Encoded packets in the overlap disagree.");
                return;
            }
            Require(stream.empty() || stream.rbegin()->first < timing.dts, "Original coverage is out of order.");
            if (stream.empty())
                Require(s == 0 ? timing.key && timing.timeUs == startUs : timing.pts == firstPts,
                    "An original stream lacks decoder history at the selected start.");
            else
            {
                const auto& previous = stream.rbegin()->second.timing;
                Require(s == 0 ? timing.sequence == previous.sequence + 1 &&
                    timing.timeUs - previous.timeUs <= 250'000 :
                    timing.dts - previous.dts == previous.duration,
                    "A stream has missing original packet or audio sample coverage.");
            }
            Require((s == 0 || timing.duration == AacFrameSamples) && !HasDiscardPadding(timing.skipSamples),
                "Original AAC frame length or discard padding cannot be joined safely.");
            stream.emplace_hint(stream.end(), timing.dts, KeptPacket{ timing, digest });
            if (!output.format) return;
            // Matroska demux padding can differ by snapshot. Apply only the
            // final MP4 edit to the sample boundaries from capture.
            av_packet_side_data_remove(p->side_data, &p->side_data_elems, AV_PKT_DATA_SKIP_SAMPLES);
            p->pts = timing.pts - origin;
            p->dts = timing.dts - origin;
            p->duration = timing.duration > 0 ? timing.duration : av_rescale_q(p->duration, savedBase, base);
            p->pos = -1;
            p->stream_index = s;
            av_packet_rescale_ts(p, base, output.format->streams[s]->time_base);
            Require(av_interleaved_write_frame(output.format, p) >= 0, "Replay packet muxing failed.");
        };
        for (const auto& source : sources)
        {
            Check(cancelled);
            const auto& proof = source.proof;
            Input input(source.path, "matroska");
            Require(input.format->nb_streams == bases.size() && proof.bases.size() == bases.size(), "Replay stream layouts differ.");
            std::vector<std::vector<const Timing*>> ordinals(bases.size());
            std::vector<size_t> next(bases.size());
            for (const auto& timing : proof.packets) ordinals[timing.stream].push_back(&timing);
            for (size_t s = 0; s < bases.size(); ++s)
            {
                auto* a = original->streams[s];
                auto* b = input.format->streams[s];
                Require(av_cmp_q(proof.bases[s], bases[s]) == 0 && av_cmp_q(a->time_base, b->time_base) == 0 &&
                    a->disposition == b->disposition && TrackTitle(a) == TrackTitle(b) && Compatible(a, b) &&
                    (s == 0 ? a->codecpar->codec_type == AVMEDIA_TYPE_VIDEO :
                        a->codecpar->codec_id == AV_CODEC_ID_AAC && a->codecpar->sample_rate == AacSampleRate &&
                        av_cmp_q(bases[s], AVRational{1, AacSampleRate}) == 0 &&
                        a->codecpar->extradata_size >= 2 && (a->codecpar->extradata[0] >> 3) == 2),
                    "Replay stream configuration, original timebase or track identity changed.");
            }
            for (const auto& history : proof.history)
            {
                auto* p = holder.packet;
                Require(av_new_packet(p, static_cast<int>(history.payload.size())) >= 0, "Could not read AAC decoder history.");
                memcpy(p->data, history.payload.data(), history.payload.size());
                p->flags = AV_PKT_FLAG_KEY;
                keep(p, history.timing, bases[history.timing.stream]);
                av_packet_unref(p);
            }
            int read, visited = 0;
            while ((read = av_read_frame(input.format, holder.packet)) >= 0)
            {
                auto* p = holder.packet;
                const int s = p->stream_index;
                Require(s >= 0 && s < static_cast<int>(bases.size()) && next[s] < ordinals[s].size(),
                    "Original media contains packets outside its capture proof.");
                const auto& timing = *ordinals[s][next[s]++];
                const auto base = bases[s];
                const auto savedBase = input.format->streams[s]->time_base;
                const auto offset = av_rescale_q(proof.header.startUs, Microseconds, base);
                size_t sideSize = 0;
                Require(p->pts == av_rescale_q(timing.pts - offset, base, savedBase) &&
                    (s != 0 || !!(p->flags & AV_PKT_FLAG_KEY) == timing.key) &&
                    !av_packet_get_side_data(p, AV_PKT_DATA_NEW_EXTRADATA, &sideSize) &&
                    !av_packet_get_side_data(p, AV_PKT_DATA_PARAM_CHANGE, &sideSize),
                    "Original muxed packets disagree with capture timing.");
                keep(p, timing, savedBase);
                av_packet_unref(holder.packet);
                if ((++visited & 255) == 0) Check(cancelled);
            }
            Require(read == AVERROR_EOF, "Original replay media is incomplete.");
            for (size_t s = 0; s < next.size(); ++s)
                Require(next[s] == ordinals[s].size(), "Original media is missing packets from the capture proof.");
        }
        for (size_t s = 0; s < kept.size(); ++s)
        {
            Require(!kept[s].empty(), "An original replay stream is empty.");
            const auto& end = kept[s].rbegin()->second.timing;
            // A replay keeps every AAC frame that starts by its last video
            // frame, but the frame containing that instant can still be in
            // the encoder when the replay is saved. Every original ends within
            // that one frame, so a union may too; a longer shortfall is
            // missing audio. Kept frames are already proven contiguous.
            Require(s == 0 ? end.timeUs == toUs :
                end.duration > 0 &&
                av_compare_ts(end.pts + end.duration + AacFrameSamples, bases[s], toUs, Microseconds) > 0,
                "An original stream does not cover the selected end.");
        }
        if (output.format)
        {
            Check(cancelled);
            Require(av_write_trailer(output.format) >= 0 && avio_closep(&output.format->pb) >= 0,
                "Combined replay media did not close successfully.");
            ValidateOutput(destination, original, kept, bases, startUs, hasher, cancelled);
        }
        decodeStartUs = startUs;
    }
}

void qc::WriteReplayUnionProof(const wchar_t* path, int64_t session, int64_t epoch,
    int64_t startUs, const std::vector<PacketRing::Entry>& packets, const std::vector<AVRational>& bases,
    const ReplayUnionAudioHistory& history) noexcept
{
    if (packets.empty() || packets.size() > MaxPackets || bases.empty() || bases.size() > MaxStreams) return;
    try
    {
        std::vector<Timing> timing;
        timing.reserve(packets.size());
        const auto describe = [](const PacketRing::Entry& e) {
            return Timing{e.timeUs, e.sequence, e.packet->pts, e.packet->dts, e.packet->duration,
                e.stream, e.key, OriginalSkipSamples(e.packet)};
        };
        for (const auto& e : packets)
        {
            if (!e.packet || e.stream < 0 || e.stream >= static_cast<int>(bases.size()) ||
                (e.stream == 0 && e.source != epoch)) return;
            timing.push_back(describe(e));
        }
        std::array<const PacketRing::Entry*, MaxHistoryPackets> retained{};
        int32_t count = 0;
        for (const auto& track : history.entries)
            for (const auto& entry : track)
                if (entry.packet && entry.stream < static_cast<int>(bases.size()) &&
                    entry.timeUs >= startUs - MaxHistoryUs && entry.packet->duration == AacFrameSamples &&
                    entry.packet->size > 0 && entry.packet->size <= MaxHistoryPacketBytes)
                    retained[count++] = &entry;
        if (packets.size() + count > MaxPackets) return;
        const Header header{ Magic, session, epoch, startUs, static_cast<int32_t>(bases.size()), static_cast<int32_t>(packets.size()) };
        const auto file = CreateFileW(path, GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return;
        auto write = [&](const void* bytes, size_t size) {
            DWORD written = 0;
            return WriteFile(file, bytes, static_cast<DWORD>(size), &written, nullptr) && written == size;
        };
        // Incomplete writes are rejected by the size check when the proof is read.
        if (write(&header, sizeof header) && write(bases.data(), bases.size() * sizeof(AVRational)) &&
            write(timing.data(), timing.size() * sizeof(Timing)) && write(&count, sizeof count))
            for (int i = 0; i < count; ++i)
            {
                const auto& entry = *retained[i];
                const auto p = describe(entry);
                const int32_t size = entry.packet->size;
                if (!write(&p, sizeof p) || !write(&size, sizeof size) || !write(entry.packet->data, size)) break;
            }
        CloseHandle(file);
    }
    catch (...) { /* Proof is optional; the independent replay save still succeeds. */ }
}

extern "C" __declspec(dllexport) int qc_combine_shared_replay(
    const wchar_t* const* media, const wchar_t* const* proofs, int count,
    int64_t epoch, int64_t fromUs, int64_t toUs, const wchar_t* destination, int64_t* decodeStartUs,
    Cancel cancelled, wchar_t* error, int errorLength)
{
    if (!decodeStartUs) return 0;
    try { Combine(media, proofs, count, epoch, fromUs, toUs, destination, *decodeStartUs, cancelled); return 1; }
    catch (const std::exception& ex)
    {
        if (error && errorLength > 0) wcsncpy_s(error, errorLength, qc::Widen(ex.what()).c_str(), _TRUNCATE);
        return 0;
    }
}

// Generated-media fixture. Exercise the same PacketRing snapshot, Matroska
// timestamp rebase and proof writer without initializing any acquisition.
// AAC masters use the capture encoder's LC profile with PNS disabled.
static int WriteGeneratedReplaySlice(const wchar_t* reference, const wchar_t* destination,
    const wchar_t* proofPath, int64_t fromUs, int64_t toUs, int64_t epoch, int64_t* startUs, int64_t* endUs,
    wchar_t* error, int errorLength, int64_t switchUs, int64_t audioEndUs = -1)
{
    try
    {
        Require(reference && destination && proofPath && startUs && endUs && fromUs >= 0 &&
            toUs > fromUs && toUs <= 300'000'000 && epoch > 0, "Invalid generated replay fixture.");
        Input input(reference, "mov");
        auto* in = input.format;
        Require(in->nb_streams > 0 && in->nb_streams <= MaxStreams, "Invalid generated replay streams.");
        qc::PacketRing ring(360'000'000);
        Packet holder;
        int count = 0, ret;
        while ((ret = av_read_frame(in, holder.packet)) >= 0)
        {
            auto* p = holder.packet;
            Require(++count < MaxPackets && p->pts != AV_NOPTS_VALUE, "Fixture packet limit exceeded.");
            // A continuous MP4 master has a startup edit. Capture receives
            // those same encoder packets before any container adds the edit.
            if (p->stream_index > 0 && p->pts == -AacFrameSamples)
                av_packet_side_data_remove(p->side_data, &p->side_data_elems, AV_PKT_DATA_SKIP_SAMPLES);
            const auto base = in->streams[p->stream_index]->time_base;
            int64_t time = av_rescale_q_rnd(p->pts, base, Microseconds, AV_ROUND_DOWN);
            // At save time the AAC frame containing the final video instant
            // can still be in the encoder: omit frames ending after audioEndUs.
            if (audioEndUs >= 0 && p->stream_index > 0 &&
                av_compare_ts(p->pts + p->duration, base, audioEndUs, Microseconds) > 0)
            {
                av_packet_unref(p);
                continue;
            }
            auto* copy = av_packet_clone(p);
            if (!copy) throw std::bad_alloc();
            const auto videoEpoch = switchUs >= 0 && time < switchUs ? epoch - 1 : epoch;
            ring.Push(copy, p->stream_index, time, (p->flags & AV_PKT_FLAG_KEY) != 0, p->stream_index == 0 ? videoEpoch : 0);
            av_packet_unref(p);
        }
        Require(ret == AVERROR_EOF, "Fixture media could not be read.");
        QcReplaySpan span{};
        qc::ReplayUnionAudioHistory history;
        auto entries = ring.Snapshot(fromUs, toUs, *startUs, &span, nullptr, 0, 0, nullptr, epoch, &history.entries);
        struct Cleanup
        {
            std::vector<qc::PacketRing::Entry>& entries;
            ~Cleanup() { for (auto& e : entries) av_packet_free(&e.packet); }
        } cleanup{entries};
        Require(!entries.empty(), "No generated fixture packets were retained.");
        *endUs = span.lastUs;
        std::stable_sort(entries.begin(), entries.end(), [](const auto& a, const auto& b) { return a.timeUs < b.timeUs; });
        Output output;
        Require(avformat_alloc_output_context2(&output.format, nullptr, "matroska", qc::Narrow(destination).c_str()) >= 0 &&
            output.format, "Could not create fixture Matroska.");
        std::vector<AVRational> bases;
        for (unsigned s = 0; s < in->nb_streams; ++s)
        {
            auto* a = in->streams[s];
            auto* b = avformat_new_stream(output.format, nullptr);
            Require(b && avcodec_parameters_copy(b->codecpar, a->codecpar) >= 0, "Could not copy fixture layout.");
            b->codecpar->codec_tag = 0;
            b->time_base = a->time_base;
            b->avg_frame_rate = a->avg_frame_rate;
            // Capture marks only the hybrid Full Mix default; MP4 masters
            // report their enabled first tracks as default.
            auto title = TrackTitle(a, "handler_name");
            b->disposition = s && title == "QuickClip Full Mix" ? AV_DISPOSITION_DEFAULT : 0;
            if (s && !title.empty()) av_dict_set(&b->metadata, "title", title.data(), 0);
            bases.push_back(a->time_base);
        }
        Require(avio_open(&output.format->pb, qc::Narrow(destination).c_str(), AVIO_FLAG_WRITE) >= 0 &&
            avformat_write_header(output.format, nullptr) >= 0, "Could not open fixture Matroska.");
        qc::WriteReplayUnionProof(proofPath, 123, epoch, *startUs, entries, bases, history);
        for (const auto& entry : entries)
        {
            auto* p = entry.packet;
            const auto base = bases[entry.stream];
            const auto offset = av_rescale_q(*startUs, Microseconds, base);
            p->pts -= offset;
            p->dts -= offset;
            p->stream_index = entry.stream;
            av_packet_rescale_ts(p, base, output.format->streams[entry.stream]->time_base);
            Require(av_interleaved_write_frame(output.format, p) >= 0, "Could not write fixture packets.");
        }
        Require(av_write_trailer(output.format) >= 0 && avio_closep(&output.format->pb) >= 0,
            "Fixture Matroska did not close.");
        return 1;
    }
    catch (const std::exception& ex)
    {
        if (error && errorLength > 0) wcsncpy_s(error, errorLength, qc::Widen(ex.what()).c_str(), _TRUNCATE);
        return 0;
    }
}

extern "C" __declspec(dllexport) int qc_test_write_replay_slice(const wchar_t* reference, const wchar_t* destination,
    const wchar_t* proofPath, int64_t fromUs, int64_t toUs, int64_t epoch, int64_t* startUs, int64_t* endUs,
    wchar_t* error, int errorLength)
{
    return WriteGeneratedReplaySlice(reference, destination, proofPath, fromUs, toUs, epoch,
        startUs, endUs, error, errorLength, -1);
}

extern "C" __declspec(dllexport) int qc_test_write_replay_slice_after_switch(const wchar_t* reference, const wchar_t* destination,
    const wchar_t* proofPath, int64_t fromUs, int64_t toUs, int64_t epoch, int64_t* startUs, int64_t* endUs,
    wchar_t* error, int errorLength, int64_t switchUs)
{
    return WriteGeneratedReplaySlice(reference, destination, proofPath, fromUs, toUs, epoch,
        startUs, endUs, error, errorLength, switchUs);
}

extern "C" __declspec(dllexport) int qc_test_write_replay_slice_pending_audio(const wchar_t* reference,
    const wchar_t* destination, const wchar_t* proofPath, int64_t fromUs, int64_t toUs, int64_t epoch,
    int64_t* startUs, int64_t* endUs, wchar_t* error, int errorLength, int64_t audioEndUs)
{
    return WriteGeneratedReplaySlice(reference, destination, proofPath, fromUs, toUs, epoch,
        startUs, endUs, error, errorLength, -1, audioEndUs);
}
