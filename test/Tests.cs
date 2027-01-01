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
        static void LibraryAndRouting()
        {
            var first=new Film{Path="alpha.mp4",Favorite=true,Viewed=3};
            var last=new Film{Path="beta.mp4",Position=7,Duration=15};
            var films=new[]{first,last};
            Assert(Shell.Query(films,0,0,"").First()==last,"reverse import order");
            Assert(Shell.Query(films,1,1,"").Single()==last,"resume filter");
            Assert(Shell.Query(films,2,0,"ALP").Single()==first,"favorite search");
            Assert(Json.Decode<Film>(Json.Encode(first)).Favorite,"favorite persists");
            last.Watched=true;
            Assert(Shell.Query(films,3,0,"").Single()==last && last.Resume()==7,"watch filter retains progress");
            Assert(Json.Decode<Film>(Json.Encode(last)).Watched,"watch state persists");
            var lib=new Library();
            var a=new Film{Path=@"D:\Series\Episode1.mp4"};
            var b=new Film{Path=@"D:\series\Episode2.mkv"};
            var c=new Film{Path=@"D:\Series\Bonus\Extras.mp4"};
            lib.DirectoryScenes[Library.FolderKey(a)]=Scene.Anime;
            Assert(lib.For(b).Scene==Scene.Anime && lib.For(c).Scene==Scene.Auto,"folder scope");
            Assert(Json.Decode<Library>(Json.Encode(lib)).For(a).Scene==Scene.Anime,"folder scene persists");
            b.Custom=new Preferences{Scene=Scene.Classic};
            Assert(lib.For(b).Scene==Scene.Classic && lib.Defaults.Scene==Scene.Auto,"custom overrides folder");
            Assert(Shell.SleepDeadline(1,15)==0 && Shell.SleepDeadline(0,15)==0,"EOF and off do not set timer");
            Assert(Shell.SleepDeadline(2,12)==912 && Shell.SleepDeadline(5,12)==5412,"timer offset");
            Assert(Mpv.Decoder(Engine.Neural,"d3d11",true)=="nvdec-copy","neural must use backed surfaces");
            Assert(Mpv.Decoder(Engine.Aurora,"vulkan",false)=="d3d11va-copy","normal Vulkan copy decoder");
            Assert(Mpv.Decoder(Engine.Aurora,"vulkan",true)=="nvdec,d3d11va-copy","optional direct with fallback");
            var pref=new Preferences{NeuralMode=1};
            var screen=new Surface{ViewW=1920,ViewH=1080,Width=1920,Height=1080};
            var video=new Source{Ready=true,Fps=24,Width=960,Height=540};
            Func<bool> wants=()=>NeuralPolicy.Wants(pref,video,screen,new Limits());
            Assert(!wants(),"unknown stays standard");
            video.Kind=PictureKind.Lines;Assert(!wants(),"line art stays standard");
            video.Kind=PictureKind.Natural;Assert(wants(),"natural SDR eligible");
            video.Hdr=true;Assert(!wants(),"HDR stays standard");
            video.Hdr=false;video.Fps=60;Assert(!wants(),"high fps stays standard");
            video.Fps=24;pref.Scene=Scene.Film;pref.ManualShader=4;Assert(!wants(),"manual shader wins");
            var codec=Json.New();
            long sequence=995;
            var wire=Mpv.SampleRequest(ref sequence);
            long baseline=995;
            var original=String.Concat(PlaybackSample.Keys.Select(k=>codec.Serialize(new {command=new object[]{"get_property",k},request_id=++baseline})+"\n"));
            Assert(wire==original && sequence==baseline,"mpv batch and sequence identical");
            if(Environment.GetEnvironmentVariable("AURORA_BENCH")=="1"){
                var timer=System.Diagnostics.Stopwatch.StartNew();
                for(int i=0;i<1000;i++){
                    var text=new System.Text.StringBuilder();
                    foreach(var cmd in Mpv.SampleCommands)
                        text.Append(codec.Serialize(new {command=cmd,request_id=++baseline})).Append('\n');
                    GC.KeepAlive(text.ToString());
                }
                var old=timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                for(int i=0;i<1000;i++)GC.KeepAlive(Mpv.SampleRequest(ref sequence));
                Console.WriteLine("1000 sample batches ms {0:F2} -> {1:F2}",old,timer.Elapsed.TotalMilliseconds);
            }
        }
        static void Main()
        {
            LibraryAndRouting();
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
            checks+=UiChecks.Run();
            Console.WriteLine("PASS "+checks+" checks");
        }
    }
}
