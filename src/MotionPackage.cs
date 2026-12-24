// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Aurora
{
    static class MotionPackage
    {
        public const string Bridge="https://github.com/WhiteBr1ck/MyPlayerGO/releases/download/extensions/nvidia-interp-1.0.zip";
        public const string Wheel="https://pypi.nvidia.com/nvidia-vfx/nvidia_vfx-0.2.1.0-cp312-abi3-win_amd64.whl";
        public const string Terms="https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-software-license-agreement/";
        public const string Product="https://www.nvidia.com/en-us/agreements/enterprise-software/product-specific-terms-for-ai-products/";
        const string ZipHash="8514bf8d8ca32c105c8ca81330b6018c53cf1e420543e49245f13be9ef12d9ca";
        const string WheelHash="2170cb0ae71e6bfe8524b7945dd21c6a81dbb3cb9292daa803cda2cb38b2f69d";
        public static bool CompatibleModel(string name)
        {
            return Regex.IsMatch(name ?? "",@"\bRTX\s*(?:40\d\d|50\d\d|[^\r\n/]*(?:Ada|Blackwell))\b",RegexOptions.IgnoreCase);
        }
        public static bool RecentDriver(string names)
        {
            var m=Regex.Match(names??"", @"NVIDIA[^/]*?\d+\.\d+\.\d*(\d)\.(\d{4})\b",RegexOptions.IgnoreCase);
            return m.Success && Int32.Parse(m.Groups[1].Value+m.Groups[2].Value)>=57065;
        }
        static void Unpack(string zip,string hash,string dest,bool sdk)
        {
            using (var stream=File.OpenRead(zip))
            {
                if (Files.Sha(stream)!=hash) throw new InvalidDataException("补帧包校验失败，未安装");
                stream.Position=0;
                using (var archive=new ZipArchive(stream,ZipArchiveMode.Read))
                foreach(var entry in archive.Entries)
                {
                    string n=entry.FullName;
                    if (entry.Name=="" || n=="vfg.vpy" || n=="python.exe") continue;
                    if (sdk)
                    {
                        if (n.StartsWith("nvvfx/libs/") && new[]{"NVCVImage.dll","NVVideoEffects.dll","cudart64_12.dll","nvVFXVideoFrameGeneration.dll"}.Contains(entry.Name))
                            n="libs/"+entry.Name;
                        else if (n.Contains(".dist-info/licenses/")) n="licenses/nvidia/"+entry.Name;
                        else continue;
                    }
                    string path=Path.GetFullPath(Path.Combine(dest,n));
                    if (!Files.Within(dest,path)) throw new InvalidDataException("扩展路径无效");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using(var input=entry.Open())
                    using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write))input.CopyTo(output);
                }
            }
        }
        public static async Task Install(IProgress<int> progress,CancellationToken cancel)
        {
            if(Directory.Exists(PrivateImport.Vfg)) throw new IOException("扩展目录已存在，未覆盖");
            string temp=Path.Combine(Files.Private,"vfg-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            string libs=Path.Combine(temp,"files"), a=Path.Combine(temp,"bridge.zip"), b=Path.Combine(temp,"vfx.whl");
            try
            {
                await Components.Download(a,null,cancel,Bridge,8211852);
                await Task.Run(()=>Unpack(a,ZipHash,libs,false),cancel);
                await Components.Download(b,progress,cancel,Wheel,187784944);
                await Task.Run(()=>Unpack(b,WheelHash,libs,true),cancel);
                cancel.ThrowIfCancellationRequested();
                if(!File.Exists(Path.Combine(libs,@"libs\nvVFXVideoFrameGeneration.dll")))throw new IOException("SDK 结构不匹配");
                Directory.Move(libs,PrivateImport.Vfg);
            }
            finally { if(Files.Within(Files.Private,temp)&&Directory.Exists(temp))Directory.Delete(temp,true); }
        }
    }

    sealed partial class Shell
    {
        async Task AcquireMotion()
        {
            if(Checking || installing || Profile==null || Profile.LocalPlugin)return;
            if(MessageBox.Show(Window,"将下载 MyPlayerGO 1.0 补帧桥及 NVIDIA VFX 0.2.1.0（合计约 187 MiB），校验后放入本机便携目录。请先阅读随包 NOTICE.md 的来源及许可。\n\n"+
                MotionPackage.Terms+"\n\n"+MotionPackage.Product+"\n\n已阅读并同意相关条款，继续下载？",
                "可选 AI 补帧",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
            installing=true;
            Btn("AddMotion").IsEnabled=false;
            acquisition=new CancellationTokenSource(TimeSpan.FromMinutes(8));
            try
            {
                Report("正在获取补帧桥接组件…");
                await MotionPackage.Install(new Progress<int>(v=>Report("正在获取 NVIDIA VFX · "+v+"%")), acquisition.Token);
                Profile.LocalPlugin=PrivateImport.VfgReady;
                Report("补帧已就绪，请重新打开影片后启用");
            }
            finally { acquisition.Dispose(); acquisition=null; installing=false; UpdateOptions(); }
        }
    }
}
