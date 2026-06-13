using System;
using System.Diagnostics;

namespace LiveWallpaper.Core.Video
{
    public class VideoClock
    {
        private long _startTimeTicks;
        private double _startPtsSeconds;

        public void Start(double firstPtsSeconds)
        {
            _startTimeTicks = Stopwatch.GetTimestamp();
            _startPtsSeconds = firstPtsSeconds;
        }

        public double GetCurrentPts()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSeconds = (now - _startTimeTicks) / (double)Stopwatch.Frequency;
            return _startPtsSeconds + elapsedSeconds;
        }

        public void Reset(double newPts = 0)
        {
            Start(newPts);
        }
    }
}
