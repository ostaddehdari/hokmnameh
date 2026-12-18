using System;
using System.Collections.Generic;
namespace Hokmnameh.Unity
{
    [Serializable] internal sealed class QaFrameMeasurement
    {
        public int targetFps, measuredFrames;
        public double measuredSeconds, p95FrameMs;
    }
    internal enum QaFrameSampleStatus { Pending, Complete, Invalid }
    // No Unity calls or personal data; exact sampler is used by the QA-only UI
    // and deterministic headless tests. A target is not a measured FPS claim.
    #pragma warning disable CS8632
    internal sealed class QaFrameSampler
    {
        private readonly List<double> frames=new List<double>(4096);
        private double start, last;
        private int target;
        internal bool Begin(int fps,double now)
        {
            Cancel();
            if((fps!=30&&fps!=60)||!Finite(now)||now<0)return false;
            target=fps;start=last=now;return true;
        }
        internal void Cancel(){target=0;frames.Clear();}
        internal QaFrameSampleStatus Tick(double now,bool foreground,out QaFrameMeasurement? result)
        {
            result=null;
            if(target==0||!foreground||!Finite(now)||now<=last||now-start>121)
            {Cancel();return QaFrameSampleStatus.Invalid;}
            double elapsed=now-start;
            if(last-start>=1d)frames.Add((now-last)*1000d);
            last=now;
            if(frames.Count>=18000&&elapsed<31d){Cancel();return QaFrameSampleStatus.Invalid;}
            if(elapsed<31d)return QaFrameSampleStatus.Pending;
            if(frames.Count==0){Cancel();return QaFrameSampleStatus.Invalid;}
            frames.Sort();
            result=new QaFrameMeasurement{targetFps=target,measuredFrames=frames.Count,measuredSeconds=elapsed-1d,
                p95FrameMs=frames[(int)Math.Ceiling(frames.Count*.95)-1]};
            Cancel();return QaFrameSampleStatus.Complete;
        }
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
    }
    #pragma warning restore CS8632
}
