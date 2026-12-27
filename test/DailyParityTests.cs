// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Input;

namespace Aurora
{
    static class DailyParityTests
    {
        static int checks;
        static void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException("DailyParity: "+label);
            checks++;
        }
        static bool Rejects<T>(Action call) where T:Exception
        {
            try { call(); return false; }
            catch(T) { return true; }
        }
        public static int Run()
        {
            checks=0;
            var p=new Preferences{Scene=Scene.Film,ManualShader=4};
            p.Normalize();
            Check(p.ManualShader==4,"manual FSRCNNX preference survives normalization");
            var s=new Source{Ready=true, Width=1280,Height=720,Fps=24,Format="nv12"};
            var d=new Surface{Width=3840,Height=2160,ViewW=1920,ViewH=1080,Hz=160};
            var f=new Features{Gpu=true,Vulkan=true,Vsr=true};
            Func<Plan> plan=()=>EnhancementPolicy.Decide(s,d,p,f,new Limits());
            var single=plan();
            Check(single.Route==Route.Film && single.ManualShader==4 && !single.Ssim &&
                Renderer.Shaders(single).Length==1 && Path.GetFileName(Renderer.Shaders(single)[0])=="FSRCNNX_x2_16-0-4-1.glsl",
                "Ctrl+4 selects single FSRCNNX and no auxiliary shaders");
            var film=new PlaybackSample(new Dictionary<string,object>{
                {"user-data/aurora-render",new Dictionary<string,object>{{"film",true}}},
                {"glsl-shaders",Renderer.Shaders(single)}
            },null);
            Check(film.Verified(single),"actual FSRCNNX pass with single configured shader is verified");
            p.ManualShader=0;
            var composite=plan();
            Check(composite.Route==Route.Film && composite.Ssim && Renderer.Shaders(composite).Length==3 &&
                composite.Key!=single.Key,"Ctrl+0 composite differs from Ctrl+4");
            film.Raw["glsl-shaders"]=Renderer.Shaders(composite);
            Check(!film.Verified(single),"composite renderer does not pass single-shader verification");
            film.Raw["glsl-shaders"]=Renderer.Shaders(single);
            film.Metrics["cfl"]=true;
            Check(!film.Verified(single),"a stale auxiliary pass does not verify a single-shader request");
            p.ManualShader=4;s.Hdr=true;
            Check(!plan().Enhanced,"manual model does not bypass HDR guard");
            s.Hdr=false;d.ViewW=1280;d.ViewH=720;
            Check(!plan().Enhanced,"no unnecessary shader at 1x viewport");
            p.Scene=Scene.Auto;p.Normalize();
            Check(p.ManualShader==0,"leaving the film preset drops manual override");
            p.Scene=Scene.Anime;p.ManualShader=7;p.Normalize();
            Check(p.ManualShader==7,"ArtCNN manual override still works");
            p.ManualShader=4;p.Normalize();
            Check(p.ManualShader==0,"FSRCNNX does not leak into anime preset");

            // Embedded WPF input uses physical pixels. Regressions here put
            // OSC hover and the seek hitbox away from their displayed location.
            Check(Shell.MousePixel(0,1920,2)==0,"pointer at origin");
            Check(Shell.MousePixel(1919.9,1920,2)==3839,"4k display right edge");
            Check(Shell.MousePixel(1079.9,1080,2)==2159,"4k display bottom edge");
            Check(Shell.MousePixel(10,800,1.25)==12,"fractional DPI");
            Check(Shell.MousePixel(-15,800,1.5)==0 && Shell.MousePixel(900,800,1.5)==1199,"drag clamped outside viewport");
            Check(Shell.MousePixel(5,0,1)==0,"collapsed viewport");
            foreach(var pair in new[]{new {Key=Key.D4,Mod=ModifierKeys.Control,Out="Ctrl+4"},
                new {Key=Key.Left,Mod=ModifierKeys.Control,Out="Ctrl+LEFT"},
                new {Key=Key.Right,Mod=ModifierKeys.Control,Out="Ctrl+RIGHT"},
                new {Key=Key.F1,Mod=ModifierKeys.Shift,Out="Shift+F1"},
                new {Key=Key.Down,Mod=ModifierKeys.Shift,Out="Shift+DOWN"},
                new {Key=Key.Up,Mod=ModifierKeys.Control,Out="Ctrl+UP"},
                new {Key=Key.D3,Mod=ModifierKeys.None,Out="3"},
                new {Key=Key.D4,Mod=ModifierKeys.Control|ModifierKeys.Alt,Out="Ctrl+Alt+4"},
                new {Key=Key.OemComma,Mod=ModifierKeys.Alt,Out="Alt+,"},
                new {Key=Key.B,Mod=ModifierKeys.Shift,Out="B"}})
                Check(Shell.DailyKey(pair.Key,pair.Mod)==pair.Out,"embedded daily binding "+pair.Out);
            Check(Shell.DailyKey(Key.D0,ModifierKeys.Control)==null && Shell.DailyKey(Key.F11,ModifierKeys.None)==null,
                "composite and fullscreen stay in the host key handler");
            Check(Shell.MenuKey(Key.Return)=="ENTER" && Shell.MenuKey(Key.Escape)=="ESC" &&
                Shell.MenuKey(Key.F9)=="ESC" && Shell.MenuKey(Key.Back)=="BS" && Shell.MenuKey(Key.PageDown)=="PGDWN",
                "embedded menu path selects, closes and navigates");
            Check(Shell.RepeatKey("3") && Shell.RepeatKey("-") && Shell.RepeatKey("Shift+UP") &&
                !Shell.RepeatKey("\\") && !Shell.RepeatKey("Ctrl+4"),"holding a shortcut adjusts but does not repeatedly toggle modes");

            var folder=Path.Combine(Path.GetTempPath(),"AuroraParity-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var a=Path.Combine(folder,"第2集.mp4");
            var b=Path.Combine(folder,"第10集.mkv");
            var c=Path.Combine(folder,"第11集.mp4");
            var list=Path.Combine(folder,"本地.m3u8");
            var saved=Path.Combine(folder,"导出.m3u8");
            try
            {
                foreach(string path in new[]{a,b,c})File.WriteAllText(path,"fixture");
                var q=new PlaySequence();
                q.Set(new[]{a,b,b,c},false);
                Check(q.Count==3 && q.Next(a,1)==1 && q.Next(c,1)==-1 && q.Next(a,-1)==-1,"deduplicate and stop at end");
                q.Repeat=true;
                Check(q.Next(c,1)==0 && q.Next(a,-1)==2,"repeat wraps both directions");
                q.Append(new[]{a,b,c});
                Check(q.Count==3 && q.Explicit && q.Repeat,"append de-duplicates, preserves repeat and explicit list");
                q.Remove(q.Index(a),a);
                Check(q.Count==3,"cannot remove current playback");
                q.Move(1,2);
                Check(q[2]==b,"move item without recreating list");
                q.Shuffle(c,new Random(21));
                Check(q[0]==c && Enumerable.Range(0,q.Count).Select(i=>q[i]).Distinct().Count()==3,"shuffle keeps current and never loses tracks");
                q.Remove(q.Index(b),c);
                Check(q.Count==2 && q.Index(b)<0,"remove other item");
                q.Set(new[]{a,b,c},true);
                File.Delete(b);
                Check(q.Next(a,1)==2,"skip stale file during/after playback");
                File.WriteAllText(b,"fixture");
                Check(PlaySequence.LocalRegularFile(a) && !PlaySequence.LocalRegularFile(folder),
                    "only existing regular files may be loaded from a playlist");
                foreach(string bad in new[]{"https://example.invalid/a.mp4","C:drive-relative.mp4",
                    @"\\host\share\a.mp4",@"\absolute.mp4",@"/root.mp4",@"C:\v.mp4:stream",
                    "a\u0001.mp4"})
                    Check(!PlaySequence.LocalPath(bad),"reject nonlocal or malformed playlist path");
                File.WriteAllText(list,"#EXTM3U\n"+Path.GetFileName(b)+"\n"+a+"\n"+
                    Path.GetFileName(b)+"\nhttps://example.invalid/media.mp4\nmissing.mp4\n",
                    new UTF8Encoding(true));
                var loaded=PlaySequence.ReadList(list);
                Check(loaded.SequenceEqual(new[]{b,a}),"UTF-8/BOM mixed paths preserve order, ignore duplicates and remote/missing entries");
                q.Set(loaded,true);q.Save(saved);
                Check(PlaySequence.ReadList(saved).SequenceEqual(loaded),"export and re-import exact sequence");
                Check(Rejects<IOException>(()=>q.Save(saved)),"export never silently overwrites");
                File.WriteAllText(list,"#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:10,\nhttps://example.invalid/media.ts");
                Check(Rejects<InvalidDataException>(()=>PlaySequence.ReadList(list)),"M3U loader rejects HLS; use authenticated network path");
                string payload=CaptureInbox.PackFiles(new[]{a,b});
                Check(payload!=null && CaptureInbox.UnpackFiles(payload).SequenceEqual(new[]{a,b}),"local shell forwarding roundtrip");
                using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(payload+"\n")))
                    Check(CaptureInbox.ReadLine(stream,true)==payload,"same-install authenticated pipe accepts local payload");
                using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(payload+"\n")))
                    Check(Rejects<FormatException>(()=>CaptureInbox.ReadLine(stream)),"untrusted cat stdin cannot invoke local-file forwarding");
            }
            finally
            {
                foreach(string file in new[]{a,b,c,list,saved})if(File.Exists(file))File.Delete(file);
                if(Directory.Exists(folder))Directory.Delete(folder,false);
            }
            return checks;
        }
    }
}
