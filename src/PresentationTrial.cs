// SPDX-License-Identifier: GPL-3.0-or-later
using System;
namespace Aurora
{
    // One measured, reversible lower-quality trial per
    // film/settings choice. A lower tier is not an improvement by itself.
    sealed class PresentationTrial
    {
        bool compared;
        Limits high;
        double baseline;
        double rateFrom=-1;
        int initialDrops, initialSeek;
        public bool HoldQuality { get; private set; }
        public bool Comparing { get { return high!=null; } }
        public bool Start(Limits current,double droppedPerSecond)
        {
            if(compared || droppedPerSecond<=0 || current==null)return false;
            compared=true;high=current;baseline=droppedPerSecond;return true;
        }
        // Continuous wall-clock loss, not one noisy instant. Ignore warm-up,
        // pauses, seeks, counter changes and time while the window is not active.
        public double? Measure(double now,int drops,int seek,bool valid)
        {
            if(!valid){rateFrom=-1;return null;}
            if(rateFrom<0 || drops<initialDrops || seek!=initialSeek || now<rateFrom)
            {rateFrom=now;initialDrops=drops;initialSeek=seek;return null;}
            if(now-rateFrom<12)return null;
            return (drops-initialDrops)/(now-rateFrom);
        }
        public void Cancel(){ high=null; }
        public Limits Complete(double droppedPerSecond,bool presenterLimited)
        {
            var original=high;high=null;
            if(original==null || !presenterLimited || droppedPerSecond<baseline*.75)return null;
            HoldQuality=true;return original;
        }
    }
}
