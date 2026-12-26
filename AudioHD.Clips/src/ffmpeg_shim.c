#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/opt.h>
#include <libavutil/time.h>
#include <d3d11.h>
#include <stdio.h>
#include <stdlib.h>

typedef void (*StudioPacketCb)(
    void* user,
    int is_video,
    int is_keyframe,
    int64_t pts_us,
    int64_t dts_us,
    const uint8_t* data,
    int size
);

typedef struct StudioEncoder {
    AVBufferRef* hw_device_ctx;
    AVBufferRef* hw_frames_ctx;
    AVCodecContext* enc_ctx;
    AVCodecContext* aenc_ctx;
    AVFormatContext* fmt_ctx;
    AVStream* stream;
    AVStream* astream;
    AVFrame* frame;
    AVFrame* aframe;
    AVPacket* pkt;
    int64_t audio_pts;
    // Pistas sueltas además de la mezcla (sonido del PC y voz). Solo las usa Clips.
    AVCodecContext* xenc[2];
    int64_t xpts[2];
    int fps;
    StudioPacketCb pkt_cb;
    void* pkt_user;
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

// Claves de transmisión: nunca deben llegar al registro.
static char g_secrets[8][256];

void studio_set_secret(int slot, const char* text) {
    if (slot >= 0 && slot < 8) snprintf(g_secrets[slot], sizeof(g_secrets[slot]), "%s", text ? text : "");
}

static void hide_secrets(char* line) {
    for (int i = 0; i < 8; ++i) {
        size_t n = strlen(g_secrets[i]);
        if (n < 4) continue;
        for (char* at = strstr(line, g_secrets[i]); at; at = strstr(at + n, g_secrets[i])) memset(at, '*', n);
    }
}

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
    hide_secrets(line);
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

    av_log_set_level(AV_LOG_WARNING);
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

    av_opt_set(s->enc_ctx->priv_data, "preset", "p1", 0);
    av_opt_set(s->enc_ctx->priv_data, "tune", "ll", 0);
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

    // Pista de audio AAC 48 kHz estéreo (160 kbps)
    const AVCodec* acodec = avcodec_find_encoder_by_name("aac");
    if (acodec) {
        s->aenc_ctx = avcodec_alloc_context3(acodec);
        s->aenc_ctx->sample_rate = 48000;
        av_channel_layout_default(&s->aenc_ctx->ch_layout, 2);
        s->aenc_ctx->sample_fmt = AV_SAMPLE_FMT_FLTP;
        s->aenc_ctx->bit_rate = 160000;
        s->aenc_ctx->time_base = (AVRational){1, 48000};
        if (s->fmt_ctx->oformat->flags & AVFMT_GLOBALHEADER) {
            s->aenc_ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        }
        if (avcodec_open2(s->aenc_ctx, acodec, NULL) >= 0) {
            s->astream = avformat_new_stream(s->fmt_ctx, NULL);
            s->astream->time_base = s->aenc_ctx->time_base;
            avcodec_parameters_from_context(s->astream->codecpar, s->aenc_ctx);
            s->aframe = av_frame_alloc();
            s->aframe->nb_samples = s->aenc_ctx->frame_size > 0 ? s->aenc_ctx->frame_size : 1024;
            s->aframe->format = s->aenc_ctx->sample_fmt;
            av_channel_layout_copy(&s->aframe->ch_layout, &s->aenc_ctx->ch_layout);
            s->aframe->sample_rate = 48000;
            av_frame_get_buffer(s->aframe, 0);
        } else {
            avcodec_free_context(&s->aenc_ctx);
        }
    }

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
    av_dict_set(&opts, "movflags", "hybrid_fragmented+frag_keyframe", 0);
    // Fragmentado mientras graba, por si se corta la luz; al cerrar queda como MP4 normal, que Discord acepta.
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
        if (s->pkt_cb) {
            int64_t pts_us = av_rescale_q(s->pkt->pts, s->enc_ctx->time_base, (AVRational){1, 1000000});
            int64_t dts_us = s->pkt->dts != AV_NOPTS_VALUE
                ? av_rescale_q(s->pkt->dts, s->enc_ctx->time_base, (AVRational){1, 1000000})
                : pts_us;
            int is_key = (s->pkt->flags & AV_PKT_FLAG_KEY) ? 1 : 0;
            s->pkt_cb(s->pkt_user, 1, is_key, pts_us, dts_us, s->pkt->data, s->pkt->size);
            av_packet_unref(s->pkt);
        } else {
            av_packet_rescale_ts(s->pkt, s->enc_ctx->time_base, s->stream->time_base);
            s->pkt->stream_index = s->stream->index;
            ret = av_interleaved_write_frame(s->fmt_ctx, s->pkt);
            av_packet_unref(s->pkt);
            if (ret < 0) return ret;
        }
    }
    return 0;
}

