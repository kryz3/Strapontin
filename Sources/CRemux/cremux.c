#include "cremux.h"

#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavutil/audio_fifo.h>
#include <libavutil/opt.h>
#include <libavutil/channel_layout.h>
#include <libswresample/swresample.h>
#include <libswscale/swscale.h>
#include <stdio.h>
#include <string.h>

static void say(char *err, int errlen, const char *fmt, const char *detail) {
    if (!err || errlen <= 0) return;
    snprintf(err, errlen, fmt, detail ? detail : "");
}

static int interrupted(void *opaque) {
    volatile int *cancel = (volatile int *)opaque;
    return cancel && *cancel;
}

static int open_input(AVFormatContext **ic, const char *url, const char *headers, const char *ua, int live,
                      volatile int *cancel, char *err, int errlen) {
    *ic = avformat_alloc_context();
    if (!*ic) return AVERROR(ENOMEM);
    (*ic)->interrupt_callback.callback = interrupted;
    (*ic)->interrupt_callback.opaque = (void *)cancel;
    AVDictionary *opt = NULL;
    if (headers && *headers) av_dict_set(&opt, "headers", headers, 0);
    if (ua && *ua) av_dict_set(&opt, "user_agent", ua, 0);
    av_dict_set(&opt, "rw_timeout", "15000000", 0);  // 15 s sans données : échec, plutôt qu'une attente sans fin
    if (strncmp(url, "http", 4) == 0) {
        // coupure du fournisseur (ou longue pause de la télé) : on reprend où on en était
        av_dict_set(&opt, "reconnect", "1", 0);
        av_dict_set(&opt, "reconnect_on_network_error", "1", 0);
        av_dict_set(&opt, "reconnect_delay_max", "4", 0);
    }
    if (live) {
        av_dict_set(&opt, "reconnect_streamed", "1", 0);
        av_dict_set(&opt, "reconnect_on_network_error", "1", 0);
        av_dict_set(&opt, "reconnect_delay_max", "4", 0);
    }
    int r = avformat_open_input(ic, url, NULL, &opt);
    av_dict_free(&opt);
    if (r < 0) {
        char e[128]; av_strerror(r, e, sizeof e);
        say(err, errlen, "ouverture impossible (%s)", e);
        return r;
    }
    (*ic)->probesize = 5 * 1024 * 1024;
    r = avformat_find_stream_info(*ic, NULL);
    if (r < 0) {
        say(err, errlen, "%s", "contenu illisible (aucune piste reconnue)");
        avformat_close_input(ic);
        return r;
    }
    return 0;
}

static int pick_audio(AVFormatContext *ic, int wanted) {
    if (wanted >= 0 && wanted < (int)ic->nb_streams && ic->streams[wanted]->codecpar->codec_type == AVMEDIA_TYPE_AUDIO)
        return wanted;
    return av_find_best_stream(ic, AVMEDIA_TYPE_AUDIO, -1, -1, NULL, 0);
}

int cr_probe(const char *url, const char *headers, const char *ua, int audio_index, cr_info *out,
             volatile int *cancel, char *err, int errlen) {
    memset(out, 0, sizeof *out);
    out->audio_index = -1;
    AVFormatContext *ic = NULL;
    int r = open_input(&ic, url, headers, ua, 0, cancel, err, errlen);
    if (r < 0) return r;
    snprintf(out->container, sizeof out->container, "%s", ic->iformat->name);
    int v = av_find_best_stream(ic, AVMEDIA_TYPE_VIDEO, -1, -1, NULL, 0);
    if (v >= 0) {
        AVCodecParameters *p = ic->streams[v]->codecpar;
        snprintf(out->video, sizeof out->video, "%s", avcodec_get_name(p->codec_id));
        out->width = p->width; out->height = p->height;
    }
    int a = pick_audio(ic, audio_index);
    if (a >= 0) {
        AVCodecParameters *p = ic->streams[a]->codecpar;
        snprintf(out->audio, sizeof out->audio, "%s", avcodec_get_name(p->codec_id));
        out->audio_index = a;
        out->audio_channels = p->ch_layout.nb_channels;
    }
    out->duration = ic->duration > 0 ? (double)ic->duration / AV_TIME_BASE : 0;
    avformat_close_input(&ic);
    return 0;
}

typedef struct {
    cr_write_cb cb;
    void *opaque;
    int failed;
} sink_t;

static int write_packet(void *opaque, const uint8_t *buf, int len) {
    sink_t *s = (sink_t *)opaque;
    if (s->failed) return AVERROR_EXIT;
    if (s->cb(s->opaque, buf, len) < 0) { s->failed = 1; return AVERROR_EXIT; }
    return len;
}

