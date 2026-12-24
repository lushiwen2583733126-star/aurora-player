// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Aurora
{
    public static class Components
    {
        public const string Version = "0.42.0";
        public const string Url = "https://github.com/mpv-player/mpv/releases/download/v0.42.0/mpv-v0.42.0-x86_64-w64-mingw32-full.zip";
        public const string ArchiveHash = "c7d4ff6a67dd33659f71d81efa56335fea2213c7522fd67235f3abf0d9ea1dbd";
        public const string ExeHash = "dd3e3adb8987bf88fc26d5f7d9cf9b5b096980f86b63698c3b1e2f34c654fe3b";
        public const long Bytes = 65699428;
        public const long ImageBytes = 159645696;
        public static readonly string Root = Path.Combine(Files.Runtime, "mpv-" + Version);
        public static readonly string Player = Path.Combine(Root, "mpv.exe");

        public static bool Valid(string path)
        {
            return File.Exists(path) && new FileInfo(path).Length == ImageBytes && Files.Sha(path) == ExeHash;
        }

        internal static async Task Download(string temp, IProgress<int> status, CancellationToken token, string location = Url, long size = Bytes)
        {
            using (var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, SslProtocols = System.Security.Authentication.SslProtocols.Tls12 }))
            {
                http.Timeout = TimeSpan.FromMinutes(4);
                http.DefaultRequestHeaders.UserAgent.ParseAdd("AuroraPlayer/0.3");
                var uri = new Uri(location);
                bool nvidia = uri.Host=="pypi.nvidia.com";
                for (int i = 0; i < 6; i++)
                {
                    if (uri.Scheme != Uri.UriSchemeHttps ||
                        !(nvidia ? uri.Host.EndsWith(".nvidia.com",StringComparison.OrdinalIgnoreCase) :
                            uri.Host == "github.com" || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("内核下载地址不在许可范围");
                    using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    {
                        if ((int)response.StatusCode >= 300 && (int)response.StatusCode <= 399 && response.Headers.Location != null)
                        {
                            uri = new Uri(uri, response.Headers.Location);
                            continue;
                        }
                        response.EnsureSuccessStatusCode();
                        byte[] buf = new byte[128 * 1024];
                        long written = 0;
                        int previous = -1;
                        using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, buf.Length, true))
                        {
                            int n;
                            while ((n = await input.ReadAsync(buf, 0, buf.Length, token).ConfigureAwait(false)) > 0)
                            {
                                written += n;
                                if (written > size) throw new InvalidDataException("安装包大小异常");
                                await file.WriteAsync(buf, 0, n, token).ConfigureAwait(false);
                                int percent = (int)(written * 95 / size);
                                if (status != null && previous != percent) status.Report(percent);
                                previous = percent;
                            }
                        }
                        return;
                    }
                }
                throw new InvalidDataException("下载多次重定向，请使用官方离线包");
            }
        }

        public static async Task Install(string localZip, IProgress<int> status, CancellationToken token)
        {
            Directory.CreateDirectory(Root);
            var unique = Guid.NewGuid().ToString("N");
            var temp = Path.Combine(Root, unique + ".part");
            var stage = Path.Combine(Root, unique + ".tmp");
            try
            {
                if (String.IsNullOrEmpty(localZip)) await Download(temp, status, token).ConfigureAwait(false);
                else if (!File.Exists(localZip)) throw new FileNotFoundException("未找到内核压缩包");
                await Task.Run(() => {
                    using (var input = File.OpenRead(String.IsNullOrEmpty(localZip) ? temp : localZip))
                    {
                        if (input.Length != Bytes || Files.Sha(input) != ArchiveHash)
                            throw new InvalidDataException("压缩包 SHA-256 不匹配，未安装。请选择官方 x86_64 full 0.42.0 ZIP");
                        token.ThrowIfCancellationRequested();
                        if (status != null) status.Report(97);
                        input.Position = 0;
                        using (var z = new ZipArchive(input, ZipArchiveMode.Read))
                        {
                            var image = z.GetEntry("mpv.exe");
                            if (image == null || image.Length != ImageBytes) throw new InvalidDataException("内核结构异常");
                            using (var dest = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
                            using (var source = image.Open()) source.CopyTo(dest);
                        }
                    }
                    if (!Valid(stage)) throw new InvalidDataException("mpv.exe 校验失败，已保留原版");
                    token.ThrowIfCancellationRequested();
                    if (File.Exists(Player)) File.Replace(stage, Player, Player + ".bak");
                    else File.Move(stage, Player);
                    if (status != null) status.Report(100);
                }, token).ConfigureAwait(false);
            }
            finally
            {
                if (File.Exists(stage)) File.Delete(stage);
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
    }

    // Only explicit, trusted local imports. No copying of settings_state, cache,
    // user scripts, histories, arbitrary plugin trees, network headers or cookies.
    public static class PrivateImport
    {
        public static readonly string Vfg = Path.Combine(Files.Private, "VFG");
        public static readonly string Dlss = Path.Combine(Files.Private, "ReShade");
        public static readonly string NativePlayer = Path.Combine(Dlss, "mpv.exe");
        static readonly string[] VS = {
            "VSScript.dll", "portable.vs", "python312.dll", "python312.zip", "python3.dll",
            @"Lib\site-packages\vapoursynth.dll", @"Lib\site-packages\vapoursynth.pyd",
            "_ctypes.pyd", "libffi-8.dll", "_socket.pyd", "select.pyd", "_queue.pyd",
            "_overlapped.pyd", "_asyncio.pyd", "_multiprocessing.pyd", "_decimal.pyd",
            "_bz2.pyd", "_lzma.pyd", "_hashlib.pyd", "_ssl.pyd", "libcrypto-3.dll", "libssl-3.dll"
        };
        static readonly string[] Libs = { "cudart64_12.dll", "NVCVImage.dll", "nvVFXVideoFrameGeneration.dll", "NVVideoEffects.dll" };
        static readonly string[] Crt = {
            "msvcp140.dll","msvcp140_1.dll","msvcp140_2.dll","vcruntime140.dll","vcruntime140_1.dll",
            "vcruntime140_threads.dll","concrt140.dll","d3dcompiler_43.dll","msvcp140_atomic_wait.dll"
        };
        static readonly string[] Addons = {
            "mpv.exe","dxgi.dll","dlss5-feed.addon64","renodx-dlss5.addon64","nvngx_dlss.dll",
            "nvngx_dlssnr.dll",@"reshade-shaders\Shaders\DLSS5_Feed.fx",@"reshade-shaders\Shaders\lumenite_Kernel.fx",
            @"reshade-shaders\Shaders\ReShade.fxh",@"reshade-shaders\Shaders\ReShadeUI.fxh",
            @"reshade-shaders\Shaders\DrawText.fxh",@"reshade-shaders\Textures\lumenite_bluenoise256.png",
            @"reshade-shaders\Shaders\include\lumenite_ColorManagement.fxh",
            @"reshade-shaders\Shaders\include\lumenite_Compute.fxh",
            @"reshade-shaders\Shaders\include\lumenite_Helpers.fxh",
            @"reshade-shaders\Shaders\include\lumenite_Projections.fxh"
        };
        public static bool CommunityBridge { get { return File.Exists(Path.Combine(Vfg, "python315._pth")); } }
        public static bool VfgReady
        {
            get {
                if (CommunityBridge)
                    return new[]{ "python315.dll", "python315.zip", "python3.dll", "vsvfx.dll", "vfg-worker.exe",
                        @"Lib\site-packages\vapoursynth\vsscript.dll", @"Lib\site-packages\vapoursynth\libvapoursynth.dll" }
                        .Concat(Libs.Select(n => "libs\\" + n)).All(f => File.Exists(Path.Combine(Vfg,f)));
                return VS.Take(7).Concat(new[] {"vfg-worker.exe","vsvfx.dll","python312._pth"})
                    .Concat(Libs.Select(n => "libs\\" + n)).All(f => File.Exists(Path.Combine(Vfg,f))); }
        }
        public static bool NeuralReady { get { return Addons.All(f => File.Exists(Path.Combine(Dlss,f))); } }

        static bool Copy(string src, string dst, string name, bool required = true)
        {
            var file = Path.Combine(src, name);
            if (!File.Exists(file))
            {
                if (required) throw new FileNotFoundException("本机组件不完整，缺少 " + name);
                return false;
            }
            for (var p = file; Files.Within(src, p); p = Path.GetDirectoryName(p))
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("不导入链接文件 " + name);
            string result = Path.Combine(dst, name);
            Directory.CreateDirectory(Path.GetDirectoryName(result));
            File.Copy(file, result, false);
            return true;
        }

        public static void Import(string folder, bool vfg, bool neural)
        {
            if (!vfg && !neural) throw new ArgumentException("没有选择本机扩展");
            string lite = Path.Combine(folder,"mpv.lite"), rich = Path.Combine(folder,"mpv-dlss5");
            if ((vfg && Directory.Exists(Vfg)) || (neural && Directory.Exists(Dlss)))
                throw new IOException("本机扩展已存在，未覆盖。可在全新解压的目录重新导入");
            Directory.CreateDirectory(Files.Private);
            var work = Path.Combine(Files.Private, "import-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                if (vfg)
                {
                    string dst = Path.Combine(work, "VFG");
                    string ext = Path.Combine(lite, "portable_config", "extensions");
                    foreach (var file in VS) Copy(lite, dst, file);
                    foreach (var file in Crt) Copy(lite, dst, file, false);
                    foreach (var name in new[] { "vfg-worker.exe", "vsvfx.dll", "LICENSE.txt", "NOTICE.txt" })
                        Copy(Path.Combine(ext, "nvidia-interp"), dst, name);
                    var sdk = Path.Combine(ext, "nvidia-vfx");
                    foreach (var lib in Libs) Copy(Path.Combine(sdk, "nvvfx", "libs"), Path.Combine(dst, "libs"), lib);
                    foreach (var text in new[] {"NVIDIA-Open-Model-License-Agreements-24-10-2025.pdf",
                        "NVIDIA-Software-License-Agreement-2025.05.05.pdf","THIRD_PARTY.md","ThirdPartyLicenses_VFX_SDK.txt",
                        "product-specific-terms-for-nvidia-ai-products-2025.05.05.pdf"})
                        Copy(Path.Combine(sdk, @"nvidia_vfx-0.2.1.0.dist-info\licenses\packaging"), Path.Combine(dst, "licenses"), text, false);
                    Files.Write(Path.Combine(dst, "python312._pth"), "python312.zip\r\n.\r\nLib\\site-packages\r\n");
                    Directory.CreateDirectory(Path.Combine(dst, "vs-plugins"));
                    Directory.CreateDirectory(Path.Combine(dst, "vs-coreplugins"));
                }
                if (neural)
                {
                    string dst = Path.Combine(work, "ReShade");
                    foreach (var file in Addons) Copy(rich, dst, file);
                    foreach (var file in Crt) Copy(rich, dst, file, false);
                    var feed = File.ReadLines(Path.Combine(rich, "dlss5-feed.cfg")).Where(x =>
                        Regex.IsMatch(x, @"^(?:\[[a-zA-Z0-9_. -]+\]|[a-zA-Z_0-9]+\s*=\s*[-0-9.]+)\s*$"));
                    Files.Write(Path.Combine(dst,"dlss5-feed.cfg"), String.Join("\r\n", feed) + "\r\n");
                    var tuning = File.ReadLines(Path.Combine(rich, "ReShade.ini")).Where(x =>
                        Regex.IsMatch(x, @"^(NeuralUplift|NR[A-Za-z0-9_]+)\s*=\s*[-0-9., ]+$"));
                    Files.Write(Path.Combine(dst, "ReShade.ini"),
                        "[GENERAL]\r\nEffectSearchPaths=.\\reshade-shaders\\Shaders\r\nTextureSearchPaths=.\\reshade-shaders\\Textures\r\n" +
                        "IntermediateCachePath=.\\cache\r\nPresetPath=.\\ReShadePreset.ini\r\n[INPUT]\r\nKeyOverlay=36,0,0,0\r\n" +
                        "[RenoDX.DLSS5]\r\n" + String.Join("\r\n",tuning) + "\r\n");
                    Files.Write(Path.Combine(dst, "ReShadePreset.ini"),
                        "Techniques=Lumenite_Kernel,DLSS5_Feed\r\nTechniqueSorting=Lumenite_Kernel,DLSS5_Feed\r\n");
                    Directory.CreateDirectory(Path.Combine(dst, "cache"));
                }
                if (vfg) Directory.Move(Path.Combine(work, "VFG"), Vfg);
                if (neural) Directory.Move(Path.Combine(work, "ReShade"), Dlss);
            }
            finally
            {
                if (Directory.Exists(work) && Files.Within(Files.Private, work) && Path.GetFileName(work).StartsWith("import-"))
                    Directory.Delete(work, true);
            }
        }

        public static string NeuralStatus(DateTime startedUtc)
        {
            string setting = "配置未知", delivery = "待检测送帧";
            try
            {
                string ini = File.ReadAllText(Path.Combine(Dlss, "ReShade.ini"));
                Match m = Regex.Match(ini, @"(?m)^NeuralUplift\s*=\s*([01])");
                if (m.Success) setting = "配置" + (m.Groups[1].Value == "1" ? "开" : "关");
                string log = Path.Combine(Dlss, "dlss5-feed.log");
                if (File.Exists(log) && File.GetLastWriteTimeUtc(log) >= startedUtc)
                {
                    using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = new StreamReader(fs))
                    {
                        if (fs.Length > 256000) fs.Position = fs.Length - 256000;
                        var logText = reader.ReadToEnd();
                        if (Regex.IsMatch(logText, @"frame \d+ delivered")) delivery = "插件已交付帧";
                        else if (logText.Contains("first frame fed")) delivery = "已检测到送帧";
                    }
                }
            }
            catch (IOException) { delivery = "状态文件暂不可读"; }
            return setting + " · " + delivery + "，不代表神经渲染成功";
        }
    }
}
