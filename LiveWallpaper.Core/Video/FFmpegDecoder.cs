using System;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace LiveWallpaper.Core.Video
{
    public unsafe class FFmpegDecoder : IDisposable
    {
        private AVFormatContext* _formatCtx;
        private AVCodecContext* _codecCtx;
        private AVFrame* _frame;
        private AVPacket* _packet;
        private SwsContext* _swsCtx;
        private int _streamIndex;
        private AVRational _timeBase;
        private bool _isDisposed;
        private byte* _nv12Buffer;
        private int _nv12BufferSize;

        public int Width => _codecCtx != null ? _codecCtx->width : 0;
        public int Height => _codecCtx != null ? _codecCtx->height : 0;
        public AVRational TimeBase => _timeBase;

        public byte* Nv12Data => _nv12Buffer;
        public int Nv12Size => _nv12BufferSize;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        public FFmpegDecoder()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            
            // Check if DLLs exist in BaseDirectory, if not try the EXE directory
            if (!File.Exists(Path.Combine(baseDir, "avformat-62.dll")))
            {
                var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    baseDir = Path.GetDirectoryName(exePath) ?? baseDir;
                }
            }

            ffmpeg.RootPath = baseDir;
            SetDllDirectory(baseDir);
        }

        public void Initialize(string filePath)
        {
            int step = 0;
            try
            {
                step = 1;
                _formatCtx = ffmpeg.avformat_alloc_context();
                var pFormatCtx = _formatCtx;
                int ret = ffmpeg.avformat_open_input(&pFormatCtx, filePath, null, null);
                if (ret != 0)
                    throw new Exception($"avformat_open_input failed: {ret}");
                _formatCtx = pFormatCtx;

                step = 2;
                ret = ffmpeg.avformat_find_stream_info(_formatCtx, null);
                if (ret < 0)
                    throw new Exception($"Could not find stream info: {ret}");

                step = 3;
                _streamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
                if (_streamIndex < 0)
                    throw new Exception($"No video stream found: {_streamIndex}");

                step = 4;
                AVStream* stream = _formatCtx->streams[_streamIndex];
                _timeBase = stream->time_base;

                step = 5;
                AVCodec* codec = ffmpeg.avcodec_find_decoder((AVCodecID)stream->codecpar->codec_id);
                if (codec == null)
                    throw new Exception($"No decoder found for codec ID {stream->codecpar->codec_id}");

                step = 6;
                _codecCtx = ffmpeg.avcodec_alloc_context3(codec);

                step = 7;
                ret = ffmpeg.avcodec_parameters_to_context(_codecCtx, stream->codecpar);
                if (ret < 0)
                    throw new Exception($"avcodec_parameters_to_context failed: {ret}");

                step = 8;
                ret = ffmpeg.avcodec_open2(_codecCtx, codec, null);
                if (ret < 0)
                    throw new Exception($"avcodec_open2 failed: {ret}");

                step = 9;
                _frame = ffmpeg.av_frame_alloc();
                _packet = ffmpeg.av_packet_alloc();

                step = 10;
                int dstW = _codecCtx->width;
                int dstH = _codecCtx->height;
                _nv12BufferSize = dstW * dstH * 3 / 2;
                _nv12Buffer = (byte*)ffmpeg.av_malloc((ulong)_nv12BufferSize);

                step = 11;
                _swsCtx = ffmpeg.sws_getContext(
                    dstW, dstH, _codecCtx->pix_fmt,
                    dstW, dstH, AVPixelFormat.AV_PIX_FMT_NV12,
                    2, null, null, null);
            }
            catch (Exception ex)
            {
                throw new Exception($"Step {step} failed: [{ex.GetType().Name}] {ex.Message}\nStack: {ex.StackTrace}");
            }
        }

        public bool TryGetNextFrame(out double pts)
        {
            pts = 0;

            while (true)
            {
                int ret = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                if (ret == 0)
                {
                    pts = _frame->best_effort_timestamp * ffmpeg.av_q2d(_timeBase);

                    byte* dstData = _nv12Buffer;
                    int dstStride = _codecCtx->width;

                    byte*[] srcData = new byte*[4];
                    int[] srcLinesize = new int[4];
                    for (int i = 0; i < 4; i++)
                    {
                        byte* p = _frame->data[(uint)i];
                        srcData[i] = p;
                        int ls = _frame->linesize[(uint)i];
                        srcLinesize[i] = ls;
                    }

                    byte*[] dstDataArr = new byte*[] { dstData, dstData + dstStride * _codecCtx->height };
                    int[] dstStrideArr = new int[] { dstStride, dstStride };

                    ffmpeg.sws_scale(_swsCtx, srcData, srcLinesize, 0, _codecCtx->height,
                        dstDataArr, dstStrideArr);

                    ffmpeg.av_frame_unref(_frame);
                    return true;
                }
                else if (ret == ffmpeg.AVERROR_EOF)
                {
                    return false;
                }

                ret = ffmpeg.av_read_frame(_formatCtx, _packet);
                if (ret < 0)
                {
                    ffmpeg.avcodec_flush_buffers(_codecCtx);
                    ffmpeg.av_seek_frame(_formatCtx, _streamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
                    Thread.Sleep(1);
                    continue;
                }

                if (_packet->stream_index == _streamIndex)
                {
                    ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                }
                ffmpeg.av_packet_unref(_packet);
            }
        }

        public void SeekToStart()
        {
            ffmpeg.avcodec_flush_buffers(_codecCtx);
            ffmpeg.av_seek_frame(_formatCtx, _streamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            if (_swsCtx != null)
            {
                fixed (SwsContext** ctx = &_swsCtx) ffmpeg.sws_freeContext(*ctx);
                _swsCtx = null;
            }
            if (_nv12Buffer != null)
            {
                ffmpeg.av_free(_nv12Buffer);
                _nv12Buffer = null;
            }
            if (_packet != null)
            {
                fixed (AVPacket** pkt = &_packet) ffmpeg.av_packet_free(pkt);
            }
            if (_frame != null)
            {
                fixed (AVFrame** frm = &_frame) ffmpeg.av_frame_free(frm);
            }
            if (_codecCtx != null)
            {
                fixed (AVCodecContext** ctx = &_codecCtx) ffmpeg.avcodec_free_context(ctx);
            }
            if (_formatCtx != null)
            {
                fixed (AVFormatContext** ctx = &_formatCtx) ffmpeg.avformat_close_input(ctx);
            }
        }
    }
}
