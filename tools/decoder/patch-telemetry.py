import pathlib,sys
root=pathlib.Path(sys.argv[1])/'fftools'
def change(file,old,new):
 p=root/file;s=p.read_text();assert s.count(old)==1,(file,old,s.count(old));p.write_text(s.replace(old,new))
change('ffmpeg.h','    ENC_STATS_PTS_IN,','    ENC_STATS_PTS_IN,\n    ENC_STATS_SOURCE_POS,\n    ENC_STATS_SOURCE_PTS,\n    ENC_STATS_SOURCE_TB,')
change('ffmpeg.h','typedef struct FrameData {','typedef struct FrameData {\n    int source_pos_valid;\n    int64_t source_pos;\n    int64_t source_pts;\n    int64_t source_dts;\n    int64_t source_correction;\n    int source_correction_valid;\n    AVRational source_tb;')
change('ffmpeg_demux.c','    ret = ts_fixup(d, pkt, fd);','    fd->source_pos_valid = pkt->pos >= 0;\n    fd->source_pos = pkt->pos;\n    fd->source_pts = pkt->pts;\n    fd->source_dts = pkt->dts;\n    fd->source_tb = ist->st->time_base;\n    ret = ts_fixup(d, pkt, fd);')
change('ffmpeg_mux_init.c','        { ENC_STATS_PTS_IN,         "ptsi",     0, 0, 1         },','        { ENC_STATS_PTS_IN,         "ptsi",     0, 0, 1         },\n        { ENC_STATS_SOURCE_POS,     "source_pos", 0, 0, 0      },\n        { ENC_STATS_SOURCE_PTS,     "source_pts", 0, 0, 0      },\n        { ENC_STATS_SOURCE_TB,      "source_tb",  0, 0, 0      },')
change('ffmpeg_enc.c','        case ENC_STATS_PTS_IN:', '        case ENC_STATS_SOURCE_POS: avio_printf(io, "%"PRId64, fd && fd->source_pos_valid ? fd->source_pos : -1); continue;\n        case ENC_STATS_SOURCE_PTS: avio_printf(io, "%"PRId64, fd ? fd->source_pts : AV_NOPTS_VALUE); continue;\n        case ENC_STATS_SOURCE_TB: avio_printf(io, "%d/%d", fd ? fd->source_tb.num : 1, fd ? fd->source_tb.den : 90000); continue;\n        case ENC_STATS_PTS_IN:')
print('Applied source identity and original timestamp telemetry ABI 2')

# The parser sometimes emits multiple frames from one PES packet. Its timestamp
# slot is consumed once, but the retained byte spans still identify the PES that
# contains each frame start. Never substitute the current packet or a neighbor.
change('../libavformat/demux.c', '        out_pkt->pos          = sti->parser->pos;', '        out_pkt->pos          = sti->parser->pos;\n        if (out_pkt->pos < 0 && st->codecpar->codec_id == AV_CODEC_ID_MPEG2VIDEO) {\n            for (int source_slot = 0; source_slot < AV_PARSER_PTS_NB; source_slot++) {\n                if (sti->parser->frame_offset >= sti->parser->source_frame_offset[source_slot] &&\n                    sti->parser->frame_offset < sti->parser->cur_frame_end[source_slot] &&\n                    sti->parser->cur_frame_pos[source_slot] >= 0) {\n                    out_pkt->pos = sti->parser->cur_frame_pos[source_slot];\n                    break;\n                }\n            }\n        }')
# Preserve the exact correction on this packet, carried through B-frame reorder.
# The decoder supplies presentation time for packets carrying DTS but no PTS.
change('ffmpeg_demux.c', '    ret = ts_fixup(d, pkt, fd);', '    ret = ts_fixup(d, pkt, fd);\n    if (ds->ts_scale == 1.0) {\n        if (fd->source_pts != AV_NOPTS_VALUE && pkt->pts != AV_NOPTS_VALUE) {\n            fd->source_correction = pkt->pts - fd->source_pts;\n            fd->source_correction_valid = 1;\n        } else if (fd->source_dts != AV_NOPTS_VALUE && pkt->dts != AV_NOPTS_VALUE) {\n            fd->source_correction = pkt->dts - fd->source_dts;\n            fd->source_correction_valid = 1;\n        }\n    }')
change('ffmpeg_dec.c', '        fd->dec.pts                 = frame->pts;', '        if (dec->codec_type == AVMEDIA_TYPE_VIDEO && fd->source_pts == AV_NOPTS_VALUE &&\n            fd->source_correction_valid && frame->best_effort_timestamp != AV_NOPTS_VALUE) {\n            fd->source_pts = av_rescale_q(frame->best_effort_timestamp, dec->pkt_timebase, fd->source_tb) - fd->source_correction;\n        }\n        fd->dec.pts                 = frame->pts;')

# MPEG parsing consumes timestamp slots. Keep their byte-span starts separately;
# clearing a timestamp must not erase the identity of other frames in that PES.
change('../libavcodec/avcodec.h', '    int64_t cur_frame_offset[AV_PARSER_PTS_NB];',
       '    int64_t cur_frame_offset[AV_PARSER_PTS_NB];\n    int64_t source_frame_offset[AV_PARSER_PTS_NB];')
change('../libavcodec/parser.c', '        s->cur_frame_offset[i]   = s->cur_offset;',
       '        s->cur_frame_offset[i]   = s->cur_offset;\n        s->source_frame_offset[i] = s->cur_offset;')
