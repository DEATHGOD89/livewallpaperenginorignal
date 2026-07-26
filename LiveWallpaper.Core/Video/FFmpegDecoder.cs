using System;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;

namespace LiveWallpaper.Core.Video
{
    /// <summary>
    /// Video decoder with D3D11VA hardware acceleration and automatic software
    /// fallback. D3D11VA is Windows' vendor-neutral decode API — Intel iGPUs
    /// (QuickSync), NVIDIA (NVDEC) and AMD (VCN) all expose their dedicated
    /// video engines through it, so decoding costs ~1% CPU instead of a core.
    /// If the GPU can't decode a codec (or hw init fails), the decoder reopens
    /// itself in multi-threaded software mode — worst case is the old behavior.
    /// </summary>
    public unsafe class FFmpegDecoder : IDisposable
    {
        private AVFormatContext* _formatCtx;
        private AVCodecContext* _codecCtx;
        private AVFrame* _frame;
        private AVFrame* _swFrame;            // CPU-side copy of a GPU-decoded frame
        private AVPacket* _packet;
        private SwsContext* _swsCtx;
        private AVPixelFormat _swsSrcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
        private int _swsSrcW;
        private int _swsSrcH;
        private AVBufferRef* _hwDeviceRef;    // D3D11VA device (null → software decode)
        private AVCodecContext_get_format _getFormatCallback; // MUST stay referenced while native code can call it
        private int _streamIndex;
        private AVRational _timeBase;
        private bool _isDisposed;
        private byte* _nv12Buffer;
        private int _nv12BufferSize;
        private int _dstW;
        private int _dstH;
        private double _lastPts;
        private double _frameDuration = 1.0 / 30.0;
        private string _filePath = "";
        private bool _forceSoftware;
        private bool _checkedFirstFrame;
        private bool _lastFrameWasHw;

        // Hoisted out of TryGetNextFrame — these were allocated on every frame.
        private readonly byte*[] _srcData = new byte*[4];
        private readonly int[] _srcLinesize = new int[4];
        private readonly byte*[] _dstData = new byte*[2];
        private readonly int[] _dstStride = new int[2];

        // NV12 requires even dimensions; these are the (rounded-down) output size.
        public int Width => _dstW;
        public int Height => _dstH;
        public AVRational TimeBase => _timeBase;

        public byte* Nv12Data => _nv12Buffer;
        public int Nv12Size => _nv12BufferSize;

        /// <summary>What actually decoded the last frame — for logging.</summary>
        public string DecoderMode => _lastFrameWasHw ? "hardware D3D11VA" : "software";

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
            _filePath = filePath;
            InitializeInternal(filePath, tryHardware: !_forceSoftware);
        }

