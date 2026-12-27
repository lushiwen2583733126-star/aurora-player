// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
namespace Aurora
{
    static class Tests
    {
        static int checks;
        static void Assert(bool condition,string test)
        {
            if (!condition) throw new Exception(test);
            checks++;
        }
        static void Main()
        {
            var d=new Surface {Width=3840,Height=2160,Hz=160,Dpi=192};
            var p=new Preferences{QualityFirst=false};
            var f=new Features{Gpu=true,Vsr=true,Vulkan=true,Vfg=true};
            var l=new Limits();
            var s=new Source{Ready=true,Fps=24,Kind=PictureKind.Natural,Samples=3};
            Func<Plan> plan=()=>EnhancementPolicy.Decide(s,d,p,f,l);
            foreach(int h in new[]{480,720,1080,1440,2160})
            foreach(int t in new[]{1080,1440,2160})
            {
                d.ViewW=(int)Math.Round(t*16/9.0); d.ViewH=t;
                s.Height=h; s.Width=(int)Math.Round(h*16/9.0);
                var result=plan();
                Assert(result.Route==(t>h?Route.Rtx:Route.Direct),"UHD bypass");
                Assert(Math.Abs(result.Scale-Math.Max(1,t/(double)h))<.005,"scale");
            }
            s.Width=1280;s.Height=720;s.Rotation=90;
            Assert(Math.Abs(plan().Scale-1.6875)<.001,"rotation");
            s.Rotation=0;s.Width=720;s.Height=480;s.Par=8.0/9;
            Assert(plan().TargetW==2880 && plan().TargetH==2160,"non-square pixels");
            s.Par=1;s.Width=1920;s.Height=1080;s.CropWidth=1440;
            Assert(plan().TargetW==2880,"crop");
            s.CropWidth=0;
            s.Hdr=true;p.Motion=1;Assert(plan().Route==Route.Direct,"HDR");
            s.Hdr=false;s.ColorUncertain=true;Assert(plan().Route==Route.Direct,"wide gamut");
            s.ColorUncertain=false;
            foreach(int hz in new[]{60,120,160})
            foreach(int fps in new[]{24,30,60})
            foreach(int m in new[]{1,2,4})
            {
                d.Hz=hz; s.Fps=fps;p.Motion=m;
                var chosen=plan();
                int rate=m!=2&&fps*4<=hz?4:fps*2<=hz?2:1;
                Assert(chosen.Multiplier==rate,"frame budget");
                Assert(rate==1 || Renderer.Shaders(chosen).Length==0,"exclusive");
            }
            s.Speed=2;Assert(plan().Multiplier==1 && plan().Route==Route.Direct,"120fps cap");
            s.Speed=1;s.Fps=24;s.Width=3840;s.Height=2160;Assert(plan().Multiplier==2,"4k limit");
            s.Width=1920;s.Height=1080;p.Motion=0;
            f.Vsr=false; Assert(plan().Route==Route.Film,"no RTX");
            f.Vsr=true;p.Scene=Scene.Anime; Assert(plan().Route==Route.Art && Renderer.Shaders(plan()).All(File.Exists),"Anime");
            p.Scene=Scene.Classic;Assert(plan().Route==Route.Classic && Renderer.Shaders(plan()).All(File.Exists),"Classic");
            p.Scene=Scene.Original;Assert(!plan().Enhanced,"original");
            p.Scene=Scene.Auto;p.Manual=1.5;Assert(plan().TargetH==1620,"manual");p.Manual=0;
            l.Reduce(plan());Assert(plan().TargetH==1440,"fallback");l.Reduce(plan());Assert(!plan().Enhanced,"fallback 2");
            Assert(MotionPackage.CompatibleModel("NVIDIA GeForce RTX 5060")&&MotionPackage.RecentDriver("NVIDIA GeForce RTX 5060  ·  32.0.16.2147"),"driver");
            Assert(!MotionPackage.CompatibleModel("RTX 3070"),"generation");
            var guard=new Guard();guard.Reset(0);
            Func<double,int,bool,Fault> sample=(t,k,pause)=>guard.Sample(new Health{Time=t,Position=t,Speed=1,Drops=k,Expected=30,Focused=true,Interrupted=pause});
            Assert(sample(3,0,false)==Fault.None && sample(5,90,true)==Fault.None && sample(8,100,false)==Fault.None,"pause reset");
            Assert(sample(10,110,false)==Fault.None && sample(12,130,false)==Fault.Overload,"sustained drops");
            var state=new Library();state.Films.Add(new Film{Path="A.mp4",Position=7,Custom=new Preferences{Scene=Scene.Anime}});
            var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
            try
            {
                state.Save(file);string note;
                var x=Library.Load(file,out note);
                Assert(x.Films[0].Resume()==7 && x.For(x.Films[0]).Scene==Scene.Anime && x.Defaults.Scene==Scene.Auto,"persist");
            }
            finally { if(File.Exists(file))File.Delete(file); }
            checks+=NeuralTests.Run();
            checks+=StreamTests.Run();
            checks+=RelayTests.Run();
            checks+=RelayRecoveryTests.Run();
            checks+=ReleaseChecks.Run();
            checks+=MotionProtectionTests.Run();
            checks+=PresentationTrialTests.Run();
            checks+=DailyParityTests.Run();
            Console.WriteLine("PASS "+checks+" checks");
        }
    }
}
