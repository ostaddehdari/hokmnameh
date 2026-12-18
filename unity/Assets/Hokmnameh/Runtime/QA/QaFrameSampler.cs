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
    // Same geometry contract as S06 sidecar shape verifier; unknown DPI
    // remains explicit zero, not a guessed density. No Unity APIs.
    internal readonly struct QaGeometrySnapshot
    {
        private readonly int width,height;
        private readonly float left,bottom,right,top,dpi;
        internal QaGeometrySnapshot(int width,int height,float left,float bottom,float right,float top,float dpi)
        {
            this.width=width;this.height=height;this.left=left;this.bottom=bottom;this.right=right;this.top=top;
            this.dpi=NormalizeDpi(dpi);
        }
        internal static float NormalizeDpi(float raw)=>float.IsNaN(raw)||float.IsInfinity(raw)||raw<0?0:raw;
        internal bool Valid=>width>=1&&width<=16384&&height>=1&&height<=16384&&
            left>=0&&right<=width&&right>left&&bottom>=0&&top<=height&&top>bottom&&dpi>=0&&dpi<=5000;
        internal bool Matches(QaGeometrySnapshot other)=>Valid&&other.Valid&&width==other.width&&height==other.height&&
            left==other.left&&bottom==other.bottom&&right==other.right&&top==other.top&&dpi==other.dpi;
    }
    // Sticky observed-battery validity for a physical QA capture. Sampling
    // at a bounded cadence is not proof of continuous charging state; an
    // independent reviewer still confirms the unplugged device.
    internal sealed class QaBatteryEvidenceFence
    {
        private double last;
        internal bool Valid{get;private set;}
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
        private static bool Usable(double now,bool discharging,float percent)=>
            Finite(now)&&now>=0&&discharging&&!float.IsNaN(percent)&&!float.IsInfinity(percent)&&percent>=0&&percent<=100;
        internal bool Begin(double now,bool discharging,float percent)
        {Reset();Valid=Usable(now,discharging,percent);last=now;return Valid;}
        internal bool Due(double now)=>Valid&&(!Finite(now)||now<last||now-last>=1d);
        internal bool Observe(double now,bool discharging,float percent)
        {
            if(!Valid||!Usable(now,discharging,percent)||now<last){Invalidate();return false;}
            last=now;return true;
        }
        internal void Invalidate()=>Valid=false;
        internal void Reset(){Valid=false;last=0;}
    }
    // No Unity calls or personal data; exact sampler is used by the QA-only UI
    // and deterministic headless tests. A target is not a measured FPS claim.
    #pragma warning disable CS8632
    internal sealed class QaFrameSampler
    {
        private readonly List<double> frames=new List<double>(4096);
        private double start, last, sampleStart=double.NaN;
        private int target;
        internal bool Begin(int fps,double now)
        {
            Cancel();
            if((fps!=30&&fps!=60)||!Finite(now)||now<0)return false;
            target=fps;start=last=now;return true;
        }
        internal void Cancel(){target=0;sampleStart=double.NaN;frames.Clear();}
        internal QaFrameSampleStatus Tick(double now,bool foreground,out QaFrameMeasurement? result)
        {
            result=null;
            if(target==0||!foreground||!Finite(now)||now<=last||now-start>121)
            {Cancel();return QaFrameSampleStatus.Invalid;}
            // Start a measurement at the first actual frame boundary after
            // warmup. A stalled frame crossing the cutoff is excluded in its
            // entirety; never count unsampled warmup time as measured time.
            if(double.IsNaN(sampleStart))
            {
                last=now;
                if(now-start>=1d)sampleStart=now;
                return QaFrameSampleStatus.Pending;
            }
            frames.Add((now-last)*1000d);
            last=now;
            double measured=now-sampleStart;
            if(frames.Count>18000||(frames.Count==18000&&measured<30d))
            {Cancel();return QaFrameSampleStatus.Invalid;}
            if(measured<30d)return QaFrameSampleStatus.Pending;
            frames.Sort();
            result=new QaFrameMeasurement{targetFps=target,measuredFrames=frames.Count,measuredSeconds=measured,
                p95FrameMs=frames[(int)Math.Ceiling(frames.Count*.95)-1]};
            Cancel();return QaFrameSampleStatus.Complete;
        }
        private static bool Finite(double value)=>!double.IsNaN(value)&&!double.IsInfinity(value);
    }
    #pragma warning restore CS8632
}