typedef struct {
    AVCodecContext *dec, *enc;
    SwrContext *swr;
    AVAudioFifo *fifo;
    AVFrame *frame;
    int64_t next_pts;     // en échantillons (base 1/sample_rate)
    int have_pts;
} audio_tr;

static void audio_free(audio_tr *t) {
    avcodec_free_context(&t->dec);
    avcodec_free_context(&t->enc);
    swr_free(&t->swr);
    if (t->fifo) av_audio_fifo_free(t->fifo);
    av_frame_free(&t->frame);
}

static int audio_setup(audio_tr *t, AVStream *in, int mode, AVStream *out, char *err, int errlen) {
    const AVCodec *dc = avcodec_find_decoder(in->codecpar->codec_id);
    const AVCodec *ec = avcodec_find_encoder(mode == CR_AUDIO_AAC ? AV_CODEC_ID_AAC : AV_CODEC_ID_AC3);
    if (!dc || !ec) { say(err, errlen, "%s", "convertisseur de son indisponible"); return -1; }
    t->dec = avcodec_alloc_context3(dc);
    avcodec_parameters_to_context(t->dec, in->codecpar);
    t->dec->pkt_timebase = in->time_base;
    if (avcodec_open2(t->dec, dc, NULL) < 0) { say(err, errlen, "%s", "son illisible"); return -1; }
    t->enc = avcodec_alloc_context3(ec);
    int ch = t->dec->ch_layout.nb_channels;
    if (ch <= 0) ch = 2;
    if (ch > 6) ch = 6;   // 7.1 → 5.1 (l'AC3 s'arrête à 5.1)
    if (mode == CR_AUDIO_AAC && ch > 2) ch = 2;
    av_channel_layout_default(&t->enc->ch_layout, ch);
    t->enc->sample_rate = 48000;
    t->enc->sample_fmt = AV_SAMPLE_FMT_FLTP;
    t->enc->bit_rate = mode == CR_AUDIO_AAC ? 192000 : (ch > 2 ? 640000 : 256000);
    t->enc->time_base = (AVRational){1, t->enc->sample_rate};
    if (avcodec_open2(t->enc, ec, NULL) < 0) { say(err, errlen, "%s", "convertisseur de son refusé"); return -1; }
    if (swr_alloc_set_opts2(&t->swr, &t->enc->ch_layout, t->enc->sample_fmt, t->enc->sample_rate,
                            &t->dec->ch_layout, t->dec->sample_fmt, t->dec->sample_rate, 0, NULL) < 0
        || swr_init(t->swr) < 0) {
        say(err, errlen, "%s", "rééchantillonnage impossible");
        return -1;
    }
    t->fifo = av_audio_fifo_alloc(t->enc->sample_fmt, ch, t->enc->frame_size * 4);
    t->frame = av_frame_alloc();
    avcodec_parameters_from_context(out->codecpar, t->enc);
    out->time_base = t->enc->time_base;
    return 0;
}

// Encode ce que contient la file (par trames complètes, ou tout si `flush`) et l'écrit.
static int audio_drain(audio_tr *t, AVFormatContext *oc, AVStream *out, int flush) {
    int fs = t->enc->frame_size;
    while (av_audio_fifo_size(t->fifo) >= fs || (flush && av_audio_fifo_size(t->fifo) > 0)) {
        int n = FFMIN(fs, av_audio_fifo_size(t->fifo));
        AVFrame *f = av_frame_alloc();
        f->nb_samples = n;
        av_channel_layout_copy(&f->ch_layout, &t->enc->ch_layout);
        f->format = t->enc->sample_fmt;
        f->sample_rate = t->enc->sample_rate;
        if (av_frame_get_buffer(f, 0) < 0) { av_frame_free(&f); return -1; }
        av_audio_fifo_read(t->fifo, (void **)f->data, n);
        f->pts = t->next_pts;
        t->next_pts += n;
        int r = avcodec_send_frame(t->enc, f);
        av_frame_free(&f);
        if (r < 0) return r;
        AVPacket *p = av_packet_alloc();
        while (avcodec_receive_packet(t->enc, p) == 0) {
            p->stream_index = out->index;
            av_packet_rescale_ts(p, t->enc->time_base, out->time_base);
            r = av_interleaved_write_frame(oc, p);
            if (r < 0) { av_packet_free(&p); return r; }
        }
        av_packet_free(&p);
    }
    if (flush) {
        avcodec_send_frame(t->enc, NULL);
        AVPacket *p = av_packet_alloc();
        while (avcodec_receive_packet(t->enc, p) == 0) {
            p->stream_index = out->index;
            av_packet_rescale_ts(p, t->enc->time_base, out->time_base);
            av_interleaved_write_frame(oc, p);
        }
        av_packet_free(&p);
    }
    return 0;
}

