// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Aurora
{
    using Map = Dictionary<string, object>;

    sealed class PlaybackSample
    {
        public static readonly string[] Keys = {
            "time-pos","duration","pause","volume","mute","speed","seeking","paused-for-cache","eof-reached",
            "container-fps","estimated-vf-fps","frame-drop-count","decoder-frame-drop-count","display-fps",
            "current-vo","current-gpu-context","hwdec-current","video-dec-params","video-out-params",
            "video-target-params/gamma","osd-dimensions","video-format","video-frame-info/interlaced",
            "user-data/aurora-key","user-data/aurora-render","user-data/aurora-content","vf","glsl-shaders","avsync","track-list",
            "aid","sid","audio-delay","sub-delay","seekable","path","vo-configured","fullscreen","loop-file","sub-visibility",
            "user-data/mpv/console/open","user-data/aurora-hold","video-rotate","video-zoom","keepaspect",
            "sub-scale","sub-pos","secondary-sid","secondary-sub-delay","secondary-sub-visibility",
            "video-pan-x","video-pan-y","deband","audio-pitch-correction","contrast","brightness","gamma","saturation","hue",
            // Read-only, for the player chapter label. Never used by policy or rendering.
            "chapter","chapter-list/count","chapter-metadata/by-key/title"
        };
        public Map Raw, Metrics, Action, Output, OSD;
        public Source Input;
        public double Pos, Duration, Rate, Speed, Hz, ObservedAt, GpuMs;
        public int Drops, DecDrops, Frames, Epoch, Seeks, Generated, Seen, AreaW, AreaH;
        public bool Paused, Waiting, End, HdrTarget, NeuralVerified;
        public string NeuralDetail;
        public int FrameW, FrameH;
        public string Context, Hwdec;
        public Map Filter(string label)
        {
            return Raw.Seq("vf").OfType<Map>().FirstOrDefault(f => f.Str("label") == label && f.Yes("enabled"));
        }
        public bool Interrupted { get { return Paused || Waiting || End || Pos < 0; } }
        public int TotalDrops { get { return Drops + DecDrops; } }
        public static bool IsHdr(Map data)
        {
            return new[] {"pq","hlg","st2084","smpte-st-2084"}.Contains(data.Str("gamma").ToLowerInvariant()) ||
                data.Num("sig-peak") > 1.001 || data.Int("dolby-vision-profile") > 0 ||
                data.Int("dovi-profile") > 0 || data.Yes("dolby-vision") || data.Int("dv-profile") > 0;
        }
        public static Source Decode(Map data)
        {
            var src = data.Obj("video-dec-params");
            // Never feed filtered output size or color back into the source calculation.
            return new Source {
                Width = src.Int("w"), Height = src.Int("h"), CropWidth = src.Int("crop-w"), CropHeight = src.Int("crop-h"),
                Par = src.Num("par") > 0 ? src.Num("par") : 1,
                // The output already includes metadata + manual rotation. Never
                // use its (possibly VSR-enlarged) width or height as the input.
                Rotation = data.Obj("video-out-params").Int("rotate",(src.Int("rotate")+data.Int("video-rotate"))%360),
                Ready = src.Int("w") > 0 && src.Int("h") > 0 && src.Str("gamma").Length > 0,
                Hdr = IsHdr(src) || data.Str("video-format").IndexOf("Dolby Vision",StringComparison.OrdinalIgnoreCase) >= 0,
                ColorUncertain = src.Str("gamma") == "auto" && (src.Str("primaries").Contains("2020") || src.Str("colormatrix").Contains("2020")),
                Format = src.Str("hw-pixelformat",src.Str("pixelformat")),
                Interlaced = data.Yes("video-frame-info/interlaced"),
                Fps = data.Num("container-fps"), Speed = data.Num("speed",1)
            };
        }
        public PlaybackSample(Map d, string stats)
        {
            Raw=d; Input=Decode(d); Metrics=d.Obj("user-data/aurora-render"); Action=d.Obj("user-data/aurora-key");
            Output=d.Obj("video-out-params"); OSD=d.Obj("osd-dimensions");
            FrameW=Math.Max(0,OSD.Int("w")-OSD.Int("ml")-OSD.Int("mr"));
            FrameH=Math.Max(0,OSD.Int("h")-OSD.Int("mt")-OSD.Int("mb"));
            AreaW=Visible(OSD.Int("w"),OSD.Int("ml"),OSD.Int("mr"));
            AreaH=Visible(OSD.Int("h"),OSD.Int("mt"),OSD.Int("mb"));
            Context=d.Str("current-gpu-context",d.Str("current-vo","—")); Hwdec=d.Str("hwdec-current","no");
            Pos=d.Num("time-pos",-1); Duration=d.Num("duration"); Speed=d.Num("speed",1);
            Paused=d.Yes("pause"); Waiting=d.Yes("seeking") || d.Yes("paused-for-cache") || !d.Yes("vo-configured");
            End=d.Yes("eof-reached"); Drops=d.Int("frame-drop-count"); DecDrops=d.Int("decoder-frame-drop-count");
            Rate=d.Num("estimated-vf-fps"); Hz=d.Num("display-fps");
            Frames=Metrics.Int("frames",-1); Epoch=Metrics.Int("epoch"); Seeks=Metrics.Int("seeks");
            ObservedAt=Metrics.Num("at"); GpuMs=Metrics.Num("gpu_ms");
            HdrTarget=new[] { "pq","hlg","scrgb" }.Contains(d.Str("video-target-params/gamma"));
            if (stats != null && File.Exists(stats))
            {
                try
                {
                    using (var stream=new FileStream(stats,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                    using (var text=new StreamReader(stream))
                    {
                        var pair=text.ReadToEnd().Split(' ');
                        if (pair.Length == 2) { Int32.TryParse(pair[0],out Generated); Int32.TryParse(pair[1],out Seen); }
                    }
                }
                catch (IOException) { /* a worker can be updating the two counters; resample on the next tick */ }
            }
        }
        internal static int Visible(int size,int first,int last)
        {
            return Math.Max(0,size-Math.Max(0,first)-Math.Max(0,last));
        }
        public static async Task<PlaybackSample> Read(Mpv m)
        {
            var result=new PlaybackSample(await m.Read(Keys),m.Stats);
            var run=m.Reconstruction;
            if(run!=null)
            {
                result.NeuralVerified=run.Verified;
                result.NeuralDetail=run.StyleName+" · "+run.Percent+"%"+(run.Disabled?" · F6 已关闭":"");
            }
            return result;
        }
        public void Fit(Surface d)
        {
            if (OSD.Int("w") > 0 && OSD.Int("h") > 0) { d.ViewW=OSD.Int("w"); d.ViewH=OSD.Int("h"); }
            if(FrameW>0 && FrameH>0)
            {
                d.PictureW=FrameW;d.PictureH=FrameH;
            }
            if (d.Hz <= 0 && Hz > 0) d.Hz=Hz;
        }
        public string Size { get { return Output.Int("w") + " × " + Output.Int("h"); } }
        public string RenderSize { get { return AreaW > 0 ? AreaW + " × " + AreaH +
            (FrameW>AreaW || FrameH>AreaH?"（裁前 "+FrameW+" × "+FrameH+"）":"") : "待测"; } }
        public string ExtraPasses
        {
            get { return (Metrics.Yes("cfl") ? " + CfL" : "") + (Metrics.Yes("ssim") ? " + SSim" : "")
                        + (Metrics.Yes("detail") ? " + 细节" : ""); }
        }
        public bool NeuralScaleActive(Plan p)
        {
            if(!p.NeuralScale || !Metrics.Yes("film"))return false;
            var shaders=Raw.Seq("glsl-shaders").ToArray();
            return shaders.Length==1 && Files.Same(shaders[0] as string,Path.Combine(Files.Shaders,p.NeuralShader));
        }
        public bool Verified(Plan p)
        {
            if (p == null) return false;
            if (p.Shader && (Filter("AuroraVfg")!=null || !Raw.Seq("glsl-shaders").Any())) return false;
            Map vf = Filter("AuroraVsr");
            Map pars = vf.Obj("params");
            switch (p.Route)
            {
                case Route.Rtx:
                    return Context == "d3d11" && vf.Str("name") == "d3d11vpp" &&
                        (p.Scale <= 1 || pars.Str("scaling-mode") == "nvidia") &&
                        Math.Abs(pars.Num("scale",1)-p.Scale) < .00001 &&
                        Math.Abs(Output.Int("w") - Input.Width*p.Scale) < 2 &&
                        Math.Abs(Output.Int("h") - Input.Height*p.Scale) < 2 &&
                        (!p.Hdr || (pars.Yes("nvidia-true-hdr") && IsHdr(Output))) &&
                        Filter("AuroraVfg") == null;
                case Route.Neural: return NeuralVerified && vf==null && Filter("AuroraVfg")==null &&
                    (p.NeuralScale ? NeuralScaleActive(p) : !Raw.Seq("glsl-shaders").Any());
                case Route.LocalShader:return vf==null && Metrics.Int("local_shader")==p.ManualShader && p.ManualShader!=0;
                case Route.Clean: return vf == null && Metrics.Str("art") == "clean";
                case Route.Art: return vf == null && Metrics.Str("art") == (p.RestoreLines ? "classic" : "art");
                case Route.Light: return vf == null && Metrics.Str("art") == "light";
                case Route.Classic: return vf == null && Metrics.Str("art") == "classic";
                case Route.Film: return vf == null && Metrics.Yes("film") && (p.ManualShader!=4 ||
                    (Raw.Seq("glsl-shaders").Count()==1 && !Metrics.Yes("cfl") && !Metrics.Yes("ssim")));
                case Route.Detail: return vf == null && Metrics.Yes("detail");
                case Route.Motion: return vf == null && Filter("AuroraVfg").Str("name") == "vapoursynth" &&
                        Context == "winvk" && Generated > 0 && Math.Abs(Rate - Input.Fps*p.Multiplier) < Math.Max(1,Rate*.05);
                default: return vf == null && Filter("AuroraVfg") == null && !Raw.Seq("glsl-shaders").Any();
            }
        }

        internal string PolicyTarget(Plan p)
        {
            if(p==null || p.RequestedW<=0 || p.RequestedH<=0)return "等待显示区域";
            string aim=p.TargetAim==Aim.Screen?"跟随显示器":p.TargetAim==Aim.UHD?"固定4K":"跟随窗口";
            return aim+" · "+p.RequestedW+" × "+p.RequestedH;
        }
        internal string ModelOutput(Plan p)
        {
            if(p==null)return "检测中";
            if(p.Route==Route.Neural)return (NeuralVerified?"DLSS 5 已求值":"DLSS 5 待核验")+
                (p.NeuralScale?(NeuralScaleActive(p)?" + FSRCNNX "+p.NeuralModel+" · 2× 已运行":" · 超分待核验"):" · 超分未启用");
            if(!Verified(p))return "未核验 · "+p.Name;
            if(p.Route==Route.LocalShader && p.ManualShader==1)return p.Name+" · 仅锐化，无超分";
            if(p.Shader)return p.Name+" · 2× 中间层 "+(Input.W*2)+" × "+(Input.H*2);
            if(p.Route==Route.Rtx)return p.Name+" · 实测滤镜 "+Size;
            if(p.Route==Route.Motion)return p.Name+" · "+Generated+" 生成帧，无空间超分";
            if(p.Route==Route.Detail)return "边缘增强（不增加图像分辨率）";
            return "无AI超分 · 常规显示缩放";
        }

        // All status is derived from the active renderer, not the requested preference.
        internal string StatusOverlay(Plan p, double renderFps, Surface screen)
        {
            string source = Input.Width+" × "+Input.Height+" / "+Input.Fps.ToString("0.##")+" fps"+(Input.Hdr?" HDR":"");
            double zoom = Input.DisplayW>0 && Input.DisplayH>0 ? Math.Min((double)FrameW/Input.DisplayW,(double)FrameH/Input.DisplayH) : 0;
            string render = Paused ? "暂停" : renderFps>0 ? renderFps.ToString("0.0")+" fps" : "采样中";
            var tracks = Raw.Seq("track-list").OfType<Map>().ToArray();
            string audio = tracks.Any(t=>t.Str("type")=="audio" && t.Yes("selected")) ? "已选中" :
                tracks.Any(t=>t.Str("type")=="audio") ? "未选中" : "无音轨";
            return "Aurora 实时状态  [Tab 关闭]\n"+
                "算法实况  "+ModelOutput(p)+(p!=null && p.Route==Route.Neural && NeuralDetail!=null?" · "+NeuralDetail:"")+"\n"+
                "片源  "+source+"\n适配目标  "+PolicyTarget(p)+"\n"+
                "内核滤镜输出  "+Size+(Rate>0?" / "+Rate.ToString("0.##")+" fps (估计)":"")+"\n"+
                "最终可见画面  "+RenderSize+(zoom>0?" / "+zoom.ToString("0.###")+"×":"")+"    显示  "+
                    (screen==null?"待测":screen.Size+" / "+screen.Hz.ToString("0.##")+" Hz")+"\n"+
                "渲染  "+render+"    GPU "+GpuMs.ToString("0.00")+" ms    后端 "+Context+" / "+(Hwdec=="no"?"软解":Hwdec)+"\n"+
                "掉帧  输出 "+Drops+" / 解码 "+DecDrops+"    音频 "+audio+"    同步 "+
                    (Raw.Value("avsync")==null?"待测":(Raw.Num("avsync")*1000).ToString("0.0")+" ms")+(p!=null && !String.IsNullOrWhiteSpace(p.Reason)?"\n策略原因  "+p.Reason:"");
        }

        public string Outcome(Plan p)
        {
            if (p == null) return "正在检测";
            if(p.Route==Route.Neural)return ModelOutput(p);
            if (!Verified(p)) return "待核验 · " + p.Name;
            if (p.Route == Route.Rtx)
                return p.Name + "  " + Size + "  (" + (Output.Num("w") / Input.Width).ToString("0.###") + "×)" + ExtraPasses;
            if(p.Route==Route.LocalShader && p.ManualShader==1)return p.Name+"  仅锐化";
            if (p.Shader) return p.Name + "  2× 中间层" + ExtraPasses;
            if (p.Route == Route.Motion) return p.Name + (PrivateImport.CommunityBridge ? "  非重复中间帧 " : "  已生成 ") + Generated + " / " + Seen;
            return p.Name;
        }
    }

    static class Renderer
    {
        public static string Preferred(Engine engine, Probe info, Preferences o)
        {
            if (engine == Engine.Neural) return "d3d11";
            if (info.Basic) return "basic";
            if (info.Vulkan && ((o.Motion > 0 && info.Motion && engine == Engine.Aurora) ||
                o.Scene == Scene.Anime || o.Scene == Scene.Classic || o.Scene == Scene.Clean || o.Scene == Scene.Film ||
                (o.Scene == Scene.Auto && (!info.Vsr || !o.Rtx || (o.Aim==Aim.Window && !o.TrueHdr))))) return "vulkan";
            return info.D3D ? "d3d11" : "vulkan";
        }
        public static string ApiFor(Plan p, Probe info, string current)
        {
            if (p.Route == Route.Rtx || p.Route == Route.Neural) return "d3d11";
            if (p.Route == Route.Motion || ((p.Shader || p.FastOutput) && info.Vulkan)) return "vulkan";
            return current;
        }
        public static string[] Shaders(Plan p)
        {
            if(p.Route==Route.LocalShader)return new[]{OptionalShaders.FileName(p.ManualShader)};
            if(p.Route==Route.Art && p.ManualShader==7)return new[]{Path.Combine(Files.Shaders,"ArtCNN_C4F32.glsl")};
            if(p.Route==Route.Film && p.ManualShader==4)return new[]{Path.Combine(Files.Shaders,"FSRCNNX_x2_16-0-4-1.glsl")};
            string name = p.Route == Route.Art ? (p.RestoreLines?"ArtCNN_C4F32_DS":"ArtCNN_C4F32") : p.Route == Route.Classic ? "ArtCNN_C4F32_DS" :
                p.Route == Route.Light ? "ArtCNN_C4F16" : p.Route == Route.Clean ? "ArtCNN_C4F32_DN" : p.Route == Route.Film ? "FSRCNNX_x2_16-0-4-1" : "";
            var files = name != "" ? (p.Ssim ? new[] {name,"CfL_Prediction","SSimDownscaler"} : new[] {name,"CfL_Prediction"}) :
                p.Route == Route.Detail ? new[] { "Detail" } : new string[0];
            return files.Select(f => Path.Combine(Files.Shaders, f + ".glsl")).ToArray();
        }
        public static string Vpp(Plan p)
        {
            if (p.Route != Route.Rtx) throw new ArgumentException("Unexpected route");
            return "@AuroraVsr:d3d11vpp=scale=" + Json.Format(p.Scale) +
                (p.Scale > 1 ? ":scaling-mode=nvidia" : "") + (p.Hdr ? ":nvidia-true-hdr=yes" : ":format=nv12");
        }
        public static string Motion(int rate)
        {
            if (rate != 2 && rate != 4) throw new ArgumentException("Unexpected frame multiplier");
            string path = Path.Combine(Files.Assets,"motion.vpy").Replace('\\','/');
            if (!File.Exists(path) || !PrivateImport.VfgReady) throw new IOException("补帧模块缺失");
            return "@AuroraVfg:vapoursynth=file=%" + Files.Utf8.GetByteCount(path) + "%" + path
                + ":buffered-frames=4:concurrent-frames=2:user-data=" + rate;
        }
        public static async Task Clear(Mpv m)
        {
            // The --no-config process has no third-party filters to preserve.
            await m.Set("glsl-shaders",new string[0]);
            await m.Set("scale-antiring",.6);
            await m.Command("vf","clr","");
            if (File.Exists(m.Stats)) File.Delete(m.Stats);
        }
        public static async Task Apply(Mpv m, Plan p)
        {
            if (m.Engine == Engine.Neural)
            {
                var files=p.NeuralScale?new[]{Path.Combine(Files.Shaders,p.NeuralShader)}:new string[0];
                if(!files.All(File.Exists))throw new IOException("未找到 FSRCNNX 超分模型");
                await m.Set("glsl-shaders",files);
                return;
            }
            if(m.Api=="basic") return;
            await Clear(m);
            if (p.Route == Route.Rtx)
            {
                if (m.Api != "d3d11") throw new IOException("RTX VSR 需要 D3D11");
                await m.Command("vf","add",Vpp(p));
            }
            if (p.Route == Route.Motion)
            {
                if (m.Api != "vulkan") throw new IOException("VFG 需要 Vulkan");
                await m.Command("vf","pre",Motion(p.Multiplier));
            }
            if(p.RestoreLines) await m.Set("scale-antiring",1.0);
            var shaders = Shaders(p);
            if (shaders.Length != 0)
            {
                if (!shaders.All(File.Exists)) throw new IOException("着色器文件缺失，请重新解压完整播放器");
                await m.Set("glsl-shaders",shaders);
            }
        }
    }

    // Fresh GPU pass measurements are sampled independently of source, filter and display fps.
    // They describe mpv rendering, not the monitor's scanout.
    sealed class RateMeter
    {
        PlaybackSample previous;
        public double Fps { get; private set; }
        public void Reset() { previous=null; Fps=0; }
        public void Add(PlaybackSample s)
        {
            if (s.Interrupted || s.Frames < 0) { Reset(); return; }
            if (previous == null || s.Epoch != previous.Epoch || s.Seeks != previous.Seeks ||
                s.Speed != previous.Speed || s.Frames < previous.Frames) { previous=s; Fps=0; return; }
            double dt = s.ObservedAt - previous.ObservedAt;
            if (dt < 1.2) return;
            Fps = dt > 3.8 ? 0 : (s.Frames-previous.Frames)/dt;
            previous=s;
        }
    }

    sealed class Health
    {
        public double Time, Position, Speed, Expected, OutputFps, GpuMs;
        public int Drops, DecoderDrops, Generates, Seeks;
        public double? AvSync;
        public bool Interrupted, Focused, Interpolating;
    }
    enum Fault { None, Overload, Stalled }
    sealed class Guard
    {
        Health start;
        double warmUntil, lastGood;
        int bad,good,presentationWindows;
        public bool PresentationLimited { get { return presentationWindows>=2; } }
        public double DropRate { get; private set; }
        public bool Stable { get { return good>=15; } }
        public int DropDelta;
        public double Progress;
        public void Reset(double now) { start=null; warmUntil=now+2.5; bad=good=presentationWindows=0; DropRate=0; lastGood=now; DropDelta=0; Progress=0; }
        public Fault Sample(Health current)
        {
            if (current.Interrupted || !current.Focused || current.Position < 0 || current.Speed <= 0)
            {
                Reset(current.Time);
                return Fault.None;
            }
            if (current.Time < warmUntil) return Fault.None;
            if (start == null) { start=current; lastGood=current.Time; return Fault.None; }
            double elapsed=current.Time-start.Time;
            double advanced=current.Position-start.Position;
            if (current.Seeks != start.Seeks || current.Speed != start.Speed || current.Drops < start.Drops ||
                elapsed > 4 || advanced < -.01 || advanced > elapsed*current.Speed+1)
            { Reset(current.Time); return Fault.None; }
            if (elapsed < 1.9) return Fault.None;
            if (!current.Interpolating || current.Generates > start.Generates) lastGood=current.Time;
            bool stuck=current.Interpolating && current.Time-lastGood >= 6;
            DropDelta=current.Drops-start.Drops;
            Progress=advanced/(elapsed*current.Speed);
            bool losing=DropDelta >= Math.Max(4,elapsed*current.Expected*.05);
            bool slow=Progress < .85;
            DropRate=DropDelta/elapsed;
            // Real presentation loss can persist with the shader disabled. A timely
            // GPU pass is only a clue: confirm using a bounded playback comparison.
            bool presentationOnly=losing && !current.Interpolating && current.Expected>0 &&
                current.GpuMs>0 && current.GpuMs*current.Expected<650 &&
                current.DecoderDrops==start.DecoderDrops && current.AvSync.HasValue &&
                Math.Abs(current.AvSync.Value)<.045 && Progress>=.96 && Progress<=1.045;
            presentationWindows=presentationOnly ? presentationWindows+1 : 0;
            bool materialDrop=DropDelta>=Math.Max(4,elapsed*current.Expected*.035);
            bool sparse=current.OutputFps > 0 && current.Expected > 0 && current.OutputFps < current.Expected*.77 &&
                        (Progress < .94 || materialDrop);
            bool saturated=current.Expected>0 && current.GpuMs>0 && current.GpuMs*current.Expected>970 &&
                            (materialDrop || Progress<.94);
            bad=losing || slow || sparse || saturated ? bad+1 : 0;
            good=bad==0 && current.Expected>0 && DropDelta==0 && Progress>=.965 && Progress<=1.05 &&
                current.OutputFps>=current.Expected*.90 && current.GpuMs>0 && current.GpuMs*current.Expected<800 ?
                good+1 : 0;
            start=current;
            if (stuck) return Fault.Stalled;
            if (bad>=2) return Fault.Overload;
            return Fault.None;
        }
    }
}
