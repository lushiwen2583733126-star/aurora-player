// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Aurora
{
    // The legacy presets are an opt-in local extension, never copied to a
    // distribution. Only GLSL files the user chose to import can be requested.
    static class OptionalShaders
    {
        internal static readonly string[] Names={"","Adaptive Sharpen","Anime4K RU M","CuNNy 4×24 Soft",
            "FSRCNNX 16","NNEDI3 32","RAVU R2","ArtCNN C4F32"};
        internal static readonly string[] Relative={"",@"Adaptive_sharpen\Adaptive_sharpen_lite_RT.glsl",
            @"Anime4K\Anime4K_RU_M.glsl",@"CuNNy\CuNNy-4x24-SOFT.glsl","",
            @"NNEDI3\nnedi3_nns32_win8x4.glsl",@"RAVU\ravu_r2.glsl",""};
        internal static bool Optional(int i){return i>=1 && i<=6 && i!=4;}
        internal static string FileName(int i)
        {
            if(!Optional(i))throw new ArgumentOutOfRangeException("i");
            return Path.Combine(Files.Private,"GLSL",Path.GetFileName(Relative[i]));
        }
        internal static int Import(string root)
        {
            string dir=new[]{Path.Combine(root,@"mpv.lite\portable_config\shaders"),
                Path.Combine(root,@"portable_config\shaders"),Path.Combine(root,"shaders"),root}
                .FirstOrDefault(x=>Relative.Any(item=>item!="" && File.Exists(Path.Combine(x,item))));
            if(dir==null)throw new DirectoryNotFoundException("所选目录中没有可识别的着色器");
            Directory.CreateDirectory(Path.Combine(Files.Private,"GLSL"));
            int count=0;
            for(int i=1;i<=6;i++)
            {
                if(!Optional(i))continue;
                var file=new FileInfo(Path.Combine(dir,Relative[i]));
                if(!file.Exists || file.Length>16*1024*1024 || (file.Attributes&FileAttributes.ReparsePoint)!=0 ||
                   File.Exists(FileName(i)))continue;
                if(!File.ReadLines(file.FullName).Any(x=>x.StartsWith("//!HOOK ",StringComparison.Ordinal)))continue;
                File.Copy(file.FullName,FileName(i),false);
                count++;
            }
            return count;
        }
    }
    sealed partial class Shell
    {
        async Task ImportShaders()
        {
            if(Checking || installing || Player.Busy)return;
            var root=FolderDialog("选择可信的原版目录、mpv.lite 或 shaders 文件夹");
            if(root==null)return;
            if(MessageBox.Show(Window,"仅复制可识别的 5 种可选 GLSL 着色器，保留已有文件和原许可。着色器会在本机 GPU 上运行，请只选择可信且有权使用的来源。不会导入原配置或脚本。",
                "导入本机着色器",MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK)return;
            int count=await Task.Run(()=>OptionalShaders.Import(root));
            Report("新增 "+count+" 个本机着色器 · Ctrl+1、2、3、5、6 选择，已有文件保留");
        }
        async Task SelectLocalShader(string action)
        {
            int i;
            if(!Int32.TryParse(action.Substring(7),out i) || !OptionalShaders.Optional(i))return;
            if(Player.Engine==Engine.Neural){await Feedback("请先返回标准内核");return;}
            if(!File.Exists(OptionalShaders.FileName(i)))
            {await Feedback("缺少 "+OptionalShaders.Names[i]+" · 在设置中导入本机着色器");return;}
            var p=EditOptions;
            p.Motion=0;p.NeuralMode=0;p.Scene=Scene.Anime;p.ManualShader=i;
            Changed(false);
            await Feedback("本片 · "+OptionalShaders.Names[i]);
        }
    }
}