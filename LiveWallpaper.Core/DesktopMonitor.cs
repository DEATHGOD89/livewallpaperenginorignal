using System;

namespace LiveWallpaper.Core
{
    public class DesktopMonitor : IDisposable
    {
        public DesktopMonitor(IntPtr wallpaperHwnd, Action reattachAndRecover)
        {
            // Intentionally empty. Timer-based WorkerW polling was disabled because
            // it caused infinite reattach loops (WorkerW handles legitimately change
            // while the window is stable). The watchdog now lives in
            // WallpaperEngine.RenderLoop: an IsWindow() check on OUR OWN window every
            // 2s — it only fires when the desktop hierarchy really broke
            // (e.g. Explorer restart), which is a reliable signal.
        }

        public void Dispose() { }
    }
}
