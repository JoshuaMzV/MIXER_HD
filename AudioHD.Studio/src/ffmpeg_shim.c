#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/opt.h>
#include <d3d11.h>
#include <stdio.h>
#include <stdlib.h>

typedef struct StudioEncoder {
    AVBufferRef* hw_device_ctx;
    AVBufferRef* hw_frames_ctx;
    AVCodecContext* enc_ctx;
    AVFormatContext* fmt_ctx;
    AVStream* stream;
    AVFrame* frame;
    AVPacket* pkt;
    int fps;
} StudioEncoder;

static void write_err(char* buf, int len, const char* msg, int errnum) {
    if (!buf || len <= 0) return;
    if (errnum < 0) {
        char av_err[128] = {0};
        av_strerror(errnum, av_err, sizeof(av_err));
        snprintf(buf, len, "%s: %s (%d)", msg, av_err, errnum);
    } else {
        snprintf(buf, len, "%s", msg);
    }
}

static FILE* g_studio_log = NULL;

static void studio_av_log_cb(void* ptr, int level, const char* fmt, va_list vl) {
    if (level > av_log_get_level()) return;
    if (!g_studio_log) {
        const char* appdata = getenv("LOCALAPPDATA");
        char path[512];
        snprintf(path, sizeof(path), "%s\\AudioHD\\studio.log", appdata ? appdata : ".");
        g_studio_log = fopen(path, "a");
    }
    if (!g_studio_log) return;
    char line[1024];
    int print_prefix = 1;
    av_log_format_line2(ptr, level, fmt, vl, line, sizeof(line), &print_prefix);
    fprintf(g_studio_log, "[ffmpeg] %s", line);
    fflush(g_studio_log);
}

static void log_step(const char* step) {
    if (!g_studio_log) {
        const char* appdata = getenv("LOCALAPPDATA");
        char path[512];
        snprintf(path, sizeof(path), "%s\\AudioHD\\studio.log", appdata ? appdata : ".");
        g_studio_log = fopen(path, "a");
    }
    if (g_studio_log) {
        fprintf(g_studio_log, "STEP %s\n", step);
        fflush(g_studio_log);
    }
}

int studio_check_versions(char* err_buf, int err_len) {
    unsigned c_maj = avcodec_version() >> 16;
    unsigned u_maj = avutil_version() >> 16;
    if (c_maj != LIBAVCODEC_VERSION_MAJOR || u_maj != LIBAVUTIL_VERSION_MAJOR) {
        snprintf(err_buf, err_len, "FFmpeg version mismatch: DLL codec=%u util=%u vs headers codec=%d util=%d",
                 c_maj, u_maj, LIBAVCODEC_VERSION_MAJOR, LIBAVUTIL_VERSION_MAJOR);
        return -1;
    }
    return 0;
}

