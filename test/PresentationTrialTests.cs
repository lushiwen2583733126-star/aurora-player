// SPDX-License-Identifier: GPL-3.0-or-later
using System;
namespace Aurora
{
    static class PresentationTrialTests
    {
        static int checks;
        static void Check(bool ok,string message){if(!ok)throw new InvalidOperationException(message);checks++;}
        static Guard Run(double gpu,double? av,int decode,bool motion)
        {
            var g=new Guard();g.Reset(0);
            for(int i=0;i<3;i++)
            {
                var h=new Health{Time=3+i*2,Position=3+i*2,Speed=1,Expected=30,OutputFps=26,GpuMs=gpu,
                   Drops=i*9,DecoderDrops=i*decode,AvSync=av,Focused=true,Interpolating=motion,Generates=i*50};
                var f=g.Sample(h);if(i==2)Check(f==Fault.Overload,"genuine output loss remains an overload");
            }
            return g;
        }
        public static int Run()
        {
            Check(Run(8,.001,0,false).PresentationLimited,"observed low GPU cost with sustained VO loss");
            Check(!Run(32,.001,0,false).PresentationLimited,"actual GPU overload must still reduce");
            Check(!Run(8,.2,0,false).PresentationLimited,"large AV drift is not a presenter-only signal");
            Check(!Run(8,null,0,false).PresentationLimited,"missing sync evidence");
            Check(!Run(8,.001,1,false).PresentationLimited,"decoder loss excluded");
            Check(!Run(8,.001,0,true).PresentationLimited,"do not mask motion generation failures");
            var p=new PresentationTrial();var hi=new Limits();
            Check(p.Start(hi,4.5) && !p.Start(hi,4),"one quality trial");
            var lo=hi.TrialCopy();lo.Reduce(new Plan{Route=Route.Art});Check(lo.Light && !hi.Light,"quality snapshot");
            Check(!p.Measure(4,1,0,true).HasValue && !p.Measure(10,15,0,true).HasValue,"must observe a full interval");
            Check(!p.Measure(11,18,0,false).HasValue && !p.Measure(17,36,0,true).HasValue,"pause does not count");
            Check(!p.Measure(26,55,1,true).HasValue && p.Measure(40,111,1,true)==4,"measure after seek only");
            Check(p.Complete(4,true)==hi && p.HoldQuality && !p.Comparing,"unchanged loss restores quality");
            var q=new PresentationTrial();q.Start(hi,4);Check(q.Complete(1,true)==null && !q.HoldQuality,"genuine lower-tier gain retained");
            var r=new PresentationTrial();r.Start(hi,4);r.Cancel();Check(!r.Comparing && !r.HoldQuality,"new real pressure is not ignored");
            return checks;
        }
    }
}
