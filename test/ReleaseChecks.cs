// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Text;
namespace Aurora
{
    static class ReleaseChecks
    {
        static int count;
        static void Check(bool ok,string label){if(!ok)throw new Exception(label);count++;}
        public static int Run()
        {
            count=0;
            var s=new Source{Ready=true,Width=1280,Height=720,Fps=30,Format="nv12"};
            var d=new Surface{Width=3840,Height=2160,ViewW=3840,ViewH=2160,Hz=160};
            var p=new Preferences{QualityFirst=false};var f=new Features{Vulkan=true,Gpu=true,Vsr=true,Vfg=true};
            var l=new Limits();
            Func<Plan> plan=()=>EnhancementPolicy.Decide(s,d,p,f,l);
            var probe=new ContentProbe();
            var sample=new Dictionary<string,object>{{"pts",0},{"useful",.91},{"palette",145},{"range",180},
                {"hard",.1},{"ridge",.025},{"mid",.23},{"fine",.17},{"flat",.36},{"soft",.52}};
            probe.Add(sample);probe.Add(sample);
            Check(probe.Kind==PictureKind.Unknown,"no duplicate vote");
            sample["pts"]=.8;probe.Add(sample);
            Check(probe.Kind==PictureKind.Lines,"line content");
            sample["dark"]=.95;
            Check(ContentProbe.Vote(sample)==PictureKind.Unknown,"black title card ignored");
            s.Sampling=true;Check(!plan().Enhanced,"no processing while sampling");s.Sampling=false;
            Check(plan().Route!=Route.Rtx,"no automatic VSR on unknown");
            s.Kind=PictureKind.Lines;Check(plan().Route==Route.Art && !plan().Ssim,"HD anime");
            s.Speed=2;Check(plan().Route==Route.Light,"balanced light at 60");
            p.QualityFirst=true;Check(plan().Route==Route.Art,"quality first 720p60 tries full model");
            s.Width=1920;s.Height=1080;s.Fps=60;s.Speed=1;
            Check(plan().Route==Route.Art,"quality first 1080p60 tries full model");
            l.Light=true;Check(plan().Route==Route.Light,"actual overload falls to light");
            l.Light=false;p.Scene=Scene.Film;Check(plan().Route==Route.Film,"quality first 1080p60 film trial");
            p.Scene=Scene.Auto;p.Motion=1;s.Fps=30;Check(plan().Multiplier==2,"quality-first auto motion caps 60");
            p.Motion=0;p.QualityFirst=false;s.Width=1280;s.Height=720;s.Fps=30;s.Speed=2;
            var portrait = new Plan { Route=Route.Rtx,Scale=2,TargetW=2160,TargetH=3840 };
            var portraitLimit = new Limits();portraitLimit.Reduce(portrait);
            Check(portraitLimit.ShortEdge==1440,"portrait RTX actually reduces one tier");
            Check(!Playback.VerificationDue(new Plan{Route=Route.Art},false,20,0) &&
                !Playback.VerificationDue(new Plan{Route=Route.Art},false,20,2) &&
                Playback.VerificationDue(new Plan{Route=Route.Art},false,20,4),"verification needs actual foreground playback");
            var qualityGuard=new Guard();qualityGuard.Reset(0);
            Func<double,int,Fault> mild=(t,n)=>qualityGuard.Sample(new Health{Time=t,Position=t,Speed=1,Expected=60,OutputFps=60,GpuMs=16.4,Drops=n,Focused=true});
            Check(mild(3,0)==Fault.None && mild(5,2)==Fault.None && mild(7,4)==Fault.None,"near deadline but native fps stable: no premature downgrade");
            s.Speed=1;s.Width=640;s.Height=480;s.Fps=24;
            Check(plan().Route==Route.Classic && Math.Abs(plan().Scale-4.5)<.001,"4:3 animation");
            p.Scene=Scene.Clean;Check(plan().Route==Route.Clean && Renderer.Shaders(plan()).All(File.Exists),"clean shader");
            p.Scene=Scene.Film;s.Width=1920;s.Height=1080;d.ViewW=2400;d.ViewH=1350;
            Check(plan().Route==Route.Film && plan().Ssim,"manual film 1.25x downscale");
            p.Scene=Scene.Anime;Check(!plan().Enhanced,"anime gate");
            d.ViewW=3840;d.ViewH=2160;p.Scene=Scene.Auto;s.Kind=PictureKind.Natural;
            Check(plan().Route==Route.Rtx && plan().Scale==2,"natural RTX");
            s.Format="p010";Check(plan().Route!=Route.Rtx,"preserve ten bit");
            s.Format="yuv444p";Check(plan().Route!=Route.Rtx,"preserve full chroma");
            s.Format="nv12";p.TrueHdr=true;f.HasHdr=f.TargetHdr=d.Hdr=true;
            Check(!plan().Hdr,"HDR output unknown");d.HdrKnown=true;Check(plan().Hdr,"HDR signal");
            s.Hdr=true;Check(!plan().Enhanced,"HDR input");s.Hdr=false;p.TrueHdr=false;
            s.Fps=60;s.Width=2560;s.Height=1440;
            Check(plan().FastOutput && plan().Route==Route.Resample,"1440p60 budget");
            p.Scene=Scene.Vsr;Check(plan().Route==Route.Rtx && Renderer.ApiFor(plan(),new Probe{Vulkan=true},"vulkan")=="d3d11","manual vsr");
            p.Scene=Scene.Auto;s.Width=3840;s.Height=2160;
            Check(plan().Route==Route.Direct && plan().FastOutput,"UHD direct presentation");
            f.Vulkan=false;Check(!plan().FastOutput,"no Vulkan");
            var ids=new HashSet<IPAddress>();
            var fake=new[]{IPAddress.Parse("198.18.50.23")};
            Check(StreamRelay.AddressesAllowed(new Uri("https://media.example.org/a"),fake,true,ids),"TUN HTTPS");
            Check(!StreamRelay.AddressesAllowed(new Uri("https://media.example.org/a"),fake,false,ids),"no TUN");
            Check(!StreamRelay.AddressesAllowed(new Uri("http://media.example.org/a"),fake,true,ids),"plaintext refused");
            Check(!StreamRelay.AddressesAllowed(new Uri("https://198.18.50.23/a"),fake,true,ids),"literal refused");
            ids.Add(fake[0]);Check(!StreamRelay.AddressesAllowed(new Uri("https://media.example.org/a"),fake,true,ids),"own address refused");
            string marker=Guid.NewGuid().ToString("N");
            string link="https://media.example.org/sample.mp4?test="+marker;
            using(var ms=new MemoryStream(Encoding.UTF8.GetBytes(link+"\r\n")))
                Check(CaptureInbox.ReadLine(ms)==link,"stdin line");
            var state=new Library();
            using(var net=new NetworkMedia(CatStream.Parse(link),new StreamRelay()))
            {
                var media=state.RemoteFilm(net,"");media.Position=17;media.Duration=90;
                media.Custom.Scene=Scene.Classic;
                state.RememberNetwork(media);
                Check(state.Defaults.Scene==Scene.Auto,"network settings isolated");
                Check(state.NetworkPositions==null && state.RemoteFilm(net,"").Resume()==17,"memory only");
                var named=state.RemoteFilm(net,"private-alias");named.Position=24;named.Duration=90;
                state.RememberNetwork(named);state.Films.Add(named);
                var file=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
                try
                {
                    state.Save(file);
                    var text=File.ReadAllText(file);string note;
                    Check(!text.Contains(marker)&&!text.Contains("private-alias")&&!text.Contains("example.org")&&!text.Contains("127.0.0.1"),"no URLs and aliases on disk");
                    var saved=Library.Load(file,out note);
                    Check(saved.Films.Count==0 && saved.RemoteFilm(net,"").Resume()==0,"no accidental history");
                    Check(saved.RemoteFilm(net,"private-alias").Resume()==24 && saved.RemoteFilm(net,"other").Resume()==0,"explicit alias only");
                }finally{if(File.Exists(file))File.Delete(file);}
            }
            return count;
        }
    }
}
