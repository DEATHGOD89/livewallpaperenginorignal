using System;
using System.Threading;

namespace LiveWallpaper.Core.Video
{
    public class FrameScheduler
    {
        private readonly VideoClock _clock;

        public FrameScheduler(VideoClock clock)
        {
            _clock = clock;
        }

        public void WaitForNextFrame(double pts) => WaitForNextFrame(pts, null);

        /// <summary>
        /// Sleeps until the wall clock reaches the frame's PTS.
        /// Sleeps in ≤100ms chunks so Stop() never blocks the caller for long, and
        /// caps the total wait at 5s so a single corrupt/jumping PTS can never
        /// freeze the wallpaper (the old unbounded Thread.Sleep could stall for
        /// minutes and hang the tray UI on Stop).
        /// </summary>
        public void WaitForNextFrame(double pts, Func<bool>? cancelled)
        {
            const int ChunkMs = 100;
            const double MaxTotalMs = 5000;

            double waited = 0;
            while (waited < MaxTotalMs)
            {
                if (cancelled != null && cancelled()) return;

                double remainingMs = (pts - _clock.GetCurrentPts()) * 1000;
                if (remainingMs <= 0) return;

                int sleep = (int)Math.Min(remainingMs, ChunkMs);
                if (sleep < 1) sleep = 1;
                Thread.Sleep(sleep);
                waited += sleep;
            }
        }
    }
}
