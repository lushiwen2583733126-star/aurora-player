// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Aurora
{
    sealed partial class Shell
    {
        static readonly string[] Aims={"流畅 · 跟随窗口","画质 · 当前屏幕","画质 · 固定 UHD"};
        static readonly int[] Ceilings={0,1080,1440,2160};
        static readonly double[] Factors={0,1,1.25,1.5,2,3,4};
        static readonly int[] Rates={0,1,2,4};
        static readonly string[] RateNames={"补帧关闭","自动 2× / 4×","最高 2×","最高 4×"};
        static readonly string[] Engines={"标准 · mpv","自选 · mpv","DLSS 5 + 超分"};
        static readonly double[] Speeds={.25,.5,.75,1,1.1,1.2,1.25,1.5,1.75,2,2.5,3};
        void PaintSpeed(double speed)
        {
            var box=Combo("Speed");
            int at=Array.FindIndex(Speeds,v=>Math.Abs(v-speed)<.0001);
            if(at<0)
            {
                if(box.Items.Count==Speeds.Length)box.Items.Add(new ComboBoxItem());
                ((ComboBoxItem)box.Items[Speeds.Length]).Content=speed.ToString("0.##")+"×";
                at=Speeds.Length;
            }
            else if(box.Items.Count>Speeds.Length)box.Items.RemoveAt(Speeds.Length);
            box.SelectedIndex=at;
        }
        static string FactorLabel(double n) { return n==0 ? "自动倍率" : n.ToString("0.##")+"×"; }
        Preferences CurrentOptions { get { return State.For(Player.Current); } }
        // Playback controls always copy on first edit. Only home/settings change global defaults.
        Preferences EditOptions
        {
            get
            {
                Film film=Player.Current;
                if (film==null) return State.Defaults;
                return film.Custom ?? (film.Custom=State.For(film).Copy());
            }
        }
        void Options(string name,IEnumerable<string> items,Action<int> handler)
        {
            var box=Combo(name);
            foreach (string label in items) box.Items.Add(new ComboBoxItem {Content=label});
            box.SelectionChanged+=(s,e)=>{ if(!uiSync && box.SelectedIndex>=0)handler(box.SelectedIndex); };
        }
        void ToggleOption(string name,Action<bool> change)
        {
            Box(name).Click+=(s,e)=>{ if(!uiSync) change(Box(name).IsChecked==true); };
        }
        void Choices(bool global)
        {
            Func<Preferences> get=()=>global ? State.Defaults : EditOptions;
            Options(global?"DefaultScene":"MorePreset",SceneNames,i=>{ get().ManualShader=0; get().Scene=(Scene)i; Player.RetryNeural(); Changed(global); });
            Options(global?"DefaultAim":"Aim",Aims,i=>{ get().Aim=(Aim)i; Changed(global); });
            Options(global?"DefaultCap":"Cap",Ceilings.Select(x=>x==0?"自动上限":x+"p"),i=>{ get().Ceiling=Ceilings[i]; Changed(global); });
            Options(global?"DefaultManual":"Manual",Factors.Select(FactorLabel),i=>{ get().Manual=Factors[i]; Changed(global); });
            Options(global?"DefaultMotion":"Motion",RateNames,i=>{ get().Motion=Rates[i]; Changed(global); });
            ToggleOption(global?"DefaultQualityFirst":"QualityFirst",on=>{ get().QualityFirst=on; Changed(global); });
            ToggleOption(global?"DefaultVsr":"AllowVsr",on=>{ get().Rtx=on; Changed(global); });
            ToggleOption(global?"DefaultHdr":"AllowHdr",on=>{ get().TrueHdr=on; Changed(global); });
        }
        void LinkSettings()
        {
            Choices(true); Choices(false);
            OnTask("DefaultLook",()=>EditLook(true));
            OnTask("FilmLook",()=>EditLook(false));
            ToggleOption("DefaultNeural",on=>{State.Defaults.NeuralMode=on?1:0;Player.RetryNeural();Changed(true);});
            ToggleOption("AutoNeural",on=>{EditOptions.NeuralMode=on?1:0;Player.RetryNeural();Changed(false);});
            ToggleOption("Custom",on=>{
                if(Player.Current==null)return;
                Player.Current.Custom=on?State.For(Player.Current).Copy():null;
                Changed(false);
            });
            Options("BufferMode",new[]{"精简缓冲","NVDEC 直解","原版兼容"},i=>{State.BufferMode=i;Dirty();Report("解码设置将在下次打开影片时生效");});
            System.Windows.RoutedEventHandler skipChanged=async (s,e)=>{
                bool enabled=Box("ChapterSkip").IsChecked==true;
                if(uiSync || State.SkipChapters==enabled)return;
                State.SkipChapters=enabled;Dirty();
                if(Player.Running)await Safe(()=>Player.Send("script-message-to","daily","aurora-skip",State.SkipChapters?"yes":"no"));
            };
            Box("ChapterSkip").Checked+=skipChanged;
            Box("ChapterSkip").Unchecked+=skipChanged;
            ToggleOption("AutoNext",on=>{ State.AutoNext=on; Dirty(); });
            Options("Preset",SceneNames,i=>{ EditOptions.ManualShader=0; EditOptions.Scene=(Scene)i; Player.RetryNeural(); Changed(false); });
            Options("Engine",Engines,async i=>await Safe(()=>SelectEngine((Engine)i)));
            Options("Speed",Speeds.Select(v=>v.ToString("0.##")+"×"),async i=>await Safe(async ()=>{
                if(i>=Speeds.Length)return;
                if (Player.Busy) { UpdateOptions(); return; }
                if (!Player.Running || await Player.Set("speed",Speeds[i]))
                { State.Speed=Speeds[i]; Dirty(); }
            }));
            On("Retry",()=>{ Player.Reconsider(true); Report("已重置本次降档，重新计算画质"); });
            On("QuickMotion",ToggleMotion);
            OnTask("Check",async ()=>{
                if (State.Engine!=Engine.Local) officialValid=await Task.Run(()=>Components.Valid(Components.Player));
                await Detect(State.Engine==Engine.Local?Engine.Local:Engine.Aurora);
            });
            OnTask("Bind",BindLocal);
            OnTask("Import",ImportPrivate);
            OnTask("ImportShaders",ImportShaders);
            OnTask("AddMotion",AcquireMotion);
            OnTask("SwitchCore",()=>SelectEngine(Engine.Aurora));
            On("Manage",ShowSetup);
            On("CancelSetup",()=>{ if (acquisition!=null)acquisition.Cancel(); else HideSetup(); });
            OnTask("GetMpv",()=>GetEngine(null));
            OnTask("ImportZip",async ()=>{
                string file=Pick("导入 mpv 0.42.0 官方 Windows x86_64 full 压缩包","官方 ZIP|*.zip",false).FirstOrDefault();
                if(file!=null) await GetEngine(file);
            });
            OnTask("LocalMpv",BindLocal);
            On("License",()=>Document("NOTICE.md"));
            On("Guide",()=>Document("README.md"));
            Find<TextBox>("SetupUrl").Text=Components.Url+"\nSHA-256   "+Components.ArchiveHash;
            UpdateOptions();
        }
        void Document(string name)
        {
            string file=Path.Combine(Files.Base,name);
            if (!File.Exists(file)) { Report("随包文档缺失，请检查解压目录"); return; }
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"notepad.exe"),Run.Quote(file)){UseShellExecute=false});
        }
        void Changed(bool global)
        {
            if (!global || Player.Current==null || Player.Current.Custom==null) Player.Reconsider(true);
            Dirty(); UpdateOptions();
            if (global && Player.Current!=null && Player.Current.Custom!=null) Report("已更新默认画质，当前影片仍使用单片设置");
            else Report((Player.Current!=null && Player.Current.Custom!=null?"仅本片":"默认画质")+" · "+SceneNames[(int)CurrentOptions.Scene]);
        }
        void ToggleMotion()
        {
            if (Player.Busy || Profile==null || !Profile.Motion || Player.Engine!=Engine.Aurora || CurrentOptions.Scene==Scene.Original)
            { Report("当前模式不可补帧，详情见画质与音轨"); return; }
            EditOptions.Motion=CurrentOptions.Motion==0?1:0; Changed(false);
        }
        void FillOptions(bool global)
        {
            var p=global?State.Defaults:CurrentOptions;
            bool regular=global || Player.Engine!=Engine.Neural;
            var look=Btn(global?"DefaultLook":"FilmLook");
            look.Content=(global?"":"DLSS 5 · ")+NeuralStyles.Names[p.NeuralStyle]+" · "+NeuralStyles.Loads[p.NeuralLoad];
            look.IsEnabled=PrivateImport.NeuralReady && (global || Player.Current!=null);
            var nr=Box(global?"DefaultNeural":"AutoNeural");
            nr.IsChecked=p.NeuralMode==1;
            nr.IsEnabled=regular && (global || Player.Current!=null) && (p.NeuralMode==1 ||
                (PrivateImport.NeuralReady && Profile!=null && Profile.RtxCandidate && (p.Scene==Scene.Auto || p.Scene==Scene.Film)));
            bool enhanced=regular && p.Scene!=Scene.Original;
            string[] controls=global?new[]{"DefaultScene","DefaultAim","DefaultCap","DefaultManual","DefaultMotion"}:
                new[]{"MorePreset","Aim","Cap","Manual","Motion"};
            var selected=new[]{(int)p.Scene,(int)p.Aim,Array.IndexOf(Ceilings,p.Ceiling),Array.IndexOf(Factors,p.Manual),Array.IndexOf(Rates,p.Motion)};
            for(int i=0;i<selected.Length;i++)
            {
                Combo(controls[i]).SelectedIndex=selected[i];
                Combo(controls[i]).IsEnabled=i==0?regular:enhanced;
            }
            bool canMotion=Profile!=null && Profile.Motion && (global || Player.Engine==Engine.Aurora);
            string mh=Profile==null ? "未配置播放内核" : !global && Player.Engine!=Engine.Aurora ? "补帧需要标准内核" : Profile.MotionStatus;
            if(canMotion)mh="使用 Vulkan 独立窗口，自动避开超出刷新率的倍率。补帧期间暂停超分。";
            if(p.Scene==Scene.Original) mh="原画质已关闭增强与补帧";
            var motion=Combo(controls[4]);
            motion.IsEnabled=enhanced && (canMotion || p.Motion!=0);
            motion.ToolTip=mh;
            foreach (var item in motion.Items.Cast<ComboBoxItem>().Skip(1)) item.IsEnabled=canMotion;
            Text(global?"DefaultMotionHint":"MotionHint").Text=mh;
            CheckBox vsr=Box(global?"DefaultVsr":"AllowVsr"), hdr=Box(global?"DefaultHdr":"AllowHdr");
            var quality=Box(global?"DefaultQualityFirst":"QualityFirst");quality.IsChecked=p.QualityFirst;quality.IsEnabled=regular;
            vsr.IsChecked=p.Rtx; hdr.IsChecked=p.TrueHdr;
            vsr.IsEnabled=regular && p.Scene==Scene.Auto && Profile!=null && Profile.Vsr;
            hdr.IsEnabled=(vsr.IsEnabled && p.Rtx || regular && p.Scene==Scene.Vsr && Profile!=null && Profile.Vsr) && Profile.TrueHdr && monitor!=null && monitor.Hdr;
            vsr.ToolTip=Profile==null ? "请先检测播放环境" : Profile.RtxStatus;
            hdr.ToolTip=hdr.IsEnabled ? "确认原生显示信号支持 HDR 后才会启用" : "需要通过 RTX 检测并使用已开启 HDR 的显示器与对应视频输出";
            Text(global?"DefaultHint":"RtxHint").Text=Profile==null ? "安装或选择内核后检测 RTX 支持" :
                p.Scene==Scene.Vsr ? "优先 RTX VSR。不可用或不适合时保留位深并使用通用缩放。" :
                p.Scene==Scene.Film ? "适合二次元 3D 建模和真人视频。开启自动 DLSS 5 后按条件切入，常规内核使用 FSRCNNX。" :
                p.Scene==Scene.Clean ? "柔和抑制低码率噪点。线条偏软时可选「老番修复」。" :
                p.Scene!=Scene.Auto ? "本场景不叠加 RTX。原生 HDR 和杜比视界优先保留源色彩。" :
                "根据多帧线条和纹理选模型。仅连续纹理画面按需尝试 RTX · " + Profile.RtxStatus;
        }
        void UpdateOptions()
        {
            uiSync=true;
            try
            {
                FillOptions(false); FillOptions(true);
                if (monitor!=null) Text("ScreenStatus").Text=monitor.Summary;
                Combo("Engine").SelectedIndex=(int)Player.Engine;
                bool local=File.Exists(State.LocalExe);
                var options=Combo("Engine").Items.OfType<ComboBoxItem>().ToArray();
                for(int i=0; i<options.Length; i++)
                {
                    options[i].IsEnabled=i==0?officialValid:i==1?local:PrivateImport.NeuralReady;
                    options[i].ToolTip=i==0?"可在设置中一键获取官方内核":i==1?"在设置中指定本地 mpv.exe":"在设置中导入本机独立渲染扩展";
                }
                PaintSpeed(State.Speed);
                Combo("Preset").SelectedIndex=(int)CurrentOptions.Scene;
                Combo("Preset").IsEnabled=Player.Current!=null && Player.Engine!=Engine.Neural;
                bool custom=Player.Current!=null && Player.Current.Custom!=null;
                bool online=Player.Current!=null && Player.Current.Network!=null;
                Box("Custom").Content=online?"仅当前网络会话":"只为本片保存";
                Box("Custom").IsEnabled=Player.Current!=null && !online && Player.Engine!=Engine.Neural;
                Box("Custom").IsChecked=custom;
                Box("ChapterSkip").IsChecked=State.SkipChapters;
                Combo("BufferMode").SelectedIndex=State.BufferMode;
                Box("AutoNext").IsChecked=State.AutoNext;
                Box("Rotate").IsChecked=State.Rotate;
                Text("Scope").Text=online?"画质调整不改变默认设置，网络地址不记入片库。":custom?"仅当前影片。关闭开关可恢复全局默认。":State.FolderChoice(Player.Current)>0?"场景跟随目录。这里的修改只为本片保存。":"跟随默认。这里的修改会自动只为本片保存。";
                Combo("Preset").ToolTip=Text("Scope").Text;
                Btn("QuickMotion").IsEnabled=Combo("Motion").IsEnabled && Profile!=null && Profile.Motion;
                Btn("QuickMotion").ToolTip=Text("MotionHint").Text;
                Btn("QuickMotion").Content=CurrentOptions.Motion==0?"补帧  关":"补帧  "+(CurrentOptions.Motion==1?"自动":CurrentOptions.Motion+"×");
                Mark(Btn("QuickMotion"),CurrentOptions.Motion!=0);
                Text("PolicyNote").Text=State.Defaults.Aim==Aim.Window ?
                    "窗口越小，处理负载越低。2× 模型按需运行一次，其余缩放由 mpv 完成。" :
                    "固定模型仍按实际画面选择。RTX 可先处理到工作目标再缩小至窗口，负载可能升高。";
                Btn("Check").IsEnabled=!Checking && !installing;
                Btn("AddMotion").IsEnabled=!Checking && !installing && Profile!=null && Profile.GenGpu && Profile.GenDriver && Profile.Vulkan && Profile.VS && !Profile.LocalPlugin;
                Btn("AddMotion").ToolTip=Profile==null?"请先配置内核":Profile.MotionStatus;
                Btn("SwitchCore").IsEnabled=officialValid && State.Engine!=Engine.Aurora;
                Btn("Import").IsEnabled=!(PrivateImport.NeuralReady && PrivateImport.VfgReady) && !Checking;
                Text("LocalHint").Text="VFG "+(PrivateImport.VfgReady?"已导入":"未安装")+
                    "  ·  ReShade "+(PrivateImport.NeuralReady?"已导入":"未安装")+"。扩展仅供本机使用，勿将 runtime 或 data 打包分享。";
                Text("KernelStatus").Text=Checking?"检测中…":Profile==null?"需要获取或选择内核":
                    (State.Engine==Engine.Local?"自选内核  ·  ":"官方内核  ·  ")+Profile.Version+
                    (officialValid && State.Engine!=Engine.Local?"   /   SHA-256 已验证":"");
                Text("DeviceStatus").Text=Profile==null?"影片保留在本机。可选择官方 ZIP 离线导入。":Profile.Driver+"\n"+
                    "D3D11 "+(Profile.D3D?"通过":"不可用")+"   ·   Vulkan "+(Profile.Vulkan?"通过":"不可用")+
                    "   ·   VSR 滤镜 "+(Profile.VpFilter?"支持":"未发现")+"   ·   VapourSynth 接口 "+(Profile.VS?"支持":"未发现")+
                    "\n"+Profile.RtxStatus+(Profile.Vsr?"   ·   RGB 平均差 "+Profile.MeanDiff.ToString("0.00")+" / 255":"");
                Text("Badge").Text=monitor==null?"Aurora  0.5.2":monitor.Width+" × "+monitor.Height+
                    (monitor.Hz>0?"   ·   "+monitor.Hz.ToString("0.##")+" Hz":"")+"    /    "+(Profile==null?"Aurora  0.5.2":Profile.Version);
                Find<System.Windows.Shapes.Ellipse>("Signal").SetResourceReference(System.Windows.Shapes.Shape.FillProperty,Profile==null?"Warn":"Accent");
                PaintPlayerOptions();
            }
            finally { uiSync=false; }
        }

        public async Task<Probe> Inspect(string exe)
        {
            var probe=new Probe();
            await probe.Check(exe,Display.Current(hwnd,IntPtr.Zero),testHost.Hwnd,new Progress<string>(Report));
            return probe;
        }
        public async Task Detect(Engine kind)
        {
            if(Checking || closing)return;
            Checking=true; UpdateOptions();
            try
            {
                string exe=Player.PathFor(kind);
                if (kind==Engine.Aurora && !officialValid || !File.Exists(exe))
                {
                    Profile=null; Report("尚无可用播放内核，请在设置中获取"); return;
                }
                var probe=await Inspect(exe);
                if(closing)return;
                Profile=probe; Player.Info=probe;
                Player.Reconsider(true);
                // Plain wording for the status bar; the measured detail stays in Settings.
                Report(probe.Detail+" · "+(probe.Vsr?"RTX 视频超分可用":probe.RtxStatus));
            }
            catch (Exception e) { Report("内核检查失败 · "+Files.Brief(e)); }
            finally
            {
                Checking=false;
                if(!closing){ UpdateOptions(); if(Page=="Home")Home(); }
            }
        }
        async Task SelectEngine(Engine kind)
        {
            if (Player.Busy || Checking || installing) { UpdateOptions(); Report("请等待当前播放操作完成"); return; }
            string exe=Player.PathFor(kind);
            if (kind==Engine.Aurora && !officialValid) { ShowSetup(); return; }
            if (!File.Exists(exe)) { Report("请先在设置中添加该内核"); UpdateOptions(); return; }
            var profile=Profile;
            Checking=true; UpdateOptions();
            try
            {
                if (kind!=Engine.Neural && (profile==null || kind!=State.Engine || kind==Engine.Local))
                    profile=await Inspect(exe);
                if (profile==null) { Report("请先配置标准播放内核"); return; }
                if (Player.Running)
                {
                    Navigate("Player"); Window.UpdateLayout();
                    if (!await Player.Open(Player.Current,kind,profile))return;
                }
                if(Player.Running)
                {
                    EditOptions.NeuralMode=kind==Engine.Neural?2:0;
                    if(kind==Engine.Neural){EditOptions.Motion=0;EditOptions.TrueHdr=false;}
                    Player.RetryNeural();
                }
                if((!Player.Running || Player.Current.Network==null) && kind!=Engine.Neural) State.Engine=kind;
                if(!Player.Running && kind==Engine.Neural){Report("请先播放影片再选择独立增强");return;}
                Profile=profile; Player.Info=profile;
                if(!Player.Running) Report("已选择 "+Engines[(int)kind]);
                Dirty();
            }
            finally { Checking=false; UpdateOptions(); if(Page=="Home")Home(); }
        }
        async Task BindLocal()
        {
            string chosen=Pick("选择可信的 mpv.exe。仅使用该程序，不加载它的个人配置","mpv.exe|mpv.exe",false).FirstOrDefault();
            if (chosen==null) return;
            if (!String.Equals(Path.GetFileName(chosen),"mpv.exe",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 mpv.exe");
            if (File.Exists(Path.Combine(Path.GetDirectoryName(chosen),"dxgi.dll")))
                throw new InvalidDataException("含注入插件的目录请通过“导入本机扩展”隔离使用");
            if (MessageBox.Show(Window,"将运行你选定的本地程序进行检测。仅在信任该程序及同目录动态库时继续。\n\n"+chosen,
                "绑定本机内核",MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK)return;
            string previous=State.LocalExe;
            State.LocalExe=chosen;
            try { await SelectEngine(Engine.Local); }
            catch (Exception) { State.LocalExe=previous; UpdateOptions(); throw; }
            if (State.Engine!=Engine.Local) { State.LocalExe=previous; UpdateOptions(); return; }
            HideSetup();
            if (pendingFilm!=null) await StartFilm(pendingFilm);
        }

        void ShowSetup()
        {
            if (setupShown || Checking || installing) return;
            setupShown=true; visibleBeforeSetup=slot;
            foreach (var h in hosts) h.Visibility=Visibility.Hidden;
            Show("Setup",true);
            Chrome(false);
            Text("SetupTitle").Text=officialValid?"检查或修复播放内核":"准备播放内核";
            Text("SetupNote").Text="本次操作只写入便携目录，不需要管理员权限。";
            Find<ProgressBar>("Progress").Value=0;
            Btn("GetMpv").Focus();
        }
        void HideSetup()
        {
            if (!setupShown) return;
            setupShown=false; Show("Setup",false);
            Chrome(true);
            if (Player.Running && !Player.Session.Detached && visibleBeforeSetup>=0) SwitchHost(slot);
            if (Page=="Home") Home();
        }
        public async Task GetEngine(string zip)
        {
            if (installing || Checking) return;
            if (Player.Running && Player.Engine==Engine.Aurora)
            {
                Text("SetupNote").Text="标准内核正在播放。请先退出并重新打开 Aurora，再执行修复。"; return;
            }
            installing=true;
            acquisition=new CancellationTokenSource(TimeSpan.FromMinutes(5));
            foreach(var n in new[]{"GetMpv","ImportZip","LocalMpv"}) Btn(n).IsEnabled=false;
            bool success=false;
            try
            {
                Text("SetupNote").Text=zip==null?"从 mpv 官方发行页下载…":"正在校验本地压缩包…";
                var bar=Find<ProgressBar>("Progress");
                bar.Value=0;
                await Components.Install(zip,new Progress<int>(x=>{
                    if(installing) { bar.Value=x; Text("SetupNote").Text=x>=95?"正在校验内核并准备启动…":"正在下载   "+x+"%"; }
                }),acquisition.Token);
                officialValid=Components.Valid(Components.Player); success=officialValid;
            }
            catch(OperationCanceledException) { Text("SetupNote").Text="已取消或超时，原有内核保留。"; }
            catch(Exception e) { Text("SetupNote").Text=Files.Brief(e)+"。可从上方地址手动下载，再导入 ZIP。"; }
            finally
            {
                installing=false; acquisition.Dispose(); acquisition=null;
                foreach(var n in new[]{"GetMpv","ImportZip","LocalMpv"}) Btn(n).IsEnabled=true;
            }
            if (success && !closing)
            {
                HideSetup();
                if (!Player.Running) { State.Engine=Engine.Aurora; await Detect(Engine.Aurora); Dirty(); }
                else await SelectEngine(Engine.Aurora);
                if (pendingFilm!=null && Profile!=null) await StartFilm(pendingFilm);
            }
        }
        public async Task ImportPrivate()
        {
            if(Checking || Player.Busy || installing)return;
            var root=FolderDialog("选择包含 mpv.lite 或 mpv-dlss5 的可信原版根目录");
            if (root==null)return;
            bool vfg=!PrivateImport.VfgReady && Directory.Exists(Path.Combine(root,@"mpv.lite\portable_config\extensions\nvidia-interp"));
            bool dlss=!PrivateImport.NeuralReady && File.Exists(Path.Combine(root,@"mpv-dlss5\dxgi.dll"));
            if (!vfg && !dlss) { Report("未发现可新增的兼容扩展，已导入的目录不会覆盖"); return; }
            var prompt="仅从所选目录复制"+(vfg?" VFG 运行库（约 231 MiB）":"")+(dlss?" ReShade 及独立内核（约 449 MiB）":"")+
                "，不改动原安装。启用时会执行这些本机组件。请确认来源可信、你已取得相应许可，并且不会对外分享扩展副本。";
            if (MessageBox.Show(Window,prompt,"导入本机扩展",MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK)return;
            Checking=true; UpdateOptions();
            try
            {
                Report("正在导入本机扩展…");
                await Task.Run(()=>PrivateImport.Import(root,vfg,dlss));
                if(Profile!=null)Profile.LocalPlugin=PrivateImport.VfgReady;
                Report("本机扩展已就绪，请在下一次打开影片时启用");
            }
            finally { Checking=false; UpdateOptions(); }
        }
    }
}