// Décode un paquet de son, le convertit et l'ajoute à la file. `shift` : décalage appliqué au temps (base AV_TIME_BASE).
static int audio_feed(audio_tr *t, AVPacket *pkt, AVStream *in, int64_t shift) {
    int r = avcodec_send_packet(t->dec, pkt);
    if (r < 0 && r != AVERROR(EAGAIN)) return 0;   // paquet abîmé : on passe
    while ((r = avcodec_receive_frame(t->dec, t->frame)) == 0) {
        if (!t->have_pts && t->frame->pts != AV_NOPTS_VALUE) {
            int64_t us = av_rescale_q(t->frame->pts, in->time_base, AV_TIME_BASE_Q) - shift;
            t->next_pts = av_rescale_q(us, AV_TIME_BASE_Q, t->enc->time_base);
            t->have_pts = 1;
        }
        int out_n = swr_get_out_samples(t->swr, t->frame->nb_samples);
        uint8_t **buf = NULL;
        if (av_samples_alloc_array_and_samples(&buf, NULL, t->enc->ch_layout.nb_channels, out_n, t->enc->sample_fmt, 0) < 0) return -1;
        int got = swr_convert(t->swr, buf, out_n, (const uint8_t **)t->frame->extended_data, t->frame->nb_samples);
        if (got > 0) av_audio_fifo_write(t->fifo, (void **)buf, got);
        av_freep(&buf[0]);
        av_freep(&buf);
        av_frame_unref(t->frame);
    }
    return 0;
}

// Réencodage de l'image en H.264 par la puce vidéo du Mac (VideoToolbox) : pour une télé qui ne lit pas le codec.
typedef struct {
    AVCodecContext *dec, *enc;
    struct SwsContext *sws;
    AVFrame *frame, *conv;
    AVRational in_tb;
} video_tr;

static void video_free(video_tr *t) {
    avcodec_free_context(&t->dec);
    avcodec_free_context(&t->enc);
    sws_freeContext(t->sws);
    av_frame_free(&t->frame);
    av_frame_free(&t->conv);
}

static int video_setup(video_tr *t, AVStream *in, AVStream *out, char *err, int errlen) {
    const AVCodec *dc = avcodec_find_decoder(in->codecpar->codec_id);
    const AVCodec *ec = avcodec_find_encoder_by_name("h264_videotoolbox");
    if (!dc || !ec) { say(err, errlen, "%s", "réencodeur vidéo indisponible"); return -1; }
    t->dec = avcodec_alloc_context3(dc);
    avcodec_parameters_to_context(t->dec, in->codecpar);
    t->dec->pkt_timebase = in->time_base;
    if (avcodec_open2(t->dec, dc, NULL) < 0) { say(err, errlen, "%s", "image illisible"); return -1; }
    t->enc = avcodec_alloc_context3(ec);
    int w = t->dec->width, h = t->dec->height;
    if (h > 2160) { w = w * 2160 / h; h = 2160; }
    t->enc->width = w & ~1;
    t->enc->height = h & ~1;
    t->enc->pix_fmt = AV_PIX_FMT_NV12;
    AVRational fr = in->avg_frame_rate.num > 0 ? in->avg_frame_rate : (AVRational){25, 1};
    t->enc->framerate = fr;
    t->enc->time_base = in->time_base;
    t->in_tb = in->time_base;
    // débit : ~0,12 bit par pixel et par image (1080p25 ≈ 6 Mb/s), au moins 2 Mb/s
    double fps = av_q2d(fr);
    int64_t rate = (int64_t)(t->enc->width * (double)t->enc->height * fps * 0.12);
    t->enc->bit_rate = rate < 2000000 ? 2000000 : rate;
    t->enc->gop_size = (int)(fps * 2);
    t->enc->max_b_frames = 0;
    AVDictionary *eo = NULL;
    av_dict_set(&eo, "realtime", "1", 0);
    av_dict_set(&eo, "allow_sw", "1", 0);
    av_dict_set(&eo, "profile", "high", 0);
    int r = avcodec_open2(t->enc, ec, &eo);
    av_dict_free(&eo);
    if (r < 0) { say(err, errlen, "%s", "la puce vidéo du Mac refuse ce réencodage"); return -1; }
    t->frame = av_frame_alloc();
    t->conv = av_frame_alloc();
    t->conv->format = t->enc->pix_fmt;
    t->conv->width = t->enc->width;
    t->conv->height = t->enc->height;
    if (av_frame_get_buffer(t->conv, 0) < 0) return -1;
    avcodec_parameters_from_context(out->codecpar, t->enc);
    out->time_base = t->enc->time_base;
    out->avg_frame_rate = fr;
    return 0;
}