StudioEncoder* studio_enc_open(
    void* d3d11_device,
    const char* out_path,
    int width,
    int height,
    int fps,
    int bitrate_kbps,
    char* err_buf,
    int err_len
) {
    if (studio_check_versions(err_buf, err_len) < 0) return NULL;

    av_log_set_level(AV_LOG_DEBUG);
    av_log_set_callback(studio_av_log_cb);

    StudioEncoder* s = (StudioEncoder*)calloc(1, sizeof(StudioEncoder));
    if (!s) return NULL;
    s->fps = fps;

    s->hw_device_ctx = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
    if (!s->hw_device_ctx) {
        write_err(err_buf, err_len, "av_hwdevice_ctx_alloc failed", 0);
        free(s);
        return NULL;
    }

    AVHWDeviceContext* hw_dev = (AVHWDeviceContext*)s->hw_device_ctx->data;
    AVD3D11VADeviceContext* d3d_hw = (AVD3D11VADeviceContext*)hw_dev->hwctx;
    ID3D11Device* dev = (ID3D11Device*)d3d11_device;
    dev->lpVtbl->AddRef(dev);
    d3d_hw->device = dev;

    log_step("hwdevice_ctx_init");
    int ret = av_hwdevice_ctx_init(s->hw_device_ctx);
    if (ret < 0) {
        write_err(err_buf, err_len, "av_hwdevice_ctx_init failed", ret);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    s->hw_frames_ctx = av_hwframe_ctx_alloc(s->hw_device_ctx);
    if (!s->hw_frames_ctx) {
        write_err(err_buf, err_len, "av_hwframe_ctx_alloc failed", 0);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    AVHWFramesContext* frames_ctx = (AVHWFramesContext*)s->hw_frames_ctx->data;
    frames_ctx->format = AV_PIX_FMT_D3D11;
    frames_ctx->sw_format = AV_PIX_FMT_BGRA;
    frames_ctx->width = width;
    frames_ctx->height = height;
    frames_ctx->initial_pool_size = 8;

    AVD3D11VAFramesContext* d3d_frames = (AVD3D11VAFramesContext*)frames_ctx->hwctx;
    d3d_frames->BindFlags = D3D11_BIND_RENDER_TARGET;
    d3d_frames->MiscFlags = 0;
    d3d_frames->texture = NULL;

    log_step("hwframe_ctx_init");
    ret = av_hwframe_ctx_init(s->hw_frames_ctx);
    if (ret < 0) {
        write_err(err_buf, err_len, "av_hwframe_ctx_init failed", ret);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    const AVCodec* codec = avcodec_find_encoder_by_name("h264_nvenc");
    if (!codec) {
        write_err(err_buf, err_len, "h264_nvenc not found", 0);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    s->enc_ctx = avcodec_alloc_context3(codec);
    s->enc_ctx->width = width;
    s->enc_ctx->height = height;
    s->enc_ctx->time_base = (AVRational){1, fps};
    s->enc_ctx->framerate = (AVRational){fps, 1};
    s->enc_ctx->pix_fmt = AV_PIX_FMT_D3D11;
    s->enc_ctx->bit_rate = (int64_t)bitrate_kbps * 1000;
    s->enc_ctx->rc_max_rate = (int64_t)bitrate_kbps * 1000;
    s->enc_ctx->rc_buffer_size = (int64_t)bitrate_kbps * 1000;
    s->enc_ctx->gop_size = fps * 2;
    s->enc_ctx->max_b_frames = 0;
    s->enc_ctx->colorspace = AVCOL_SPC_BT709;
    s->enc_ctx->color_range = AVCOL_RANGE_MPEG;
    s->enc_ctx->hw_frames_ctx = av_buffer_ref(s->hw_frames_ctx);

    av_opt_set(s->enc_ctx->priv_data, "preset", "p4", 0);
    av_opt_set(s->enc_ctx->priv_data, "rc", "cbr", 0);

    ret = avformat_alloc_output_context2(&s->fmt_ctx, NULL, "mp4", out_path);
    if (ret < 0 || !s->fmt_ctx) {
        write_err(err_buf, err_len, "avformat_alloc_output_context2 failed", ret);
        avcodec_free_context(&s->enc_ctx);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    if (s->fmt_ctx->oformat->flags & AVFMT_GLOBALHEADER) {
        s->enc_ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
    }

    log_step("avcodec_open2");
    ret = avcodec_open2(s->enc_ctx, codec, NULL);
    if (ret < 0) {
        write_err(err_buf, err_len, "avcodec_open2 failed", ret);
        avformat_free_context(s->fmt_ctx);
        avcodec_free_context(&s->enc_ctx);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    s->stream = avformat_new_stream(s->fmt_ctx, NULL);
    s->stream->time_base = s->enc_ctx->time_base;
    avcodec_parameters_from_context(s->stream->codecpar, s->enc_ctx);

    ret = avio_open(&s->fmt_ctx->pb, out_path, AVIO_FLAG_WRITE);
    if (ret < 0) {
        write_err(err_buf, err_len, "avio_open failed", ret);
        avformat_free_context(s->fmt_ctx);
        avcodec_free_context(&s->enc_ctx);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    AVDictionary* opts = NULL;
    av_dict_set(&opts, "movflags", "frag_keyframe+empty_moov+default_base_moof", 0);
    log_step("avformat_write_header");
    ret = avformat_write_header(s->fmt_ctx, &opts);
    av_dict_free(&opts);
    if (ret < 0) {
        write_err(err_buf, err_len, "avformat_write_header failed", ret);
        avio_closep(&s->fmt_ctx->pb);
        avformat_free_context(s->fmt_ctx);
        avcodec_free_context(&s->enc_ctx);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    s->frame = av_frame_alloc();
    s->pkt = av_packet_alloc();
    return s;
}

int studio_enc_get_frame(StudioEncoder* s, void** out_tex, unsigned int* out_idx) {
    av_frame_unref(s->frame);
    int ret = av_hwframe_get_buffer(s->hw_frames_ctx, s->frame, 0);
    if (ret < 0) return ret;
    *out_tex = (void*)s->frame->data[0];
    *out_idx = (unsigned int)(intptr_t)s->frame->data[1];
    return 0;
}

int studio_enc_send_frame(StudioEncoder* s, int64_t pts) {
    s->frame->pts = pts;
    int ret = avcodec_send_frame(s->enc_ctx, s->frame);
    if (ret < 0) return ret;
    while (1) {
        ret = avcodec_receive_packet(s->enc_ctx, s->pkt);
        if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) break;
        if (ret < 0) return ret;
        av_packet_rescale_ts(s->pkt, s->enc_ctx->time_base, s->stream->time_base);
        s->pkt->stream_index = s->stream->index;
        ret = av_interleaved_write_frame(s->fmt_ctx, s->pkt);
        av_packet_unref(s->pkt);
        if (ret < 0) return ret;
    }
    return 0;
}

void studio_enc_close(StudioEncoder* s) {
    if (!s) return;
    avcodec_send_frame(s->enc_ctx, NULL);
    while (1) {
        int ret = avcodec_receive_packet(s->enc_ctx, s->pkt);
        if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF || ret < 0) break;
        av_packet_rescale_ts(s->pkt, s->enc_ctx->time_base, s->stream->time_base);
        s->pkt->stream_index = s->stream->index;
        av_interleaved_write_frame(s->fmt_ctx, s->pkt);
        av_packet_unref(s->pkt);
    }
    av_write_trailer(s->fmt_ctx);
    avio_closep(&s->fmt_ctx->pb);
    avformat_free_context(s->fmt_ctx);
    av_packet_free(&s->pkt);
    av_frame_free(&s->frame);
    avcodec_free_context(&s->enc_ctx);
    av_buffer_unref(&s->hw_frames_ctx);
    av_buffer_unref(&s->hw_device_ctx);
    free(s);
}
