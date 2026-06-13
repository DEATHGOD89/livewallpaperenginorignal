using System;
using System.Runtime.InteropServices;
using System.Threading;
using LiveWallpaper.Core.Utils;

namespace LiveWallpaper.Core
{
    public class DesktopMonitor : IDisposable
    {
        private readonly IntPtr _wallpaperHwnd;
        private readonly Action _reattachAndRecover;
        private Timer _watchdogTimer;
        private bool _disposed;

        public DesktopMonitor(IntPtr wallpaperHwnd, Action reattachAndRecover)
        {
            _wallpaperHwnd = wallpaperHwnd;
            _reattachAndRecover = reattachAndRecover;

            _watchdogTimer = new Timer(WatchdogCallback, null!, 2000, 2000);
        }

        private void WatchdogCallback(object? state)
        {
            if (_disposed) return;

            // 1. Is our window still valid?
            if (!IsWindow(_wallpaperHwnd))
            {
                _reattachAndRecover?.Invoke();
                return;
            }

            // 2. Is the parent still valid?
            IntPtr parent = GetParent(_wallpaperHwnd);
            if (parent == IntPtr.Zero || !IsWindow(parent))
            {
                _reattachAndRecover?.Invoke();
                return;
            }

            // 3. Does SHELLDLL_DefView still exist via our dual-mode strategy?
            var host = WorkerWManager.FindDesktopHost();
            if (host.mode == WorkerWManager.WindowMode.Unknown || host.defView == IntPtr.Zero)
            {
                _reattachAndRecover?.Invoke();
            }
        }

        public void ReattachImmediately()
        {
            _reattachAndRecover?.Invoke();
        }

        public void Dispose()
        {
            _disposed = true;
            _watchdogTimer?.Dispose();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);
    }
}