static int video_write(video_tr *t, AVFormatContext *oc, AVStream *out) {
    AVPacket *p = av_packet_alloc();
    int r = 0;
    while (avcodec_receive_packet(t->enc, p) == 0) {
        p->stream_index = out->index;
        av_packet_rescale_ts(p, t->enc->time_base, out->time_base);
        if ((r = av_interleaved_write_frame(oc, p)) < 0) break;
    }
    av_packet_free(&p);
    return r;
}

// Décode un paquet, convertit chaque image (taille, NV12) et l'encode. `off` : décalage (base de la piste) déjà retiré.
static int video_feed(video_tr *t, AVPacket *pkt, int64_t off, AVFormatContext *oc, AVStream *out) {
    int r = avcodec_send_packet(t->dec, pkt);
    if (r < 0 && r != AVERROR(EAGAIN) && pkt) return 0;   // paquet abîmé : on passe
    while (avcodec_receive_frame(t->dec, t->frame) == 0) {
        if (!t->sws) {
            t->sws = sws_getContext(t->frame->width, t->frame->height, t->frame->format,
                                    t->enc->width, t->enc->height, t->enc->pix_fmt, SWS_BILINEAR, NULL, NULL, NULL);
            if (!t->sws) return -1;
        }
        if (av_frame_make_writable(t->conv) < 0) return -1;
        sws_scale(t->sws, (const uint8_t * const *)t->frame->data, t->frame->linesize, 0, t->frame->height,
                  t->conv->data, t->conv->linesize);
        int64_t pts = t->frame->best_effort_timestamp != AV_NOPTS_VALUE ? t->frame->best_effort_timestamp : t->frame->pts;
        t->conv->pts = pts == AV_NOPTS_VALUE ? AV_NOPTS_VALUE : pts - off;
        av_frame_unref(t->frame);
        if ((r = avcodec_send_frame(t->enc, t->conv)) < 0 && r != AVERROR(EAGAIN)) return r;
        if ((r = video_write(t, oc, out)) < 0) return r;
    }
    return 0;
}