        private void InitializeInternal(string filePath, bool tryHardware)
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
                // Frame-duration estimate, used for frames that carry no timestamp.
                var afr = stream->avg_frame_rate;
                _frameDuration = (afr.num > 0 && afr.den > 0)
                    ? (double)afr.den / afr.num
                    : (1.0 / 30.0);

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
                if (tryHardware)
                {
                    // Vendor-neutral GPU decoding (Intel QuickSync / NVIDIA NVDEC / AMD VCN).
                    AVBufferRef* hwRef = null;
                    int hwRet = ffmpeg.av_hwdevice_ctx_create(&hwRef, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0);
                    if (hwRet == 0 && hwRef != null)
                    {
                        _hwDeviceRef = hwRef;
                        _codecCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_hwDeviceRef);
                        _getFormatCallback = SelectPixelFormat;
                        _codecCtx->get_format = _getFormatCallback;
                        _codecCtx->thread_count = 1; // frame threading is incompatible with hwaccel
                    }
                }
                if (_hwDeviceRef == null)
                {
                    // Software decoding: use a few threads — the old code decoded
                    // even 4K video on a single core.
                    _codecCtx->thread_count = Math.Min(Environment.ProcessorCount, 4);
                    _codecCtx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
                }

                step = 9;
                ret = ffmpeg.avcodec_open2(_codecCtx, codec, null);
                if (ret < 0)
                    throw new Exception($"avcodec_open2 failed: {ret}");

                step = 10;
                _frame = ffmpeg.av_frame_alloc();
                _swFrame = ffmpeg.av_frame_alloc();
                _packet = ffmpeg.av_packet_alloc();

                step = 11;
                // NV12 requires even dimensions — odd-sized videos made the D3D
                // texture creation throw on every frame. Round down to even.
                _dstW = _codecCtx->width & ~1;
                _dstH = _codecCtx->height & ~1;
                if (_dstW < 2 || _dstH < 2)
                    throw new Exception($"Video dimensions too small: {_codecCtx->width}x{_codecCtx->height}");
                _nv12BufferSize = _dstW * _dstH * 3 / 2;
                _nv12Buffer = (byte*)ffmpeg.av_malloc((ulong)_nv12BufferSize);
                _dstData[0] = _nv12Buffer;
                _dstData[1] = _nv12Buffer + _dstW * _dstH;
                _dstStride[0] = _dstW;
                _dstStride[1] = _dstW;

                // The scaler is created lazily on the first frame — with hardware
                // decoding the real frame format is only known at decode time.
            }
            catch (Exception ex)
            {
                throw new Exception($"Step {step} failed: [{ex.GetType().Name}] {ex.Message}\nStack: {ex.StackTrace}");
            }
        }

        /// <summary>
        /// FFmpeg calls this to pick the output pixel format. Prefer the GPU
        /// format when offered; otherwise take the first (best) software format —
        /// that alone is the whole "fallback" for codecs the GPU can't decode.
        /// </summary>
        private AVPixelFormat SelectPixelFormat(AVCodecContext* ctx, AVPixelFormat* formats)
        {
            for (AVPixelFormat* p = formats; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
            {
                if (*p == AVPixelFormat.AV_PIX_FMT_D3D11)
                    return *p;
            }
            return *formats;
        }

        public bool TryGetNextFrame(out double pts) => TryGetNextFrame(out pts, true);

        /// <summary>
        /// Decode the next frame. With convert=false (Eco mode) the frame is
        /// consumed for timing but not converted/uploaded — saving the transfer,
        /// scale and upload cost of frames that will never be shown.
        /// </summary>
        public bool TryGetNextFrame(out double pts, bool convert)
        {
            pts = 0;

            while (true)
            {
                int ret = ffmpeg.avcodec_receive_frame(_codecCtx, _frame);
                if (ret == 0)
                {
                    // Frames without a timestamp report AV_NOPTS_VALUE (a huge
                    // negative number). Feeding that to the clock made the engine
                    // reset the clock every frame and decode/render at maximum
                    // speed, pegging a CPU core. Fall back to last PTS + 1/fps.
                    long bet = _frame->best_effort_timestamp;
                    pts = (bet == ffmpeg.AV_NOPTS_VALUE)
                        ? _lastPts + _frameDuration
                        : bet * ffmpeg.av_q2d(_timeBase);
                    _lastPts = pts;

                    bool isHwFrame = _frame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11;
                    _lastFrameWasHw = isHwFrame;

                    // If we asked for hardware but the codec never engaged it,
                    // reopen once in software mode so multi-threaded decoding
                    // kicks in for this file.
                    if (!_checkedFirstFrame)
                    {
                        _checkedFirstFrame = true;
                        if (_hwDeviceRef != null && !isHwFrame)
                        {
                            ffmpeg.av_frame_unref(_frame);
                            ReopenAsSoftware();
                            continue;
                        }
                    }

                    if (!convert)
                    {
                        ffmpeg.av_frame_unref(_frame);
                        return true;
                    }

                    AVFrame* src = _frame;
                    if (isHwFrame)
                    {
                        // Copy the GPU-decoded frame to system memory (NV12).
                        ffmpeg.av_frame_unref(_swFrame);
                        int terr = ffmpeg.av_hwframe_transfer_data(_swFrame, _frame, 0);
                        if (terr < 0)
                        {
                            // GPU decode broke mid-stream (driver quirk) —
                            // permanently fall back to software for this session.
                            ffmpeg.av_frame_unref(_frame);
                            ReopenAsSoftware();
                            continue;
                        }
                        src = _swFrame;
                    }

                    EnsureScaler((AVPixelFormat)src->format, src->width, src->height);

                    for (int i = 0; i < 4; i++)
                    {
                        _srcData[i] = src->data[(uint)i];
                        _srcLinesize[i] = src->linesize[(uint)i];
                    }

                    ffmpeg.sws_scale(_swsCtx, _srcData, _srcLinesize, 0, src->height,
                        _dstData, _dstStride);

                    ffmpeg.av_frame_unref(_frame);
                    if (isHwFrame)
                        ffmpeg.av_frame_unref(_swFrame);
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
                    _lastPts = 0;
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

        /// <summary>
        /// (Re)creates the NV12 scaler when the real source format is known —
        /// with hw decoding the transferred frames are NV12, in software they're
        /// whatever the codec produced (usually yuv420p).
        /// </summary>
        private void EnsureScaler(AVPixelFormat srcFormat, int srcW, int srcH)
        {
            if (_swsCtx != null && _swsSrcFormat == srcFormat && _swsSrcW == srcW && _swsSrcH == srcH)
                return;

            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
            }

            _swsSrcFormat = srcFormat;
            _swsSrcW = srcW;
            _swsSrcH = srcH;

            _swsCtx = ffmpeg.sws_getContext(
                srcW, srcH, srcFormat,
                _dstW, _dstH, AVPixelFormat.AV_PIX_FMT_NV12,
                2, null, null, null);
            if (_swsCtx == null)
                throw new Exception($"sws_getContext failed for {srcFormat} {srcW}x{srcH}");
        }

        /// <summary>One-way fallback: close everything and reopen in software mode.</summary>
        private void ReopenAsSoftware()
        {
            if (_forceSoftware)
                throw new Exception("Decoder failed in software mode");
            _forceSoftware = true;
            _lastFrameWasHw = false;
            CloseAll();
            InitializeInternal(_filePath, tryHardware: false);
        }

        public void SeekToStart()
        {
            ffmpeg.avcodec_flush_buffers(_codecCtx);
            ffmpeg.av_seek_frame(_formatCtx, _streamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD);
            _lastPts = 0;
        }

        private void CloseAll()
        {
            if (_swsCtx != null)
            {
                ffmpeg.sws_freeContext(_swsCtx);
                _swsCtx = null;
                _swsSrcFormat = AVPixelFormat.AV_PIX_FMT_NONE;
                _swsSrcW = 0;
                _swsSrcH = 0;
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
            if (_swFrame != null)
            {
                fixed (AVFrame** frm = &_swFrame) ffmpeg.av_frame_free(frm);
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
            if (_hwDeviceRef != null)
            {
                fixed (AVBufferRef** hw = &_hwDeviceRef) ffmpeg.av_buffer_unref(hw);
            }
            _lastPts = 0;
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            CloseAll();
        }
    }
}
