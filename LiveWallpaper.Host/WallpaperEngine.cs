using System;
using System.Runtime.InteropServices;
using System.IO;
using System.Threading;
using LiveWallpaper.Core;
using LiveWallpaper.Core.Rendering;
using LiveWallpaper.Core.Video;
using SharpGen.Runtime;

namespace LiveWallpaper.Host
{
    unsafe class WallpaperEngine : IDisposable
    {
        [DllImport("user32.dll")]
        static extern int GetSystemMetrics(int nIndex);
        const int SM_CXSCREEN = 0;
        const int SM_CYSCREEN = 1;

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowTitle);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;      // 0 = battery, 1 = AC, 255 = unknown
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        const uint LWA_ALPHA = 0x2;

        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOACTIVATE = 0x0010;
        static readonly IntPtr HWND_BOTTOM = new IntPtr(1);

        const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

        private Thread _renderThread;
        private volatile bool _running;
        private volatile bool _reattachPending;
        private string _videoFile;
        private string _logFile;
        private int _crashCount;
        private int _screenWidth;
        private int _screenHeight;

        private DesktopMonitor _monitor;
        private LiveWallpaper.Core.Utils.NativeWindow _nativeWindow;
        private DirectXRenderer _renderer;
        private FFmpegDecoder _decoder;

        public bool IsRunning => _running;
        public int CrashCount => _crashCount;

        /// <summary>Eco mode: decode-skip every 2nd frame (half frame rate, ~half the cost).</summary>
        public volatile bool EcoMode;
        /// <summary>Pause playback while the machine runs on battery power.</summary>
        public volatile bool PauseOnBattery;
        /// <summary>External pause request (e.g. session locked), set by the host app.</summary>
        public volatile bool ExternalPause;
        private bool _ecoFlip;

        public event Action Stopped;
        public event Action<string> LogMessage;
        public event Action Crashed;

        public WallpaperEngine(string logFile)
        {
            _logFile = logFile;
        }