int cr_remux(const cr_options *o, cr_write_cb cb, void *opaque, volatile int *cancel, char *err, int errlen) {
    AVFormatContext *ic = NULL, *oc = NULL;
    AVIOContext *avio = NULL;
    audio_tr at = {0};
    video_tr vt = {0};
    int vtranscode = 0;
    sink_t sink = {cb, opaque, 0};
    int ret = 0;
    int r = open_input(&ic, o->url, o->headers, o->user_agent, o->live, cancel, err, errlen);
    if (r < 0) return r;

    int vin = av_find_best_stream(ic, AVMEDIA_TYPE_VIDEO, -1, -1, NULL, 0);
    int ain = o->audio_mode == CR_AUDIO_NONE ? -1 : pick_audio(ic, o->audio_index);
    if (vin < 0 && ain < 0) { say(err, errlen, "%s", "ni image ni son dans ce contenu"); ret = -1; goto end; }

    if (o->start > 0 && !o->live) {
        int64_t ts = (int64_t)(o->start * AV_TIME_BASE);
        if (ic->start_time != AV_NOPTS_VALUE) ts += ic->start_time;
        avformat_seek_file(ic, -1, INT64_MIN, ts, ts, 0);   // à l'image clé qui précède
    }

    avformat_alloc_output_context2(&oc, NULL, "mpegts", NULL);
    if (!oc) { say(err, errlen, "%s", "MPEG-TS indisponible"); ret = -1; goto end; }
    unsigned char *iobuf = av_malloc(64 * 1024);
    avio = avio_alloc_context(iobuf, 64 * 1024, 1, &sink, NULL, write_packet, NULL);
    oc->pb = avio;
    oc->flags |= AVFMT_FLAG_CUSTOM_IO;
    oc->avoid_negative_ts = AVFMT_AVOID_NEG_TS_MAKE_NON_NEGATIVE;

    AVStream *vout = NULL, *aout = NULL;
    if (vin >= 0) {
        vout = avformat_new_stream(oc, NULL);
        if (o->video_mode == 1) {
            if (video_setup(&vt, ic->streams[vin], vout, err, errlen) < 0) { ret = -1; goto end; }
            vtranscode = 1;
        } else {
            avcodec_parameters_copy(vout->codecpar, ic->streams[vin]->codecpar);
            vout->codecpar->codec_tag = 0;
            vout->time_base = ic->streams[vin]->time_base;
        }
    }
    int transcode = 0;
    if (ain >= 0) {
        aout = avformat_new_stream(oc, NULL);
        if (o->audio_mode == CR_AUDIO_AC3 || o->audio_mode == CR_AUDIO_AAC) {
            if (audio_setup(&at, ic->streams[ain], o->audio_mode, aout, err, errlen) < 0) { ret = -1; goto end; }
            transcode = 1;
        } else {
            avcodec_parameters_copy(aout->codecpar, ic->streams[ain]->codecpar);
            aout->codecpar->codec_tag = 0;
            aout->time_base = ic->streams[ain]->time_base;
        }
    }
    AVDictionary *mopt = NULL;
    av_dict_set(&mopt, "mpegts_flags", "resend_headers", 0);   // en-têtes répétés : la télé peut prendre en cours
    if ((r = avformat_write_header(oc, &mopt)) < 0) {
        av_dict_free(&mopt);
        say(err, errlen, "%s", sink.failed ? "la télé a raccroché" : "en-tête MPEG-TS refusé (codec non pris en charge)");
        ret = r; goto end;
    }
    av_dict_free(&mopt);

    // les temps partent de 0 (après une avance aussi) : la télé affiche le temps depuis le début de ce flux
    int64_t shift = AV_NOPTS_VALUE;
    AVPacket *pkt = av_packet_alloc();
    while (!(cancel && *cancel)) {
        r = av_read_frame(ic, pkt);
        if (r == AVERROR_EOF) break;
        if (r == AVERROR(EAGAIN)) continue;
        if (r < 0) {
            char e[128]; av_strerror(r, e, sizeof e);
            say(err, errlen, "lecture interrompue (%s)", e);
            ret = r; break;
        }
        int si = pkt->stream_index;
        if (si != vin && si != ain) { av_packet_unref(pkt); continue; }
        AVStream *in = ic->streams[si];
        if (shift == AV_NOPTS_VALUE) {
            int64_t t0 = pkt->dts != AV_NOPTS_VALUE ? pkt->dts : pkt->pts;
            if (t0 == AV_NOPTS_VALUE) { av_packet_unref(pkt); continue; }
            shift = av_rescale_q(t0, in->time_base, AV_TIME_BASE_Q);
        }
        int64_t off = av_rescale_q(shift, AV_TIME_BASE_Q, in->time_base);
        if (si == ain && transcode) {
            if (audio_feed(&at, pkt, in, shift) < 0 || audio_drain(&at, oc, aout, 0) < 0) {
                if (!sink.failed) say(err, errlen, "%s", "conversion du son interrompue");
                ret = -1; av_packet_unref(pkt); break;
            }
            av_packet_unref(pkt);
            continue;
        }
        if (si == vin && vtranscode) {
            if (video_feed(&vt, pkt, off, oc, vout) < 0) {
                if (!sink.failed) say(err, errlen, "%s", "réencodage de l'image interrompu");
                ret = -1; av_packet_unref(pkt); break;
            }
            av_packet_unref(pkt);
            continue;
        }
        AVStream *out = si == vin ? vout : aout;
        if (pkt->pts != AV_NOPTS_VALUE) pkt->pts -= off;
        if (pkt->dts != AV_NOPTS_VALUE) pkt->dts -= off;
        av_packet_rescale_ts(pkt, in->time_base, out->time_base);
        pkt->stream_index = out->index;
        pkt->pos = -1;
        r = av_interleaved_write_frame(oc, pkt);
        if (r < 0) {
            if (!sink.failed) { char e[128]; av_strerror(r, e, sizeof e); say(err, errlen, "écriture impossible (%s)", e); }
            ret = r; break;
        }
    }
    av_packet_free(&pkt);
    if (ret == 0 && !(cancel && *cancel)) {
        if (transcode) audio_drain(&at, oc, aout, 1);
        if (vtranscode) { avcodec_send_frame(vt.enc, NULL); video_write(&vt, oc, vout); }
        av_write_trailer(oc);
    }
    if (sink.failed) { say(err, errlen, "%s", "la télé a raccroché"); ret = ret ? ret : -2; }

end:
    audio_free(&at);
    video_free(&vt);
    if (avio) { av_freep(&avio->buffer); avio_context_free(&avio); }
    if (oc) avformat_free_context(oc);
    avformat_close_input(&ic);
    return (cancel && *cancel) ? 0 : ret;
}