// kind: 0 para la mezcla, 2 y 3 para las pistas sueltas (1 es el video en el aviso de paquetes).
static int send_audio(StudioEncoder* s, AVCodecContext* enc, int64_t* pts, int kind, const float* interleaved, int nb_samples) {
    if (!s || !enc || !s->aframe) return 0;
    if (av_frame_make_writable(s->aframe) < 0) return -1;
    int n = nb_samples < s->aframe->nb_samples ? nb_samples : s->aframe->nb_samples;
    float* l = (float*)s->aframe->data[0];
    float* r = (float*)s->aframe->data[1];
    for (int i = 0; i < s->aframe->nb_samples; ++i) {
        if (i < n && interleaved) {
            l[i] = interleaved[i * 2];
            r[i] = interleaved[i * 2 + 1];
        } else {
            l[i] = 0.0f;
            r[i] = 0.0f;
        }
    }
    s->aframe->pts = *pts;
    *pts += s->aframe->nb_samples;
    int ret = avcodec_send_frame(enc, s->aframe);
    if (ret < 0) return ret;
    while (1) {
        ret = avcodec_receive_packet(enc, s->pkt);
        if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF) break;
        if (ret < 0) return ret;
        if (s->pkt_cb) {
            int64_t pts_us = av_rescale_q(s->pkt->pts, enc->time_base, (AVRational){1, 1000000});
            int64_t dts_us = s->pkt->dts != AV_NOPTS_VALUE
                ? av_rescale_q(s->pkt->dts, enc->time_base, (AVRational){1, 1000000})
                : pts_us;
            s->pkt_cb(s->pkt_user, kind, 1, pts_us, dts_us, s->pkt->data, s->pkt->size);
            av_packet_unref(s->pkt);
        } else {
            av_packet_rescale_ts(s->pkt, enc->time_base, s->astream->time_base);
            s->pkt->stream_index = s->astream->index;
            ret = av_interleaved_write_frame(s->fmt_ctx, s->pkt);
            av_packet_unref(s->pkt);
            if (ret < 0) return ret;
        }
    }
    return 0;
}

int studio_enc_send_audio_f32(StudioEncoder* s, const float* interleaved, int nb_samples) {
    return s ? send_audio(s, s->aenc_ctx, &s->audio_pts, 0, interleaved, nb_samples) : 0;
}

int studio_enc_send_track_f32(StudioEncoder* s, int track, const float* interleaved, int nb_samples) {
    return s && track >= 0 && track < 2 ? send_audio(s, s->xenc[track], &s->xpts[track], 2 + track, interleaved, nb_samples) : 0;
}

