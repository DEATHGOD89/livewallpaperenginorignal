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

        public void WaitForNextFrame(double pts)
        {
            double currentPts = _clock.GetCurrentPts();
            double sleepMs = (pts - currentPts) * 1000;
            if (sleepMs > 0)
            {
                Thread.Sleep((int)sleepMs);
            }
        }
    }
}
