// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Aurora
{
    public enum Scene { Auto, Anime, Classic, Film, Original }
    public enum Aim { Window, Screen, UHD }
    public enum Engine { Aurora, Local, Neural }
    public enum Route { Direct, Resample, Detail, Art, Light, Classic, Film, Rtx, Motion, Neural }

    public sealed class Preferences
    {
        public Scene Scene { get; set; }
        public Aim Aim { get; set; }
        public int Ceiling { get; set; }       // maximum short edge; 0 follows the target
        public double Manual { get; set; }     // maximum working multiplier; 0 is automatic
        public int Motion { get; set; }       // 0 off, 1 auto, 2 or 4
        public bool Rtx { get; set; }
        public bool TrueHdr { get; set; }
        public Preferences() { Rtx = true; }
        public Preferences Copy() { return (Preferences)MemberwiseClone(); }
        public void Normalize()
        {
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
        public int Width, Height, ViewW, ViewH, X, Y, Dpi = 96;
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
        public string Reason = "";
        public void Reduce(Plan p)
        {
            if (p.Route == Route.Motion)
            {
                Motion = p.Multiplier == 4 ? 2 : 0;
                Reason = Motion == 2 ? "持续掉帧，补帧降到 2×" : "持续掉帧，暂停补帧";
                return;
            }
            if (p.Route == Route.Rtx && p.Scale > 1)
            {
                foreach (int ceiling in new[] { 2160, 1440, 1080 })
                {
                    if (p.TargetH <= ceiling && p.TargetW <= ceiling * 16 / 9) continue;
                    ShortEdge = ceiling;
                    Reason = "播放负载高，超分上限降至 " + ceiling + "p";
                    return;
                }
            }
            if (p.Route == Route.Art && !Light)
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
        public int Multiplier = 1;
        public bool Hdr, AddDetail;
        public string Reason = "";
        public bool Shader { get { return Route == Route.Art || Route == Route.Light || Route == Route.Classic || Route == Route.Film; } }
        public bool Enhanced { get { return Shader || Route == Route.Detail || Route == Route.Rtx || Route == Route.Motion; } }
        public string Key
        {
            get { return Route + "/" + (Route == Route.Rtx ? Scale.ToString("0.000000", CultureInfo.InvariantCulture) : "-")
                    + "/" + Hdr + "/" + AddDetail + "/" + Multiplier; }
        }
        public string Name
        {
            get
            {
                switch (Route)
                {
                    case Route.Art: return "ArtCNN C4F32";
                    case Route.Light: return "ArtCNN C4F16";
                    case Route.Classic: return "ArtCNN C4F32 DS";
                    case Route.Film: return "FSRCNNX 16";
                    case Route.Detail: return "边缘细节";
                    case Route.Rtx: return (Scale > 1 ? "RTX VSR" : "") + (Hdr ? (Scale > 1 ? " + RTX HDR" : "RTX HDR") : "");
                    case Route.Motion: return "VFG " + Multiplier + "×";
                    case Route.Neural: return "外部 ReShade";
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
                n = Fit(Math.Min(d.ViewW, d.Width), Math.Min(d.ViewH, d.Height), s);
                int edge = s.EffectiveFps > 90 ? 1080 : s.EffectiveFps > 60.1 ? 1440 : 2160;
                n = Math.Min(n, Cap(edge, s));
            }
            if (o.Manual > 0) n = Math.Min(n, o.Manual);
            return Math.Max(0, Math.Min(n, Math.Min(Cap(o.Ceiling, s), Cap(l.ShortEdge, s))));
        }

        public static int MotionRate(Source s, Surface d, Preferences o, Limits l)
        {
            double fps = s.EffectiveFps;
            if (s.Hdr || s.ColorUncertain || s.Interlaced || !s.Ready || s.Pixels <= 0 || s.Pixels > 4096L * 2304 ||
                o.Motion == 0 || l.Motion < 2 || fps <= 0 || d.Hz <= 0 || fps * 2 > d.Hz + .001) return 0;
            if (o.Motion != 2 && l.Motion >= 4 && s.Pixels <= 1920L * 1088 && fps * 4 <= d.Hz + .001) return 4;
            return 2;
        }

        public static Plan Decide(Source s, Surface d, Preferences o, Features f, Limits l)
        {
            var p = new Plan();
            var notes = new List<string>();
            Func<Route, string, Plan> end = (r, note) => {
                p.Route = r;
                p.Reason = String.Join(" · ", new[] { l.Reason }.Concat(notes).Concat(new[] { note })
                    .Where(v => !String.IsNullOrWhiteSpace(v)).Distinct());
                return p;
            };
            if (!s.Ready || s.W <= 0 || s.H <= 0) return end(Route.Direct, "等待读取解码尺寸与色彩");
            p.TargetW = (int)Math.Round(s.DisplayW);
            p.TargetH = (int)Math.Round(s.DisplayH);
            if (f.Neural) return end(Route.Neural, "独立窗口，插件由本机安装管理");
            if (s.Hdr) return end(Route.Direct, "保留原生 HDR / 杜比视界，跳过 SDR 增强");
            if (s.ColorUncertain) return end(Route.Direct, "宽色域片源缺少传递特性，已保守旁路");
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
            bool hdr = automatic && o.TrueHdr && o.Rtx && f.HasHdr && d.Hdr && f.TargetHdr && !l.NoVsr;
            if (o.TrueHdr && !hdr) notes.Add("当前输出不满足 RTX HDR 条件");
            if (s.Interlaced) return end(Route.Direct, "隔行片源优先保留原始时序");
            if (n <= 1.001 && !hdr) return end(Route.Direct, o.Manual == 1 ? "已限制在 1×" : "画面已达目标，无需超分");
            n = Math.Max(1, n);
            p.Scale = n;
            p.TargetW = (int)Math.Round(s.DisplayW * n);
            p.TargetH = (int)Math.Round(s.DisplayH * n);
            if (automatic && o.Rtx && f.Vsr && !l.NoVsr && s.Pixels <= 4096L * 2304)
            {
                // The VPP texture is coded in unrotated pixels. Bound both axes even on cropped media.
                double bounded = Math.Min(n, Math.Min(7680.0 / Math.Max(s.Width, s.Height), 4320.0 / Math.Min(s.Width, s.Height)));
                if (bounded + .001 < n)
                {
                    p.Scale = bounded;
                    p.TargetW = (int)Math.Round(s.DisplayW * bounded);
                    p.TargetH = (int)Math.Round(s.DisplayH * bounded);
                    notes.Add("受纹理尺寸限制");
                }
                p.Hdr = hdr;
                p.AddDetail = !hdr && s.Pixels <= 1920L * 1080 && s.EffectiveFps <= 60.1 && l.ShortEdge == 0;
                if (bounded > 1.001 || hdr) return end(Route.Rtx, "");
            }
            if (automatic && o.Rtx && !f.Vsr) notes.Add(f.VsrReason ?? "当前设备未验证 RTX VSR");
            if (n <= 1.001) return end(Route.Direct, "无需放大");
            // All bundled 2x networks check the actual OUTPUT/LUMA ratios on both axes.
            // They are used once; mpv scales the intermediate to the presentation surface.
            double view = Fit(d.ViewW, d.ViewH, s);
            bool ratio = Math.Min(view, n) * Math.Min(1, s.Par > 0 ? s.Par : 1) > 1.30001;
            bool budget = s.Pixels <= 2560L * 1440 && s.EffectiveFps <= 60.1;
            if (!ratio || !budget || (automatic && (s.Pixels > 1920L * 1080 || s.EffectiveFps > 30.1)))
            {
                p.Scale = 1;
                return end(l.ShortEdge == 0 && s.EffectiveFps <= 60.1 ? Route.Detail : Route.Resample,
                           ratio ? "按帧率与分辨率降低处理负载" : "可见放大不足 1.3×，跳过固定模型");
            }
            switch (o.Scene)
            {
                case Scene.Anime: return end(l.Light || s.EffectiveFps > 30.1 || s.Pixels > 1920L * 1080 ? Route.Light : Route.Art, "");
                case Scene.Classic: return end(Route.Classic, "");
                default: return end(Route.Film, automatic ? "使用通用 2× 模型" : "");
            }
        }
    }
}
