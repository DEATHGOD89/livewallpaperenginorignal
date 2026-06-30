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

        public event Action Stopped;
        public event Action<string> LogMessage;
        public event Action Crashed;

        public WallpaperEngine(string logFile)
        {
            _logFile = logFile;
        }

        public void Start(string videoFile)
        {
            if (_running) return;
            
            // If the old thread is still shutting down, wait for it
            _renderThread?.Join();
            
            _videoFile = videoFile;
            _running = true;
            _crashCount = 0; // Reset crash count on manual start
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

                int loopIterations = 0;
                while (_running)
                {
                    try
                    {
                        if (!_running) break;
                        _nativeWindow.ProcessMessages();

                        if (_reattachPending)
                        {
                            _reattachPending = false;
                            DoReattach();
                            if (!_running) break;
                            gotFirstFrame = false;
                            videoEnded = false;
                            frameCount = 0;
                            clock.Reset(0);
                        }

                        if (!videoEnded && _decoder.TryGetNextFrame(out double pts))
                        {
                            if (!gotFirstFrame) 
                            { 
                                Log("First frame"); 
                                gotFirstFrame = true;
                                clock.Start(pts);
                            }
                            if (pts < clock.GetCurrentPts() - 1.0) clock.Reset(pts);
                            scheduler.WaitForNextFrame(pts);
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

        private void DoReattach()
        {
            Log("Reattaching wallpaper...");

            try
            {
                IntPtr host = LiveWallpaper.Core.Utils.WorkerWManager.GetWallpaperHost();
                if (host == IntPtr.Zero)
                {
                    Log("Reattach: Host not found — stopping");
                    _running = false;
                    return;
                }

                Result deviceStatus = _renderer.CheckDeviceStatus();
                bool deviceLost = deviceStatus.Failure;

                if (deviceLost)
                {
                    Log("Reattach: device lost — full recreation");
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
