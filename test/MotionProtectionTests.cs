// SPDX-License-Identifier: GPL-3.0-or-later
using System;
namespace Aurora
{
    static class MotionProtectionTests
    {
        public static int Run()
        {
            int checks=0;
            Action<bool,string> check=(ok,name)=>{if(!ok)throw new Exception("Motion protection: "+name);checks++;};
            var s=new Source {Ready=true, Width=1920, Height=1080, Fps=24,
                              Kind=PictureKind.Natural, Samples=3, Format="nv12"};
            var d=new Surface {Width=3840, Height=2160, ViewW=3840, ViewH=2160, Hz=160};
            var f=new Features{Gpu=true,Vulkan=true,Vsr=true,Vfg=true};
            var o=new Preferences{Scene=Scene.Auto,Motion=4};
            var l=new Limits();
            Func<Plan> plan=()=>EnhancementPolicy.Decide(s,d,o,f,l);
            check(plan().Route==Route.Motion && plan().Multiplier==4,"initial 4x");
            l.Reduce(plan());
            check(plan().Multiplier==2 && l.Motion==2 && !l.CanRecover,"first overload downgrades, no auto motion retry");
            check(plan().Reason.Contains("补帧降到 2×"),"communicate downgrade");
            d.Hz=60;check(plan().Multiplier==2,"lower refresh follows safe tier");
            d.Hz=160;check(plan().Multiplier==2,"refresh change does not clear failed tier");
            l.ReduceMotion(plan(),"未检测到持续生成");
            check(plan().Route==Route.Rtx && l.Motion==0 && !l.CanRecover,"stalled 2x stops motion, preserves standard quality");
            check(plan().Reason.Contains("未检测到持续生成")&&plan().Reason.Contains("暂停补帧"),"communicate stop");
            l.Recover();check(l.Motion==0,"stable ordinary render cannot restore motion");
            l.Reduce(plan());
            check(l.CanRecover && plan().Reason.Contains("暂停补帧"),"ordinary quality fallback keeps the motion stop reason");
            l.Recover();
            check(l.Motion==0 && !l.CanRecover && plan().Route==Route.Rtx,"quality retry remains bounded and does not restore motion");
            check(o.Motion==4,"user preference never modified");
            l=new Limits();
            l.ReduceMotion(plan(),"增强启动失败");
            check(plan().Multiplier==2,"recoverable initialization error also tries next tier");
            l.ReduceMotion(plan(),"未能核验");
            check(plan().Multiplier==1 && l.Motion==0,"verification error at 2x stops");
            l.ReduceMotion(new Plan{Route=Route.Motion,Multiplier=4},"过期的失败通知");
            check(l.Motion==0,"late failure cannot increase the cap");
            l=new Limits();
            l.ReduceMotion(plan(),"渲染器不可用",false);
            check(plan().Route!=Route.Motion && l.Motion==0,"unavailable shared renderer stops directly");
            l=new Limits();check(plan().Multiplier==4,"explicit new limits can retry");
            o.Motion=2;l.Reduce(plan());
            check(l.Motion==0 && plan().Route!=Route.Motion,"requested 2x never escalates to 4x");
            o.Motion=0;l=new Limits();o.Scene=Scene.Anime;s.Width=1280;s.Height=720;s.Fps=30;
            check(plan().Route==Route.Art && plan().RestoreLines,"RC2 720p quality path retained");
            o.Scene=Scene.Classic;s.Width=640;s.Height=480;s.Fps=24;
            check(plan().Route==Route.Classic && !plan().RestoreLines,"480p old-anime special path retained");
            // Existing thresholds are not relaxed. At observed ~30 fps and
            // normal clock progression, 96-in and 48-in both overload.
            foreach(int rate in new[]{96,48})
            {
                var guard=new Guard();guard.Reset(0);
                Func<double,int,int,Fault> sample=(time,drops,gen)=>guard.Sample(new Health{
                    Time=time,Position=time,Speed=1,Drops=drops,Expected=rate,OutputFps=29,GpuMs=1.6,
                    Generates=gen,Focused=true,Interpolating=true
                });
                check(sample(3,0,100)==Fault.None,"sample starts after warm-up");
                check(sample(5,(rate-30)*2,140)==Fault.None,"first overloaded window");
                check(sample(7,(rate-30)*4,180)==Fault.Overload,"sustained presentation loss at "+rate+" fps");
            }
            return checks;
        }
    }
}