// Añade las dos pistas sueltas. Si falla, el clip sale solo con la mezcla.
int studio_enc_add_tracks(StudioEncoder* s, int kbps) {
    const AVCodec* codec = avcodec_find_encoder_by_name("aac");
    if (!s || !s->aenc_ctx || !codec) return -1;
    for (int i = 0; i < 2; ++i) {
        AVCodecContext* c = avcodec_alloc_context3(codec);
        c->sample_rate = 48000;
        av_channel_layout_default(&c->ch_layout, 2);
        c->sample_fmt = AV_SAMPLE_FMT_FLTP;
        c->bit_rate = (int64_t)kbps * 1000;
        c->time_base = (AVRational){1, 48000};
        c->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        if (avcodec_open2(c, codec, NULL) < 0) {
            avcodec_free_context(&c);
            avcodec_free_context(&s->xenc[0]);
            return -1;
        }
        s->xenc[i] = c;
    }
    return 0;
}

// gop_seconds: distancia entre cuadros clave. Clips usa 1 s para recortar limpio; las plataformas piden 2 s.
StudioEncoder* studio_enc_open_mem_ex(
    const char* preset,
    const char* tune,
    int gop_seconds,
    void* d3d11_device,
    int width,
    int height,
    int fps,
    int bitrate_kbps,
    int audio_bitrate_kbps,
    StudioPacketCb cb,
    void* user,
    char* err_buf,
    int err_len
) {
    if (studio_check_versions(err_buf, err_len) < 0) return NULL;
    av_log_set_level(AV_LOG_ERROR);
    av_log_set_callback(studio_av_log_cb);

    StudioEncoder* s = (StudioEncoder*)calloc(1, sizeof(StudioEncoder));
    if (!s) return NULL;
    s->fps = fps;
    s->pkt_cb = cb;
    s->pkt_user = user;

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

    int ret = av_hwdevice_ctx_init(s->hw_device_ctx);
    if (ret < 0) {
        write_err(err_buf, err_len, "av_hwdevice_ctx_init failed", ret);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    s->hw_frames_ctx = av_hwframe_ctx_alloc(s->hw_device_ctx);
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
    s->enc_ctx->gop_size = fps * gop_seconds;
    s->enc_ctx->max_b_frames = 0;
    s->enc_ctx->colorspace = AVCOL_SPC_BT709;
    s->enc_ctx->color_range = AVCOL_RANGE_MPEG;
    s->enc_ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
    s->enc_ctx->hw_frames_ctx = av_buffer_ref(s->hw_frames_ctx);
    av_opt_set(s->enc_ctx->priv_data, "preset", preset, 0);
    av_opt_set(s->enc_ctx->priv_data, "tune", tune, 0);
    av_opt_set(s->enc_ctx->priv_data, "rc", "cbr", 0);

    ret = avcodec_open2(s->enc_ctx, codec, NULL);
    if (ret < 0) {
        write_err(err_buf, err_len, "avcodec_open2 failed", ret);
        avcodec_free_context(&s->enc_ctx);
        av_buffer_unref(&s->hw_frames_ctx);
        av_buffer_unref(&s->hw_device_ctx);
        free(s);
        return NULL;
    }

    const AVCodec* acodec = avcodec_find_encoder_by_name("aac");
    if (acodec) {
        s->aenc_ctx = avcodec_alloc_context3(acodec);
        s->aenc_ctx->sample_rate = 48000;
        av_channel_layout_default(&s->aenc_ctx->ch_layout, 2);
        s->aenc_ctx->sample_fmt = AV_SAMPLE_FMT_FLTP;
        s->aenc_ctx->bit_rate = (int64_t)(audio_bitrate_kbps > 0 ? audio_bitrate_kbps : 160) * 1000;
        s->aenc_ctx->time_base = (AVRational){1, 48000};
        s->aenc_ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        if (avcodec_open2(s->aenc_ctx, acodec, NULL) >= 0) {
            s->aframe = av_frame_alloc();
            s->aframe->nb_samples = s->aenc_ctx->frame_size > 0 ? s->aenc_ctx->frame_size : 1024;
            s->aframe->format = s->aenc_ctx->sample_fmt;
            av_channel_layout_copy(&s->aframe->ch_layout, &s->aenc_ctx->ch_layout);
            s->aframe->sample_rate = 48000;
            av_frame_get_buffer(s->aframe, 0);
        } else {
            avcodec_free_context(&s->aenc_ctx);
        }
    }

    s->frame = av_frame_alloc();
    s->pkt = av_packet_alloc();
    return s;
}

StudioEncoder* studio_enc_open_mem(
    void* d3d11_device, int width, int height, int fps, int bitrate_kbps, int audio_bitrate_kbps,
    StudioPacketCb cb, void* user, char* err_buf, int err_len
) {
    return studio_enc_open_mem_ex("p1", "ll", 1, d3d11_device, width, height, fps, bitrate_kbps, audio_bitrate_kbps, cb, user, err_buf, err_len);
}

typedef struct StudioMuxer {
    AVFormatContext* fmt_ctx;
    AVStream* vstream;
    AVStream* astream;
    AVStream* xstream[2];
    AVPacket* pkt;
} StudioMuxer;

void* studio_mux_open(StudioEncoder* enc, const char* out_path, char* err_buf, int err_len) {
    if (!enc || !out_path) return NULL;
    StudioMuxer* m = (StudioMuxer*)calloc(1, sizeof(StudioMuxer));
    if (!m) return NULL;
    int ret = avformat_alloc_output_context2(&m->fmt_ctx, NULL, "mp4", out_path);
    if (ret < 0 || !m->fmt_ctx) {
        write_err(err_buf, err_len, "mux alloc failed", ret);
        free(m);
        return NULL;
    }
    m->vstream = avformat_new_stream(m->fmt_ctx, NULL);
    avcodec_parameters_from_context(m->vstream->codecpar, enc->enc_ctx);
    m->vstream->time_base = (AVRational){1, 90000};
    if (enc->aenc_ctx) {
        m->astream = avformat_new_stream(m->fmt_ctx, NULL);
        avcodec_parameters_from_context(m->astream->codecpar, enc->aenc_ctx);
        m->astream->time_base = (AVRational){1, 1000000};
    }
    if (enc->xenc[0] && enc->xenc[1]) {
        // Los reproductores usan la pista marcada por defecto: la mezcla.
        static const char* names[2] = {"Sonido del PC", "Tu voz"};
        m->vstream->disposition = m->astream->disposition = AV_DISPOSITION_DEFAULT;
        av_dict_set(&m->astream->metadata, "handler_name", "Mezcla", 0);
        for (int i = 0; i < 2; ++i) {
            m->xstream[i] = avformat_new_stream(m->fmt_ctx, NULL);
            avcodec_parameters_from_context(m->xstream[i]->codecpar, enc->xenc[i]);
            m->xstream[i]->time_base = (AVRational){1, 1000000};
            av_dict_set(&m->xstream[i]->metadata, "handler_name", names[i], 0);
        }
    }
    ret = avio_open(&m->fmt_ctx->pb, out_path, AVIO_FLAG_WRITE);
    if (ret < 0) {
        write_err(err_buf, err_len, "mux avio_open failed", ret);
        avformat_free_context(m->fmt_ctx);
        free(m);
        return NULL;
    }
    AVDictionary* opts = NULL;
    // MP4 normal con el índice al principio: Discord y otros reproductores rechazan el fragmentado.
    av_dict_set(&opts, "movflags", "+faststart", 0);
    ret = avformat_write_header(m->fmt_ctx, &opts);
    av_dict_free(&opts);
    if (ret < 0) {
        write_err(err_buf, err_len, "mux write_header failed", ret);
        avio_closep(&m->fmt_ctx->pb);
        avformat_free_context(m->fmt_ctx);
        free(m);
        return NULL;
    }
    m->pkt = av_packet_alloc();
    return m;
}

int studio_mux_write_packet(
    void* mux,
    int is_video,
    int is_keyframe,
    int64_t pts_us,
    int64_t dts_us,
    const uint8_t* data,
    int size
) {
    StudioMuxer* m = (StudioMuxer*)mux;
    if (!m || !data || size <= 0) return 0;
    AVStream* st = is_video >= 2 ? m->xstream[(is_video - 2) & 1] : is_video ? m->vstream : m->astream;
    if (!st) return 0;
    av_packet_unref(m->pkt);
    int ret = av_new_packet(m->pkt, size);
    if (ret < 0) return ret;
    memcpy(m->pkt->data, data, size);
    m->pkt->stream_index = st->index;
    m->pkt->pts = pts_us;
    m->pkt->dts = dts_us <= pts_us ? dts_us : pts_us;
    if (is_keyframe) m->pkt->flags |= AV_PKT_FLAG_KEY;
    av_packet_rescale_ts(m->pkt, (AVRational){1, 1000000}, st->time_base);
    return av_interleaved_write_frame(m->fmt_ctx, m->pkt);
}

void studio_mux_close(void* mux) {
    StudioMuxer* m = (StudioMuxer*)mux;
    if (!m) return;
    av_write_trailer(m->fmt_ctx);
    avio_closep(&m->fmt_ctx->pb);
    avformat_free_context(m->fmt_ctx);
    av_packet_free(&m->pkt);
    free(m);
}

void studio_enc_close(StudioEncoder* s) {
    if (!s) return;
    if (s->fmt_ctx) {
        if (s->aenc_ctx) {
            avcodec_send_frame(s->aenc_ctx, NULL);
            while (1) {
                int ret = avcodec_receive_packet(s->aenc_ctx, s->pkt);
                if (ret == AVERROR(EAGAIN) || ret == AVERROR_EOF || ret < 0) break;
                av_packet_rescale_ts(s->pkt, s->aenc_ctx->time_base, s->astream->time_base);
                s->pkt->stream_index = s->astream->index;
                av_interleaved_write_frame(s->fmt_ctx, s->pkt);
                av_packet_unref(s->pkt);
            }
        }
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
    }
    av_packet_free(&s->pkt);
    if (s->aframe) av_frame_free(&s->aframe);
    if (s->aenc_ctx) avcodec_free_context(&s->aenc_ctx);
    for (int i = 0; i < 2; ++i) avcodec_free_context(&s->xenc[i]);
    av_frame_free(&s->frame);
    avcodec_free_context(&s->enc_ctx);
    av_buffer_unref(&s->hw_frames_ctx);
    av_buffer_unref(&s->hw_device_ctx);
    free(s);
}

// ---------- Transmisión en vivo (RTMP/RTMPS) ----------

// Copia de los parámetros del codificador, para reconectar sin tocarlo mientras trabaja.
typedef struct StudioParams {
    AVCodecParameters* v;
    AVCodecParameters* a;
} StudioParams;

void studio_params_free(StudioParams* p) {
    if (!p) return;
    avcodec_parameters_free(&p->v);
    avcodec_parameters_free(&p->a);
    free(p);
}

StudioParams* studio_params_from(StudioEncoder* enc) {
    StudioParams* p = (StudioParams*)calloc(1, sizeof(StudioParams));
    if (!p) return NULL;
    p->v = avcodec_parameters_alloc();
    if (!p->v || avcodec_parameters_from_context(p->v, enc->enc_ctx) < 0) {
        studio_params_free(p);
        return NULL;
    }
    if (enc->aenc_ctx) {
        p->a = avcodec_parameters_alloc();
        if (!p->a || avcodec_parameters_from_context(p->a, enc->aenc_ctx) < 0) {
            studio_params_free(p);
            return NULL;
        }
    }
    return p;
}

typedef struct StudioLive {
    AVFormatContext* fmt_ctx;
    AVStream* vstream;
    AVStream* astream;
    AVPacket* pkt;
    volatile long stop;
    volatile int64_t deadline_us;
} StudioLive;

// FFmpeg la consulta mientras espera a la red: sin esto un servidor mudo bloquearía el cierre.
static int live_interrupted(void* user) {
    StudioLive* l = (StudioLive*)user;
    return l->stop || av_gettime_relative() > l->deadline_us;
}

StudioLive* studio_live_new(void) {
    StudioLive* l = (StudioLive*)calloc(1, sizeof(StudioLive));
    if (l) l->pkt = av_packet_alloc();
    return l;
}

void studio_live_stop(StudioLive* l) { l->stop = 1; }

void studio_live_disconnect(StudioLive* l, int say_goodbye) {
    if (!l->fmt_ctx) return;
    l->deadline_us = av_gettime_relative() + 1500000;
    if (say_goodbye) {
        l->stop = 0;
        av_write_trailer(l->fmt_ctx);
    }
    avio_closep(&l->fmt_ctx->pb);
    avformat_free_context(l->fmt_ctx);
    l->fmt_ctx = NULL;
    l->vstream = l->astream = NULL;
}

int studio_live_connect(StudioLive* l, const StudioParams* p, const char* server, const char* app, const char* key, char* err_buf, int err_len) {
    int ret = avformat_alloc_output_context2(&l->fmt_ctx, NULL, "flv", NULL);
    if (ret < 0) {
        write_err(err_buf, err_len, "flv", ret);
        return ret;
    }
    l->deadline_us = av_gettime_relative() + 10000000;
    AVIOInterruptCB cb = {live_interrupted, l};
    l->fmt_ctx->interrupt_callback = cb;
    l->fmt_ctx->flags |= AVFMT_FLAG_FLUSH_PACKETS;
    l->vstream = avformat_new_stream(l->fmt_ctx, NULL);
    avcodec_parameters_copy(l->vstream->codecpar, p->v);
    l->vstream->codecpar->codec_tag = 0;
    l->vstream->time_base = (AVRational){1, 1000};
    if (p->a) {
        l->astream = avformat_new_stream(l->fmt_ctx, NULL);
        avcodec_parameters_copy(l->astream->codecpar, p->a);
        l->astream->codecpar->codec_tag = 0;
        l->astream->time_base = (AVRational){1, 1000};
    }
    // La clave va aparte de la dirección: así no aparece en los mensajes que incluyen la URL.
    AVDictionary* net = NULL;
    av_dict_set(&net, "rtmp_app", app, 0);
    av_dict_set(&net, "rtmp_playpath", key, 0);
    av_dict_set(&net, "rtmp_live", "live", 0);
    ret = avio_open2(&l->fmt_ctx->pb, server, AVIO_FLAG_WRITE, &cb, &net);
    av_dict_free(&net);
    if (ret >= 0) {
        AVDictionary* opts = NULL;
        av_dict_set(&opts, "flvflags", "no_duration_filesize", 0);
        ret = avformat_write_header(l->fmt_ctx, &opts);
        av_dict_free(&opts);
    }
    if (ret < 0) {
        write_err(err_buf, err_len, "rtmp", ret);
        studio_live_disconnect(l, 0);
    }
    return ret;
}

int studio_live_write(StudioLive* l, int is_video, int is_keyframe, int64_t pts_us, int64_t dts_us, const uint8_t* data, int size) {
    AVStream* st = is_video ? l->vstream : l->astream;
    if (!st || size <= 0) return 0;
    int ret = av_new_packet(l->pkt, size);
    if (ret < 0) return ret;
    memcpy(l->pkt->data, data, size);
    l->pkt->stream_index = st->index;
    l->pkt->pts = pts_us;
    l->pkt->dts = dts_us <= pts_us ? dts_us : pts_us;
    if (is_keyframe) l->pkt->flags |= AV_PKT_FLAG_KEY;
    av_packet_rescale_ts(l->pkt, (AVRational){1, 1000000}, st->time_base);
    l->deadline_us = av_gettime_relative() + 10000000;
    return av_interleaved_write_frame(l->fmt_ctx, l->pkt);
}

void studio_live_free(StudioLive* l) {
    if (!l) return;
    studio_live_disconnect(l, 0);
    av_packet_free(&l->pkt);
    free(l);
}
