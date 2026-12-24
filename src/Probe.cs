// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Aurora
{
    sealed class Probe
    {
        public string Version = "未配置", Adapters = "", Driver = "", Detail = "", DisplayName;
        public bool D3D, Vulkan, RtxCandidate, Vsr, VpFilter, TrueHdr, VS, Basic, LocalPlugin, GenGpu, GenDriver;
        public int DiffChannels;
        public double MeanDiff;
        public string RtxStatus = "尚未实测";
        public string VulkanError = "", D3DError = "";
        public bool Motion { get { return Vulkan && RtxCandidate && VS && LocalPlugin && GenGpu && GenDriver; } }
        public string MotionStatus
        {
            get
            {
                if (!RtxCandidate) return "需要兼容的 NVIDIA RTX 显卡";
                if (!GenGpu) return "VFG 需要 NVIDIA Ada 或 Blackwell 架构显卡";
                if (!GenDriver) return "需要 NVIDIA Windows 驱动 570.65 或更新版本";
                if (!Vulkan) return "当前内核或驱动未能创建 Vulkan 输出";
                if (!VS) return "内核未编入 VapourSynth";
                if (!LocalPlugin) return "未导入本机 VFG、VapourSynth 与 NVIDIA SDK";
                return "组件齐全，播放时核验实际生成数";
            }
        }
        public Features Capabilities(Engine engine, Surface d)
        {
            bool native = engine == Engine.Neural;
            bool same = !String.IsNullOrEmpty(DisplayName) && DisplayName == d.Name;
            return new Features {
                Gpu = D3D || Vulkan, Vulkan = Vulkan, Neural = native, Vsr = !native && same && Vsr,
                HasHdr = TrueHdr && same && Vsr, Vfg = Motion && engine == Engine.Aurora,
                VsrReason = !same ? "显示器已变化，等待重新检测" : RtxStatus,
                VfgReason = engine == Engine.Aurora ? MotionStatus : "补帧仅支持标准内核"
            };
        }
        public static string Gpus()
        {
            try
            {
                using (var search = new ManagementObjectSearcher("SELECT Name,DriverVersion FROM Win32_VideoController"))
                using (var found = search.Get())
                    return String.Join("  /  ", found.Cast<ManagementObject>().Select(x => x["Name"] + "  ·  " + x["DriverVersion"]));
            }
            catch (ManagementException) { return "系统未返回显卡驱动版本"; }
            catch (UnauthorizedAccessException) { return "无权读取显卡驱动版本"; }
        }

        // Generate the SDR test in memory; no screenshots of a user's media or desktop.
        public static void Pattern(string file)
        {
            const int width = 640, height = 360;
            byte[] frame = new byte[width * height * 3 / 2];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    frame[y * width + x] = (byte)(40 + ((x / 13 + y / 7 + x * y / 350) % 4) * 52 + x * y % 9);
            for (int i = width * height; i < frame.Length; i++) frame[i] = 128;
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            {
                var header = Encoding.ASCII.GetBytes("YUV4MPEG2 W640 H360 F24:1 Ip A1:1 C420jpeg\n");
                stream.Write(header, 0, header.Length);
                var marker = Encoding.ASCII.GetBytes("FRAME\n");
                for (int i = 0; i < 8; i++)
                {
                    stream.Write(marker, 0, marker.Length);
                    stream.Write(frame, 0, frame.Length);
                }
            }
        }

        internal static byte[] Pixels(string file, int w, int h)
        {
            using (var f = File.OpenRead(file))
            {
                var decoder = BitmapDecoder.Create(f, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                var pic = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Rgb24, null, 0);
                if (pic.PixelWidth != w || pic.PixelHeight != h) throw new IOException("对照图未达到预期尺寸");
                var result = new byte[w*h*3];
                pic.CopyPixels(result, w*3, 0);
                return result;
            }
        }
        static async Task<byte[]> Render(Mpv m, string folder, string mode, int i)
        {
            await m.Command("vf","set","@AuroraProbe:d3d11vpp=scale=2:scaling-mode=" + mode + ":format=nv12");
            var watch = Stopwatch.StartNew();
            do
            {
                await Task.Delay(100);
                var a = await m.Read("time-pos", "video-out-params", "vf", "seeking");
                var vf = a.Seq("vf").OfType<System.Collections.Generic.Dictionary<string,object>>()
                    .FirstOrDefault(x => x.Str("label") == "AuroraProbe" && x.Yes("enabled"));
                var output = a.Obj("video-out-params");
                if (!a.Yes("seeking") && a.Num("time-pos", -1) == 0 && output.Int("w") == 1280 && output.Int("h") == 720 &&
                    vf.Obj("params").Str("scaling-mode") == mode)
                {
                    string path = Path.Combine(folder, i + ".png");
                    await m.Command("screenshot-to-file", path, "video");
                    return await Task.Run(() => Pixels(path,1280,720));
                }
            } while (watch.Elapsed.TotalSeconds < 3);
            throw new IOException("滤镜状态或实测分辨率不符合预期");
        }

        public async Task Check(string exe, Surface display, IntPtr host, IProgress<string> progress)
        {
            Directory.CreateDirectory(Files.Config);
            Directory.CreateDirectory(Files.Cache);
            DisplayName = display.Name;
            LocalPlugin = PrivateImport.VfgReady;
            string scratch = Path.Combine(Files.Cache, "probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            string pattern = Path.Combine(scratch,"source.y4m");
            try
            {
                if (progress != null) progress.Report("检查内核、显卡和驱动");
                await Task.Run(() => {
                    Version = Run.Output(exe,"--version").Split(new[] {" Copyright", "\r", "\n"},StringSplitOptions.None)[0].Trim();
                    if (!Version.StartsWith("mpv ",StringComparison.OrdinalIgnoreCase))
                        throw new IOException("该文件未能返回有效的 mpv 版本");
                    Driver = Gpus();
                    Adapters = Run.Output(exe,"--d3d11-adapter=help");
                    RtxCandidate = Adapters.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        (String.IsNullOrEmpty(display.Adapter) || display.Adapter.IndexOf("RTX",StringComparison.OrdinalIgnoreCase) >= 0);
                    GenGpu = MotionPackage.CompatibleModel(display.Adapter ?? Adapters);
                    GenDriver = MotionPackage.RecentDriver(Driver);
                    string filters = Run.Output(exe,"--vf=help");
                    VS = filters.Contains("vapoursynth");
                    string vpp = filters.Contains("d3d11vpp") ? Run.Output(exe,"--vf=d3d11vpp=help") : "";
                    VpFilter = vpp.Contains("scaling-mode") && vpp.Contains("nvidia");
                    TrueHdr = vpp.Contains("nvidia-true-hdr");
                    Pattern(pattern);
                });
                RtxStatus = !RtxCandidate ? "当前显示器未检测到 RTX" : !VpFilter ? "内核缺少 NVIDIA 缩放滤镜" : "D3D11 不可用";
                if (progress != null) progress.Report("检查 D3D11 输出与超分滤镜");
                using (var m = new Mpv(exe, Engine.Aurora, "d3d11", true))
                {
                    try
                    {
                        await m.Start(pattern, host, 0, 1, 0, true);
                        var d = await m.Picture(0,6);
                        D3D = d.Str("current-gpu-context") == "d3d11";
                        if (D3D && RtxCandidate && VpFilter)
                        {
                            if (progress != null) progress.Report("对照测试帧，验证 RTX 实际处理");
                            var a = await Render(m, scratch, "standard", 0);
                            var b = await Render(m, scratch, "nvidia", 1);
                            var a2 = await Render(m, scratch, "standard", 2);
                            var b2 = await Render(m, scratch, "nvidia", 3);
                            await Task.Run(() => {
                                long diff = 0, noise = 0;
                                for (int i = 0; i < a.Length; i++)
                                {
                                    if (a[i] != b[i]) DiffChannels++;
                                    diff += Math.Abs(a[i] - b[i]);
                                    noise += Math.Abs(a[i]-a2[i]) + Math.Abs(b[i]-b2[i]);
                                }
                                MeanDiff = diff / (double)a.Length;
                                Vsr = MeanDiff > .05 && diff > 3 * noise;
                                RtxStatus = Vsr ? "两轮同帧对照通过" : "未检出稳定的 RTX 输出差异，请检查 NVIDIA App 视频设置";
                            });
                        }
                    }
                    catch (Exception e)
                    {
                        D3DError = Files.Brief(e);
                        if (RtxCandidate && VpFilter) RtxStatus = "RTX 自检未通过 · " + D3DError;
                    }
                }
                if (progress != null) progress.Report("检查 Vulkan 与可选补帧组件");
                using (var m = new Mpv(exe, Engine.Aurora, "vulkan", true))
                {
                    try
                    {
                        await m.Start(pattern, host, 0, 1, 0, true);
                        var d = await m.Picture(0,6);
                        Vulkan = d.Str("current-gpu-context") == "winvk";
                    }
                    catch (Exception e) { VulkanError = Files.Brief(e); }
                }
                Basic = !D3D && !Vulkan;
                Detail = Basic ? "已选择兼容输出，增强停用" : "播放环境检查完成";
            }
            finally
            {
                if (Files.Within(Files.Cache,scratch) && Directory.Exists(scratch)) Directory.Delete(scratch,true);
            }
        }
    }
}
