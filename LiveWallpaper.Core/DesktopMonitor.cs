using System;

namespace LiveWallpaper.Core
{
    public class DesktopMonitor : IDisposable
    {
        public DesktopMonitor(IntPtr wallpaperHwnd, Action reattachAndRecover)
        {
            // Reserved for future watchdog use.
            // Timer-based polling was disabled because it caused infinite reattach loops
            // when WorkerW handle changed between polls while the window was stable.
        }

        public void Dispose() { }
    }
}
