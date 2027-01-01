// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Aurora
{
    public enum Scene { Auto, Anime, Classic, Film, Original, Clean, Vsr }
    public enum Aim { Window, Screen, UHD }
    public enum Engine { Aurora, Local, Neural }
    public enum Route { Direct, Resample, Detail, Art, Light, Classic, Film, Rtx, Motion, Neural, Clean, LocalShader }

    public sealed class Preferences
    {
        public Scene Scene { get; set; }
        public Aim Aim { get; set; }
        public int Ceiling { get; set; }       // maximum short edge; 0 follows the target
        public double Manual { get; set; }     // maximum working multiplier; 0 is automatic
        public int Motion { get; set; }       // 0 off, 1 auto, 2 or 4
        public bool Rtx { get; set; }
        public bool TrueHdr { get; set; }
        public int NeuralMode {get;set;} // 0 standard, 1 opt-in automatic, 2 this film only
        public int NeuralStyle {get;set;} // 0 imported, 1 face, 2 portrait, 3 cinema, 4 custom
        public int NeuralLoad {get;set;} // 0 balanced, 1 full, 2 economical
        public int[] NeuralValues {get;set;}
        public bool QualityFirst { get; set; }
        public int ManualShader {get;set;}
        public Preferences() { Rtx = true; QualityFirst = true; NeuralLoad=1; }
        public Preferences Copy() { var p=(Preferences)MemberwiseClone(); if(NeuralValues!=null)p.NeuralValues=(int[])NeuralValues.Clone(); return p; }
        public void Normalize()
        {
            if(!((ManualShader==4 && Scene==Scene.Film) || (Scene==Scene.Anime &&
                (ManualShader==7 || OptionalShaders.Optional(ManualShader)))))ManualShader=0;
            NeuralStyles.Normalize(this);
            if(NeuralMode<0 || NeuralMode>2)NeuralMode=0;
            if (!Enum.IsDefined(typeof(Scene), Scene)) Scene = Scene.Auto;
            if (!Enum.IsDefined(typeof(Aim), Aim)) Aim = Aim.Window;
            if (!new[] { 0, 1080, 1440, 2160 }.Contains(Ceiling)) Ceiling = 0;
            if (!new double[] { 0, 1, 1.25, 1.5, 2, 3, 4 }.Contains(Manual)) Manual = 0;
            if (!new[] { 0, 1, 2, 4 }.Contains(Motion)) Motion = 0;
        }
    }

    public sealed class Source
    {
        public int Width, Height, CropWidth, CropHeight, Rotation;
        public double Par = 1, Fps, Speed = 1;
        public bool Hdr, ColorUncertain, Ready, Interlaced;
        public string Format;
        public PictureKind Kind;
        public bool Sampling;
        public int Samples;
        public bool PreservePrecision
        {
            get
            {
                string fmt=(Format ?? "").ToLowerInvariant();
                return fmt.Contains("p0") && !fmt.Contains("p008") || fmt.Contains("p10") || fmt.Contains("p12") ||
                    fmt.Contains("p14") || fmt.Contains("p16") || fmt.Contains("444") || fmt.Contains("422") ||
                    fmt.Contains("rgb") || fmt.Contains("gbr") || fmt.Contains("xyz") || fmt.Contains("yuvj");
            }
        }
        public int W { get { return CropWidth > 0 && CropWidth <= Width ? CropWidth : Width; } }
        public int H { get { return CropHeight > 0 && CropHeight <= Height ? CropHeight : Height; } }
        public double PixelWidth { get { return W * (Par > 0 && Par < 32 ? Par : 1); } }
        public bool Turned { get { return Math.Abs(Rotation % 180) == 90; } }
        public double DisplayW { get { return Turned ? H : PixelWidth; } }
        public double DisplayH { get { return Turned ? PixelWidth : H; } }
        public double EffectiveFps { get { return Fps * Speed; } }
        public long Pixels { get { return (long)Width * Height; } }
    }

    public sealed class Surface
    {
        public int Width, Height, ViewW, ViewH, PictureW, PictureH, X, Y, Dpi = 96;
        public double Hz;
        public bool Hdr, HdrKnown;
        public string Name, Adapter;
        public string Size { get { return Width + " × " + Height; } }
        public string Summary
        {
            get { return Size + "  ·  " + (Hz > 0 ? Hz.ToString("0.##") + " Hz" : "刷新率未知")
                  + "  ·  " + Math.Round(Dpi / .96) + "%  ·  HDR " + (HdrKnown ? (Hdr ? "开" : "关") : "未知"); }
        }
    }

    public sealed class Features
    {
        public bool Gpu, Vulkan, Vsr, Vfg, HasHdr, TargetHdr, Neural;
        public string VsrReason, VfgReason;
        public Features Copy() { return (Features)MemberwiseClone(); }
    }

    // A safety reduction belongs to the current media session, never to user preferences.
    public sealed class Limits
    {
        public int ShortEdge, Motion = 4;
        public bool Light, NoBoost, NoVsr;
        bool retryUsed;
        Limits before;
        internal Limits TrialCopy() { return (Limits)MemberwiseClone(); }
        public bool CanRecover { get { return before!=null && !retryUsed; } }
        public void Recover()
        {
            if (!CanRecover) return;
            // A healthy lower-quality route does not prove that an already failed
            // interpolation tier is safe. Motion limits never auto-increase.
            retryUsed=true; Light=before.Light; NoBoost=before.NoBoost;
            NoVsr=before.NoVsr; ShortEdge=before.ShortEdge; before=null;
            Reason="负载持续稳定，试恢复一级（本次仅一次）";
        }
        public string Reason = "";
        public string MotionReason { get; private set; }
        public void ReduceMotion(Plan p, string cause, bool available = true)
        {
            if (p.Route != Route.Motion) throw new ArgumentException("Unexpected motion reduction");
            // 4 -> 2 -> off for recoverable load, verification or initialization
            // failures. Missing renderer support or a crashed process stops motion.
            Motion=Math.Min(Motion,available && p.Multiplier==4 ? 2 : 0);
            MotionReason=cause+(Motion==2 ? "，补帧降到 2×" : "，暂停补帧");
            Reason=MotionReason;
        }
        public void Reduce(Plan p)
        {
            if (p.Route == Route.Motion)
            {
                ReduceMotion(p,"持续掉帧");
                return;
            }
            // The one existing quality recovery trial remains available, but
            // does not erase the independent, monotonic motion failure cap.
            if (!retryUsed) before=new Limits { Light=Light, NoBoost=NoBoost, NoVsr=NoVsr, ShortEdge=ShortEdge };
            if (p.Route == Route.Rtx && p.Scale > 1)
            {
                foreach (int ceiling in new[] { 2160, 1440, 1080 })
                {
                    if (Math.Min(p.TargetW,p.TargetH)<=ceiling && Math.Max(p.TargetW,p.TargetH)<=Math.Round(ceiling*16.0/9)) continue;
                    ShortEdge = ceiling;
                    Reason = "播放负载高，超分上限降至 " + ceiling + "p";
                    return;
                }
            }
            if ((p.Route == Route.Art || p.Route == Route.Clean || p.Route == Route.Classic) && !Light)
            {
                Light = true;
                Reason = "持续掉帧，切换轻量动漫模型";
                return;
            }
            NoBoost = true;
            Reason = "播放负载高，已恢复普通渲染";
        }
    }

    public sealed class Plan
    {
        public Route Route;
        public double Scale = 1;               // requested isotropic working scale
        public int TargetW, TargetH;            // display aspect, after fitting to the requested box
        public int RequestedW, RequestedH;      // requested fit before choosing/bypassing the enhancement route
        public Aim TargetAim;
        public int Multiplier = 1;
        public int ManualShader;
        public int NeuralModel;
        public bool NeuralScale {get{return NeuralModel!=0;}}
        public string NeuralShader {get{return NeuralModel==8?"FSRCNNX_x2_8_0_4_1.glsl":"FSRCNNX_x2_16-0-4-1.glsl";}}
        public bool Hdr, Ssim, FastOutput, RestoreLines;
        public string Reason = "";
        public bool Shader { get { return Route == Route.LocalShader || Route == Route.Art || Route == Route.Light || Route == Route.Classic || Route == Route.Clean || Route == Route.Film; } }
        public bool Enhanced { get { return Shader || Route == Route.Detail || Route == Route.Rtx || Route == Route.Motion; } }
        public string Key
        {
            get { return Route + "/" + (Route == Route.Rtx ? Scale.ToString("0.000000", CultureInfo.InvariantCulture) : "-")
                    + "/" + NeuralModel + "/" + Hdr + "/" + Ssim + "/" + Multiplier + "/" + FastOutput + "/" + RestoreLines + "/" + ManualShader; }
        }
        public string Name
        {
            get
            {
                switch (Route)
                {
                    case Route.LocalShader: return OptionalShaders.Names[ManualShader];
                    case Route.Art: return RestoreLines ? "ArtCNN C4F32 DS · 线条" : "ArtCNN C4F32";
                    case Route.Light: return "ArtCNN C4F16";
                    case Route.Classic: return "ArtCNN C4F32 DS";
                    case Route.Clean: return "ArtCNN C4F32 DN";
                    case Route.Film: return ManualShader==4?"FSRCNNX 16 · 单模型":"FSRCNNX 16";
                    case Route.Detail: return "边缘细节";
                    case Route.Rtx: return (Scale > 1 ? "RTX VSR" : "") + (Hdr ? (Scale > 1 ? " + RTX HDR" : "RTX HDR") : "");
                    case Route.Motion: return "VFG " + Multiplier + "×";
                    case Route.Neural: return NeuralScale ? "DLSS 5 + FSRCNNX 2×" : "DLSS 5";
                    case Route.Resample: return "常规缩放";
                    default: return "原画质";
                }
            }
        }
    }

    public static class EnhancementPolicy
    {
        static double Fit(double w, double h, Source s)
        {
            return Math.Min(w / s.DisplayW, h / s.DisplayH);
        }

        static double Cap(int edge, Source s)
        {
            if (edge <= 0) return Double.PositiveInfinity;
            double longSide = Math.Round(edge * 16.0 / 9);
            return s.DisplayH > s.DisplayW ? Fit(edge, longSide, s) : Fit(longSide, edge, s);
        }

        public static double Factor(Source s, Surface d, Preferences o, Limits l)
        {
            if (s.W <= 0 || s.H <= 0 || d.Width <= 0 || d.Height <= 0) return 0;
            double n;
            if (o.Aim == Aim.UHD) n = Cap(2160, s);
            else if (o.Aim == Aim.Screen) n = Fit(d.Width, d.Height, s);
            else
            {
                if (d.ViewW <= 0 || d.ViewH <= 0) return 0;
                n = Fit(Math.Min(d.PictureW>0?d.PictureW:d.ViewW,d.Width),
                        Math.Min(d.PictureH>0?d.PictureH:d.ViewH,d.Height),s);
                int edge = s.EffectiveFps > 90 ? 1080 : s.EffectiveFps > 60.1 ? 1440 : 2160;
                n = Math.Min(n, Cap(edge, s));
            }
            if (s.EffectiveFps > 60.1) n=Math.Min(n,Cap(s.EffectiveFps > 90 ? 1080 : 1440,s));
            if (o.Manual > 0) n = Math.Min(n, o.Manual);
            return Math.Max(0, Math.Min(n, Math.Min(Cap(o.Ceiling, s), Cap(l.ShortEdge, s))));
        }

        public static int MotionRate(Source s, Surface d, Preferences o, Limits l)
        {
            double fps = s.EffectiveFps;
            if (s.Hdr || s.ColorUncertain || s.Interlaced || s.PreservePrecision || !s.Ready || s.Pixels <= 0 || s.Pixels > 4096L * 2304 ||
                o.Motion == 0 || l.Motion < 2 || fps <= 0 || d.Hz <= 0 || fps * 2 > d.Hz + .001) return 0;
            if(o.QualityFirst && o.Motion==1)return fps*2<=60.1?2:0;
            if (o.Motion != 2 && l.Motion >= 4 && s.Pixels <= 1920L * 1088 && fps * 4 <= d.Hz + .001) return 4;
            return 2;
        }

        public static Plan Decide(Source s, Surface d, Preferences o, Features f, Limits l)
        {
            var p = new Plan();
            var notes = new List<string>();
            Func<Route, string, Plan> end = (r, note) => {
                p.Route = r;
                p.Reason = String.Join(" · ", new[] { l.MotionReason, l.Reason }.Concat(notes).Concat(new[] { note })
                    .Where(v => !String.IsNullOrWhiteSpace(v)).Distinct());
                return p;
            };
            if (!s.Ready || s.W <= 0 || s.H <= 0) return end(Route.Direct, "等待读取解码尺寸与色彩");
            p.TargetW = (int)Math.Round(s.DisplayW);
            p.TargetH = (int)Math.Round(s.DisplayH);
            p.TargetAim=o.Aim;
            double desired=Factor(s,d,o,l);
            if(desired>0)
            {
                p.RequestedW=(int)Math.Round(s.DisplayW*desired);
                p.RequestedH=(int)Math.Round(s.DisplayH*desired);
            }
            if (f.Neural)
            {
                double visibleFit=Fit(d.PictureW>0?d.PictureW:d.ViewW,d.PictureH>0?d.PictureH:d.ViewH,s);
                if(NeuralPolicy.Safe(s) && !d.Hdr && !l.NoBoost && !l.Light &&
                    Math.Min(visibleFit,desired)*Math.Min(1,s.Par>0?s.Par:1)>1.201 &&
                    s.Pixels<=1920L*1080 && s.Pixels*s.EffectiveFps<=74e6)
                    p.NeuralModel=o.NeuralLoad==1?16:8;
                return end(Route.Neural,p.NeuralScale?"先做 FSRCNNX 超分，再由独立窗口增强":"按可见尺寸和负载跳过超分");
            }
            if (s.Hdr) return end(Route.Direct, "保留原生 HDR / 杜比视界，跳过 SDR 增强");
            if (s.ColorUncertain) return end(Route.Direct, "宽色域片源缺少传递特性，已保守旁路");
            if (s.Interlaced) return end(Route.Direct, "隔行片源优先保留原始时序");
            // Embedded presentation and decoding have independent throughput limits.
            // Prefer mailbox presentation above 48 effective fps, including native UHD.
            p.FastOutput=f.Gpu && f.Vulkan && s.EffectiveFps>=48 && d.Hz>=48;
            if (o.Scene == Scene.Original) return end(Route.Direct, "保留源画面，仅按窗口显示");
            if (l.NoBoost || !f.Gpu) return end(Route.Direct, f.Gpu ? "" : "当前输出不支持 GPU 增强");
            if (o.Motion > 0)
            {
                int m = MotionRate(s, d, o, l);
                if (m >= 2 && f.Vfg && f.Vulkan)
                {
                    p.Multiplier = m;
                    return end(Route.Motion, "补帧期间暂停超分与 RTX HDR");
                }
                if (!f.Vfg || !f.Vulkan) notes.Add(f.VfgReason ?? "补帧组件或 Vulkan 不可用");
                else if (l.Motion != 0) notes.Add("帧率、分辨率或屏幕刷新率不适合补帧");
            }
            double n = Factor(s, d, o, l);
            if (n <= 0) return end(Route.Direct, "等待实际显示区域");
            bool automatic = o.Scene == Scene.Auto;
            bool lines=automatic && s.Kind==PictureKind.Lines;
            bool natural=automatic && s.Kind==PictureKind.Natural;
            bool highTrial=o.QualityFirst && s.Pixels<=1920L*1088 && s.EffectiveFps>0 && s.EffectiveFps<=60.1;
            bool fastAuto=automatic && p.FastOutput && o.Aim==Aim.Window && !o.TrueHdr && !highTrial;
            bool requestVsr=o.Scene==Scene.Vsr || (natural && o.Rtx && !fastAuto);
            if (fastAuto) notes.Add("高帧率优先 Vulkan 呈现");
            bool eligible=requestVsr && f.Vsr && !l.NoVsr && !s.PreservePrecision && s.Pixels<=4096L*2304;
            bool hdr=eligible && o.TrueHdr && f.HasHdr && d.HdrKnown && d.Hdr && f.TargetHdr;
            if (o.TrueHdr && !hdr) notes.Add("未满足 RTX HDR 的画面或输出条件");
            if (n<=1.001 && !hdr) return end(Route.Direct, o.Manual==1 ? "已限制在 1×" : "画面已达目标，无需超分");
            if (s.PreservePrecision && requestVsr) notes.Add("保留原位深与色度，不转 NV12");
            if (requestVsr && !f.Vsr) notes.Add(f.VsrReason ?? "当前设备未验证 RTX VSR");
            n = Math.Max(1, n);
            p.Scale=n; p.TargetW=(int)Math.Round(s.DisplayW*n); p.TargetH=(int)Math.Round(s.DisplayH*n);
            if (automatic)
            {
                if (lines) notes.Add("线条与色块 · "+s.Samples+" 帧");
                else if (natural) notes.Add("连续纹理 · "+s.Samples+" 帧");
                else if (s.Sampling) return end(Route.Resample,"分析画面纹理，暂用常规缩放");
                else if(!fastAuto) notes.Add("类型未确定，使用通用缩放");
            }
            if (n<1.05 && !hdr) return end(Route.Resample,"接近原尺寸，跳过超分");
            if (eligible)
            {
                // The VPP texture is coded in unrotated pixels. Bound both axes even on cropped media.
                double bounded=Math.Min(n,Math.Min(7680.0/Math.Max(s.Width,s.Height),4320.0/Math.Min(s.Width,s.Height)));
                if (bounded+.001<n)
                {
                    p.Scale=bounded;
                    p.TargetW=(int)Math.Round(s.DisplayW*bounded);
                    p.TargetH=(int)Math.Round(s.DisplayH*bounded);
                    notes.Add("受纹理尺寸限制");
                }
                p.Hdr=hdr;
                // No second sharpening pass on a reconstructed RTX image.
                if (bounded>=1.05 || hdr) return end(Route.Rtx,"");
            }
            // The GLSL gate uses the visible output, not the requested UHD working box.
            // Both axes of the original luma plane must be enlarged enough.
            var scene=lines ? (Math.Min(s.W,s.H)<=576 ? Scene.Classic : Scene.Anime) : o.Scene;
            bool anime=scene==Scene.Anime || scene==Scene.Classic || scene==Scene.Clean;
            double view=Fit(Math.Min(d.PictureW>0?d.PictureW:d.ViewW,d.Width),
                Math.Min(d.PictureH>0?d.PictureH:d.ViewH,d.Height),s);
            double par=s.Par>0 && s.Par<32 ? s.Par : 1;
            double ratio=Math.Min(view,n)*Math.Min(1,par);
            int manual=scene==Scene.Film && o.ManualShader==4?4:scene==Scene.Anime?o.ManualShader:0;
            double threshold=manual==1?1.0:manual==2 || manual==5 || manual==6?1.2:anime ? 1.3 : 1.2;
            double rate=s.EffectiveFps>0 ? s.EffectiveFps : 60;
            double work=s.Pixels*rate;
            bool budget=s.Pixels<=2560L*1440 && rate<=60.1 &&
                (highTrial || (anime ? work<=125e6 : work<=74e6));
            if (ratio<=threshold+.001 || !budget)
            {
                if (ratio<=threshold+.001) return end(Route.Resample,"可见放大较小，跳过固定 2× 模型");
                return end(Route.Resample,"按帧率和分辨率控制负载");
            }
            if(OptionalShaders.Optional(manual))
            {
                if(!System.IO.File.Exists(OptionalShaders.FileName(manual)))return end(Route.Resample,"缺少本机着色器，请在设置中重新导入");
                p.ManualShader=manual;
                return end(Route.LocalShader,"手选单一着色器");
            }
            if(manual==7 && !l.Light){p.ManualShader=7;return end(Route.Art,"手选 ArtCNN 单模型");}
            if(manual==4){p.ManualShader=4;return end(Route.Film,"手选 FSRCNNX 单模型");}
            // SSim only contributes on a real downscale from the 2x intermediate.
            p.Ssim=view<1.999 && work<=74e6 && !l.Light;
            if (!anime) return end(Route.Film,automatic ? "通用 2× 模型" : "");
            if (l.Light || (!highTrial && (rate>30.1 || work>65e6 || s.Pixels>1920L*1080)))
                return end(Route.Light,"按源像素速率使用轻量模型");
            if (scene==Scene.Clean) return end(Route.Clean,"低码率柔和降噪");
            if (scene==Scene.Classic) return end(Route.Classic,"去噪并恢复线条");
            p.RestoreLines=Math.Min(s.W,s.H)>=640 && Math.Min(s.W,s.H)<=768 && ratio>=2.4;
            return end(Route.Art,p.RestoreLines?"细线重建 · 限制振铃":"");
        }
    }
}
