/* Bounded raw-media packet input -> one NUT stream. Built against pinned FFmpeg.
 * stdin: 8-byte LE header (kind, reserved[3], length), then payload.
 * kinds: 1 RGBA frame, 2 stereo s16le samples, 3 video EOF, 4 audio EOF.
 * EOF records are required: a broken producer must not look like completion.
 */
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <fcntl.h>
#include <io.h>
#else
#include <signal.h>
#endif
#include "libavformat/avformat.h"
#include "libavcodec/avcodec.h"
#include "libavutil/channel_layout.h"
#include "libavutil/intreadwrite.h"
#include "libavutil/pixfmt.h"

static int number(const char *text, int min, int max)
{
    char *end;
    errno = 0;
    long value = strtol(text, &end, 10);
    return !errno && *text && !*end && value >= min && value <= max ? (int)value : -1;
}

static int read_exact(uint8_t *data, size_t length)
{
    while (length) {
        size_t count = fread(data, 1, length, stdin);
        if (!count) return AVERROR_INVALIDDATA;
        data += count; length -= count;
    }
    return 0;
}

int main(int argc, char **argv)
{
    AVFormatContext *mux = NULL;
    AVPacket *packet = NULL;
    AVStream *video, *audio = NULL;
    int ret = AVERROR(EINVAL), width, height, has_audio;
    int video_done = 0, audio_done;
    int64_t frames = 0, samples = 0;
    if (argc != 4 || (width = number(argv[1], 1, 4096)) < 0 ||
        (height = number(argv[2], 1, 4096)) < 0 || (has_audio = number(argv[3], 0, 1)) < 0) {
        fprintf(stderr, "Usage: dvd-media-bridge WIDTH HEIGHT AUDIO(0|1)\n");
        return 2;
    }
    const int frame_bytes = width * height * 4;
    audio_done = !has_audio;
#ifdef _WIN32
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
#else
    signal(SIGPIPE, SIG_IGN);
#endif
    if ((ret = avformat_alloc_output_context2(&mux, NULL, "nut", "pipe:1")) < 0) goto done;
    mux->max_interleave_delta = 1;
    mux->flags |= AVFMT_FLAG_FLUSH_PACKETS;
    video = avformat_new_stream(mux, NULL);
    if (!video) { ret = AVERROR(ENOMEM); goto done; }
    video->time_base = (AVRational){1001, 30000};
    video->avg_frame_rate = (AVRational){30000, 1001};
    video->codecpar->codec_type = AVMEDIA_TYPE_VIDEO;
    video->codecpar->codec_id = AV_CODEC_ID_RAWVIDEO;
    video->codecpar->format = AV_PIX_FMT_RGBA;
    video->codecpar->codec_tag = avcodec_pix_fmt_to_codec_tag(AV_PIX_FMT_RGBA);
    video->codecpar->bits_per_coded_sample = 32;
    video->codecpar->width = width; video->codecpar->height = height;
    if (has_audio) {
        audio = avformat_new_stream(mux, NULL);
        if (!audio) { ret = AVERROR(ENOMEM); goto done; }
        audio->time_base = (AVRational){1, 48000};
        audio->codecpar->codec_type = AVMEDIA_TYPE_AUDIO;
        audio->codecpar->codec_id = AV_CODEC_ID_PCM_S16LE;
        audio->codecpar->format = AV_SAMPLE_FMT_S16;
        audio->codecpar->sample_rate = 48000;
        audio->codecpar->bits_per_coded_sample = 16;
        audio->codecpar->block_align = 4;
        av_channel_layout_default(&audio->codecpar->ch_layout, 2);
    }
    if ((ret = avio_open(&mux->pb, "pipe:1", AVIO_FLAG_WRITE)) < 0) goto done;
    AVDictionary *options = NULL;
    av_dict_set(&options, "write_index", "0", 0);
    ret = avformat_write_header(mux, &options);
    av_dict_free(&options);
    if (ret < 0) goto done;
    packet = av_packet_alloc();
    if (!packet) { ret = AVERROR(ENOMEM); goto done; }
    while (!video_done || !audio_done) {
        uint8_t header[8];
        if ((ret = read_exact(header, sizeof(header))) < 0) goto done;
        const int kind = header[0];
        const uint32_t length = AV_RL32(header + 4);
        if (header[1] || header[2] || header[3] ||
            !((kind == 1 && !video_done && length == frame_bytes) ||
              (kind == 2 && !audio_done && length && length <= 65536 && !(length % 4)) ||
              (kind == 3 && !video_done && !length) ||
              (kind == 4 && !audio_done && !length))) { ret = AVERROR_INVALIDDATA; goto done; }
        if (kind == 3) { video_done = 1; continue; }
        if (kind == 4) { audio_done = 1; continue; }
        if ((ret = av_new_packet(packet, length)) < 0 || (ret = read_exact(packet->data, length)) < 0) goto done;
        AVStream *stream = kind == 1 ? video : audio;
        AVRational time_base = kind == 1 ? (AVRational){1001, 30000} : (AVRational){1, 48000};
        packet->stream_index = stream->index;
        packet->pts = packet->dts = kind == 1 ? frames : samples;
        packet->duration = kind == 1 ? 1 : length / 4;
        packet->flags = AV_PKT_FLAG_KEY;
        av_packet_rescale_ts(packet, time_base, stream->time_base);
        if (kind == 1) frames++; else samples += length / 4;
        ret = av_interleaved_write_frame(mux, packet);
        av_packet_unref(packet);
        if (ret < 0) goto done;
    }
    // The producer closes stdin after both EOF records; reject trailing records.
    if (fgetc(stdin) != EOF || ferror(stdin)) { ret = AVERROR_INVALIDDATA; goto done; }
    ret = av_write_trailer(mux);
done:
    av_packet_free(&packet);
    if (mux) {
        int closed = avio_closep(&mux->pb);
        if (ret >= 0 && closed < 0) ret = closed;
        avformat_free_context(mux);
    }
    if (ret < 0) {
        char error[AV_ERROR_MAX_STRING_SIZE]; av_strerror(ret, error, sizeof(error));
        fprintf(stderr, "DVD media bridge failed: %s\n", error);
    } else fprintf(stderr, "DVD media bridge completed: videoFrames=%lld audioSamples=%lld\n", (long long)frames, (long long)samples);
    return ret < 0 ? 1 : 0;
}
