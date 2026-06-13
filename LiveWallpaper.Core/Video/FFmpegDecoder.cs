using System;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vortice.Direct3D11;

namespace LiveWallpaper.Core.Video
{
    public unsafe class FFmpegDecoder : IDisposable
    {
        private AVFormatContext* _formatCtx;
        private AVCodecContext* _codecCtx;
        private AVBufferRef* _hwDeviceCtx;
        private AVFrame* _frame;
        private AVPacket* _packet;
        private int _streamIndex;
        private AVRational _timeBase;
        private bool _isDisposed;

        public int Width => _codecCtx != null ? _codecCtx->width : 0;
        public int Height => _codecCtx != null ? _codecCtx->height : 0;
        public AVRational TimeBase => _timeBase;

        public FFmpegDecoder()
        {
            ffmpeg.RootPath = AppDomain.CurrentDomain.BaseDirectory;
        }

        public void Initialize(string filePath, Vortice.Direct3D11.ID3D11Device d3d11Device)
        {
            // 1. Open Input
            _formatCtx = ffmpeg.avformat_alloc_context();
            var pFormatCtx = _formatCtx;
            if (ffmpeg.avformat_open_input(&pFormatCtx, filePath, null, null) != 0)
                throw new Exception("Could not open file: " + filePath);
            _formatCtx = pFormatCtx;

            if (ffmpeg.avformat_find_stream_info(_formatCtx, null) < 0)
                throw new Exception("Could not find stream info.");

            // 2. Find Video Stream
            AVCodec* codec;
            _streamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0);
            if (_streamIndex < 0)
                throw new Exception("No video stream found.");

            AVStream* stream = _formatCtx->streams[_streamIndex];
            _timeBase = stream->time_base;

            // 3. Setup Codec Context
            _codecCtx = ffmpeg.avcodec_alloc_context3(codec);
            ffmpeg.avcodec_parameters_to_context(_codecCtx, stream->codecpar);

            // 4. Setup Hardware Device Context (D3D11VA)
            _hwDeviceCtx = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
            if (_hwDeviceCtx == null)
                throw new Exception("Could not allocate hardware device context.");

            AVHWDeviceContext* hwCtx = (AVHWDeviceContext*)_hwDeviceCtx->data;
            AVD3D11VADeviceContext* d3d11Ctx = (AVD3D11VADeviceContext*)hwCtx->hwctx;
            
            // Pass our existing D3D11 Device to FFmpeg
            d3d11Ctx->device = (FFmpeg.AutoGen.ID3D11Device*)d3d11Device.NativePointer;

            if (ffmpeg.av_hwdevice_ctx_init(_hwDeviceCtx) < 0)
                throw new Exception("Failed to initialize hardware device context.");

            _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceCtx);

            // 5. Open Codec
            if (ffmpeg.avcodec_open2(_codecCtx, codec, null) < 0)
                throw new Exception("Failed to open codec.");

            _frame = ffmpeg.av_frame_alloc();
            _packet = ffmpeg.av_packet_alloc();
        }

        public bool TryGetNextFrame(out double pts, out IntPtr texturePtr, out int arraySlice)
        {
            pts = 0;
            texturePtr = IntPtr.Zero;
            arraySlice = 0;

            while (true)
            {
                // First, try to receive a frame from the decoder (it might have buffered frames)
                int ret = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                if (ret == 0)
                {
                    if (_frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
                    {
                        pts = _frame->best_effort_timestamp * ffmpeg.av_q2d(_timeBase);
                        
                        // data[0] is ID3D11Texture2D*
                        texturePtr = (IntPtr)_frame->data[0];
                        arraySlice = (int)_frame->data[1];

                        return true; // We successfully got a hardware frame!
                    }
                    else
                    {
                        // Software decode fallback!
                        Console.WriteLine($"WARNING: Hardware decoding failed. Frame format is {(AVPixelFormat)_frame->format} instead of D3D11. Skipping frame.");
                        ffmpeg.av_frame_unref(_frame);
                        continue;
                    }
                }
                else if (ret == ffmpeg.AVERROR_EOF)
                {
                    return false; // End of stream
                }
                // If ret == AVERROR(EAGAIN), we need to send more packets.

                // Read the next packet
                ret = ffmpeg.av_read_frame(_formatCtx, _packet);
                if (ret < 0)
                {
                    // Loop video: flush decoder and seek to start
                    ffmpeg.avcodec_flush_buffers(_codecCtx);
                    ffmpeg.av_seek_frame(_formatCtx, _streamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
                    Thread.Sleep(1);
                    continue;
                }

                if (_packet->stream_index == _streamIndex)
                {
                    int sendRet = ffmpeg.avcodec_send_packet(_codecCtx, _packet);
                    if (sendRet < 0)
                    {
                        Console.WriteLine($"[FFMPEG] avcodec_send_packet error: {sendRet}, skipping packet.");
                    }
                }
                ffmpeg.av_packet_unref(_packet);
            }
        }

        public void ReleaseFrame()
        {
            ffmpeg.av_frame_unref(_frame);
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
            if (_hwDeviceCtx != null)
            {
                fixed (AVBufferRef** ctx = &_hwDeviceCtx) ffmpeg.av_buffer_unref(ctx);
            }
        }
    }
}
