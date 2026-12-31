// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Aurora
{
    using Map=Dictionary<string,object>;

    // A conservative heuristic, not a genre classifier. It only sees a few statistics,
    // never a filename, URL, title or a frame. A result stays fixed for this video.
    public enum PictureKind { Unknown, Lines, Natural }

    sealed class ContentProbe
    {
        int width,height,attempts,lines,natural,usable;
        double next,requestedAt,lastPts=-100;
        bool outstanding,done;
        public PictureKind Kind { get; private set; }
        public int Samples { get { return usable; } }
        public static PictureKind Vote(Map frame)
        {
            if (frame==null || frame.Num("useful")<.32 || frame.Int("range")<52 || frame.Int("palette")<9 ||
                frame.Num("dark")>.78) return PictureKind.Unknown;
            double flat=frame.Num("flat"), soft=frame.Num("soft"), mid=frame.Num("mid"),
                hard=frame.Num("hard"), ridge=frame.Num("ridge"), fine=frame.Num("fine");
            // Older encodes may have noisy fills but still show thin, dark ridges
            // separating large regions. Require both that shape and high-contrast edges.
            if (ridge>.010 && hard>.055 && hard>.29*mid && soft>.27 && fine<.37)
                return PictureKind.Lines;
            if (soft>=.68 && flat>=.45 && (hard>=.007 || ridge>=.001) && fine<.165 &&
                (mid<.15 || hard>.13*mid || ridge>.008)) return PictureKind.Lines;
            if (flat<.47 && mid>.255 && fine>.112 && hard<.115 && ridge<.012 &&
                frame.Int("palette")>=35) return PictureKind.Natural;
            return PictureKind.Unknown;
        }
        public void Add(Map frame)
        {
            if (done || frame==null) return;
            double pts=frame.Num("pts",-1);
            if (pts<0 || Math.Abs(pts-lastPts)<.115) return;
            lastPts=pts;
            var vote=Vote(frame);
            if (vote==PictureKind.Lines) lines++;
            if (vote==PictureKind.Natural) natural++;
            if (vote!=PictureKind.Unknown) usable++;
            // Require independent frames. A single still or title card cannot enable RTX.
            if (lines>=2 && lines>=natural+2) { Kind=PictureKind.Lines; done=true; }
            else if (natural>=3 && natural>=lines+2) { Kind=PictureKind.Natural; done=true; }
            else if (usable>=6) done=true;
        }
        public async Task Observe(Mpv m,PlaybackSample sample,Preferences p,double now)
        {
            var s=sample.Input;
            if (!s.Ready || sample.Waiting || sample.End || s.Hdr || s.ColorUncertain || s.Interlaced ||
                s.Pixels>2560L*1440 || p.Scene!=Scene.Auto || m.Engine==Engine.Neural || m.Api=="basic") return;
            if (width!=s.Width || height!=s.Height)
            {
                width=s.Width; height=s.Height; done=outstanding=false; lines=natural=usable=attempts=0;
                lastPts=-100; next=0; Kind=PictureKind.Unknown;
            }
            if (outstanding)
            {
                var data=sample.Raw.Obj("user-data/aurora-content");
                if (data.Yes("unavailable")) done=true;
                if (data.Int("w")==width && data.Int("h")==height && data.Num("pts",-1)>=0 &&
                    Math.Abs(data.Num("pts")-lastPts)>=.115) Add(data);
                if (data!=null || now-requestedAt>1.25) outstanding=false;
            }
            if (!done && !outstanding && attempts>=9) done=true;
            if (!done && !outstanding && now>=next && sample.Pos>=0 && Math.Abs(sample.Pos-lastPts)>=.115 &&
                sample.Filter("AuroraVsr")==null && sample.Filter("AuroraVfg")==null)
            {
                requestedAt=now;
                attempts++;
                // A 16-second short otherwise spends most of its running time waiting for sample nine.
                bool shortClip=sample.Duration>0 && sample.Duration<60;
                next=now+(attempts<4 ? .30 : shortClip ? .50 : attempts<7 ? 1.35 : 3.5);
                outstanding=true;
                await m.Command("script-message","aurora-analyse");
            }
            s.Kind=Kind; s.Sampling=!done; s.Samples=usable;
        }
    }
}