        public void Start(string videoFile, bool resetCrashCount = true)
        {
            if (_running) return;

            // If the old thread is still shutting down, wait for it
            _renderThread?.Join();

            _videoFile = videoFile;
            _running = true;
            // Only MANUAL starts reset the counter. The automatic crash-restart in
            // Program.OnEngineCrashed passes false — previously it reset the count
            // on every restart, so MaxCrashRetries could never trigger and a
            // reliably-crashing setup restarted forever every ~2s.
            if (resetCrashCount)
                _crashCount = 0;
            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "WallpaperRender"
            };
            _renderThread.SetApartmentState(ApartmentState.STA);
            _renderThread.Start();
        }

        public void Stop()
        {
            _running = false;
            if (_renderThread != null && Thread.CurrentThread != _renderThread)
            {
                _renderThread.Join();
            }
            _renderThread = null;
        }

        private void Log(string msg)
        {
            try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} {msg}\n"); } catch { }
            LogMessage?.Invoke(msg);
        }

        private void Cleanup()
        {
            try { _monitor?.Dispose(); } catch { }
            _monitor = null;
            try { _decoder?.Dispose(); } catch { }
            _decoder = null;
            try { _renderer?.Dispose(); } catch { }
            _renderer = null;
            try { _nativeWindow?.Dispose(); } catch { }
            _nativeWindow = null;
        }

        private void RenderLoop()
        {
            bool crashedThisRun = false;
            try
            {
                if (!File.Exists(_videoFile))
                {
                    Log($"File not found: {_videoFile}");
                    _running = false;
                    return;
                }

                _screenWidth = GetSystemMetrics(SM_CXSCREEN);
                _screenHeight = GetSystemMetrics(SM_CYSCREEN);

                if (!InitializeDesktopWallpaper())
                    return;

                var clock = new VideoClock();
                var scheduler = new FrameScheduler(clock);
                bool gotFirstFrame = false;
                bool videoEnded = false;
                int frameCount = 0;
                double lastPts = 0;
                bool pausedForOcclusion = false;

                // Watchdog: detect a destroyed wallpaper window (Explorer restart).
                // We watch OUR OWN window instead of polling WorkerW handles — WorkerW
                // handles legitimately change (that's why the old 2s poller was removed
                // for false-positive reattach loops), but our window only dies when the
                // desktop hierarchy really broke.
                var watchdogSw = System.Diagnostics.Stopwatch.StartNew();
                var occlusionSw = System.Diagnostics.Stopwatch.StartNew();

                int loopIterations = 0;
                while (_running)
                {
                    try
                    {
                        if (!_running) break;
                        _nativeWindow.ProcessMessages();

                        if (watchdogSw.ElapsedMilliseconds > 2000)
                        {
                            watchdogSw.Restart();
                            if (_nativeWindow != null && !IsWindow(_nativeWindow.Handle))
                            {
                                Log("Wallpaper window destroyed (Explorer restart?) — reattaching");
                                _reattachPending = true;
                            }
                        }

                        if (_reattachPending)
                        {
                            _reattachPending = false;
                            DoReattach();
                            if (!_running) break;
                            gotFirstFrame = false;
                            videoEnded = false;
                            frameCount = 0;
                            lastPts = 0;
                            clock.Reset(0);
                        }

                        // Skip decoding/rendering while the wallpaper is invisible or
                        // the machine should save power (checked once per second):
                        //  - a fullscreen window covers the desktop
                        //  - running on battery (if the user enabled that option)
                        //  - the session is locked (set by the host via ExternalPause)
                        if (occlusionSw.ElapsedMilliseconds > 1000)
                        {
                            occlusionSw.Restart();
                            bool covered = IsDesktopCovered();
                            bool onBattery = PauseOnBattery && IsOnBattery();
                            bool shouldPause = covered || onBattery || ExternalPause;
                            if (shouldPause && !pausedForOcclusion)
                            {
                                pausedForOcclusion = true;
                                Log(covered ? "Paused (desktop covered by fullscreen window)"
                                    : onBattery ? "Paused (running on battery)"
                                    : "Paused (session locked)");
                            }
                            else if (!shouldPause && pausedForOcclusion)
                            {
                                pausedForOcclusion = false;
                                clock.Reset(lastPts); // resume in place, no fast-forward burst
                                Log("Resumed");
                            }
                        }

                        if (pausedForOcclusion)
                        {
                            Thread.Sleep(200);
                            loopIterations++;
                            continue;
                        }

                        // Eco mode: every 2nd frame is decoded (cheap, keeps the stream
                        // valid) but not converted/uploaded/presented — video plays at
                        // half rate for roughly half the processing cost.
                        bool skipThisFrame = false;
                        if (EcoMode && gotFirstFrame)
                        {
                            _ecoFlip = !_ecoFlip;
                            skipThisFrame = _ecoFlip;
                        }

                        if (!videoEnded && _decoder.TryGetNextFrame(out double pts, !skipThisFrame))
                        {
                            if (skipThisFrame)
                            {
                                lastPts = pts;
                                loopIterations++;
                                continue;
                            }
                            if (!gotFirstFrame)
                            {
                                Log($"First frame ({_decoder.DecoderMode} decode)");
                                gotFirstFrame = true;
                                clock.Start(pts);
                            }
                            if (pts < clock.GetCurrentPts() - 1.0) clock.Reset(pts);
                            scheduler.WaitForNextFrame(pts, () => !_running);
                            if (!_running) break;
                            lastPts = pts;
                            _renderer.DrawNV12Data((IntPtr)_decoder.Nv12Data, _decoder.Width, _decoder.Height, _decoder.Width, _decoder.Height);
                            var presentResult = _renderer.Present(1);

                            if (presentResult.Failure)
                            {
                                int hr = presentResult.Code;
                                if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET)
                                {
                                    int reason = _renderer.Device.DeviceRemovedReason.Code;
                                    Log($"D3D device lost (0x{hr:X}), reason=0x{reason:X} — reattaching");
                                    try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} Device Lost Reason: 0x{reason:X}\n"); } catch { }
                                    DoReattach();
                                    if (!_running) break;
                                    gotFirstFrame = false;
                                    videoEnded = false;
                                    frameCount = 0;
                                    lastPts = 0;
                                    clock.Reset(0);
                                    continue;
                                }
                            }

                            frameCount++;
                            if (frameCount % 300 == 0)
                                Log($"Frame {frameCount}");
                        }
                        else if (!gotFirstFrame) break;
                        else if (!videoEnded)
                        {
                            Log("Video ended — looping");
                            _decoder.SeekToStart();
                            videoEnded = false;
                        }

                        loopIterations++;
                    }
                    catch (SharpGenException ex) when (ex.ResultCode.Code == DXGI_ERROR_DEVICE_REMOVED || ex.ResultCode.Code == DXGI_ERROR_DEVICE_RESET)
                    {
                        Log($"D3D Device Loss Exception (0x{ex.ResultCode.Code:X}) — reattaching");
                        DoReattach();
                        gotFirstFrame = false;
                        videoEnded = false;
                        frameCount = 0;
                        lastPts = 0;
                        clock.Reset(0);
                    }
                    catch (Exception ex)
                    {
                        Log($"Render Loop Error: [{ex.GetType().Name}] {ex.Message}");
                        Thread.Sleep(1000);
                    }
                }

                Log("Render loop exited");
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _crashCount);
                Log($"Engine CRASH #{_crashCount}: {ex.GetType().Name}: {ex.Message}");
                crashedThisRun = true;
            }
            finally
            {
                _running = false;
                Cleanup();
                Stopped?.Invoke();
                if (crashedThisRun)
                    Crashed?.Invoke();
            }
        }

        private bool InitializeDesktopWallpaper()
        {
            // Wait for Explorer (Progman)
            while (FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Progman", null) == IntPtr.Zero)
            {
                if (!_running) return false;
                Thread.Sleep(100);
            }

            IntPtr host = LiveWallpaper.Core.Utils.WorkerWManager.GetWallpaperHost();
            for (int i = 0; i < 50; i++)
            {
                if (host != IntPtr.Zero) break;
                if (!_running) return false;
                Thread.Sleep(100);
                host = LiveWallpaper.Core.Utils.WorkerWManager.GetWallpaperHost();
            }

            if (host == IntPtr.Zero)
            {
                Log("Desktop Host not found after 5s retry");
                return false;
            }

            Log($"Host: 0x{host:X}");

            // Create window as top-level first (FlipSequential requires top-level for swapchain)
            _nativeWindow = new LiveWallpaper.Core.Utils.NativeWindow(_screenWidth, _screenHeight, IntPtr.Zero);
            Log($"Window: 0x{_nativeWindow.Handle:X}");

            // Create swapchain while window is still top-level (required by FlipSequential)
            _renderer = new DirectXRenderer(_screenWidth, _screenHeight, _nativeWindow.Handle);
            Log("Renderer created");

            // Now reparent to desktop host and place below DefView
            _nativeWindow.Reparent(host);
            IntPtr defView = FindWindowEx(host, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (defView != IntPtr.Zero)
            {
                SetWindowPos(_nativeWindow.Handle, defView, 0, 0, _screenWidth, _screenHeight, SWP_NOACTIVATE);
                Log("Placed below DefView");
            }
            else
            {
                SetWindowPos(_nativeWindow.Handle, HWND_BOTTOM, 0, 0, _screenWidth, _screenHeight, SWP_NOACTIVATE);
                Log("Placed at bottom (no DefView found)");
            }
            SetLayeredWindowAttributes(_nativeWindow.Handle, 0, 255, LWA_ALPHA);
            Log("Attached to host (layered)");

            Exception lastDecodeEx = null;
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    _decoder?.Dispose();
                    _decoder = new FFmpegDecoder();
                    _decoder.Initialize(_videoFile);
                    lastDecodeEx = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastDecodeEx = ex;
                    _decoder?.Dispose();
                    _decoder = null;
                    Thread.Sleep(500);
                }
            }
            if (lastDecodeEx != null)
            {
                Log($"Failed to initialize decoder after 10 retries: [{lastDecodeEx.GetType().Name}] {lastDecodeEx.Message}");
                return false;
            }
            Log($"Decoding: {Path.GetFileName(_videoFile)} ({_decoder.Width}x{_decoder.Height})");

            _monitor = new DesktopMonitor(_nativeWindow.Handle, OnDesktopHierarchyChanged);
            Log("DesktopMonitor started");

            return true;
        }

        private void OnDesktopHierarchyChanged()
        {
            _reattachPending = true;
        }

        private static bool IsOnBattery()
        {
            try
            {
                return GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when the foreground window fully covers the primary screen
        /// (fullscreen game/video, borderless fullscreen, maximized with hidden
        /// taskbar). Shell/desktop windows never count as cover.
        /// </summary>
        private bool IsDesktopCovered()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;
                if (_nativeWindow != null && fg == _nativeWindow.Handle) return false;

                var sb = new System.Text.StringBuilder(64);
                GetClassName(fg, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd")
                    return false;

                if (!GetWindowRect(fg, out RECT r)) return false;
                return r.Left <= 0 && r.Top <= 0 && r.Right >= _screenWidth && r.Bottom >= _screenHeight;
            }
            catch
            {
                return false;
            }
        }

        private void DoReattach()
        {
            Log("Reattaching wallpaper...");

            try
            {
                // Explorer may still be restarting — retry the host lookup for up to
                // 10s instead of stopping on the first miss.
                IntPtr host = IntPtr.Zero;
                for (int i = 0; i < 100; i++)
                {
                    if (!_running) return;
                    host = LiveWallpaper.Core.Utils.WorkerWManager.GetWallpaperHost();
                    if (host != IntPtr.Zero) break;
                    Thread.Sleep(100);
                }
                if (host == IntPtr.Zero)
                {
                    Log("Reattach: Host not found after 10s — stopping");
                    _running = false;
                    return;
                }

                Result deviceStatus = _renderer.CheckDeviceStatus();
                bool deviceLost = deviceStatus.Failure;
                // A destroyed window (Explorer restart) needs the full path even when
                // the D3D device itself is still perfectly healthy.
                bool windowDead = _nativeWindow == null || !IsWindow(_nativeWindow.Handle);

                if (deviceLost || windowDead)
                {
                    Log(deviceLost ? "Reattach: device lost — full recreation"
                                   : "Reattach: window destroyed — full recreation");
                    _decoder?.Dispose();
                    _decoder = null;
                    _renderer?.Dispose();
                    _renderer = null;
                    _nativeWindow?.Dispose();
                    _nativeWindow = null;

                    _nativeWindow = new LiveWallpaper.Core.Utils.NativeWindow(_screenWidth, _screenHeight, IntPtr.Zero);

                    _renderer = new DirectXRenderer(_screenWidth, _screenHeight, _nativeWindow.Handle);
                    _nativeWindow.Reparent(host);
                    Log("Reattach: new renderer created");

                    _decoder = new FFmpegDecoder();
                    _decoder.Initialize(_videoFile);
                    Log("Reattach: new decoder initialized");

                    _monitor?.Dispose();
                    _monitor = new DesktopMonitor(_nativeWindow.Handle, OnDesktopHierarchyChanged);
                }
                else
                {
                    Log("Reattach: device OK — reparenting only");

                    _nativeWindow.Reparent(host);

                    bool swapChainRecreated = _renderer.RecreateSwapChain(_nativeWindow.Handle, _screenWidth, _screenHeight);
                    if (!swapChainRecreated)
                    {
                        Log("Reattach: swapchain recreation failed — full restart");
                        _decoder?.Dispose();
                        _decoder = null;
                        _renderer?.Dispose();
                        _renderer = null;
                        _nativeWindow?.Dispose();
                        _nativeWindow = null;

                        _nativeWindow = new LiveWallpaper.Core.Utils.NativeWindow(_screenWidth, _screenHeight, IntPtr.Zero);

                        _renderer = new DirectXRenderer(_screenWidth, _screenHeight, _nativeWindow.Handle);
                        _nativeWindow.Reparent(host);
                        _decoder = new FFmpegDecoder();
                        _decoder.Initialize(_videoFile);

                        _monitor?.Dispose();
                        _monitor = new DesktopMonitor(_nativeWindow.Handle, OnDesktopHierarchyChanged);
                    }
                }

                if (_nativeWindow != null)
                {
                    IntPtr defView = FindWindowEx(host, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (defView != IntPtr.Zero)
                        SetWindowPos(_nativeWindow.Handle, defView, 0, 0, _screenWidth, _screenHeight, SWP_NOACTIVATE);
                    else
                        SetWindowPos(_nativeWindow.Handle, HWND_BOTTOM, 0, 0, _screenWidth, _screenHeight, SWP_NOACTIVATE);
                    SetLayeredWindowAttributes(_nativeWindow.Handle, 0, 255, LWA_ALPHA);
                }

                Log("Reattach complete (layered)");
            }
            catch (Exception ex)
            {
                Log($"Reattach failed: {ex.GetType().Name}: {ex.Message}");
                Interlocked.Increment(ref _crashCount);
                _running = false;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
