// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly:System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8",FrameworkDisplayName=".NET Framework 4.8")]
[assembly:AssemblyTitle("Aurora Player")]
[assembly:AssemblyProduct("Aurora Player")]
[assembly:AssemblyDescription("极光放映室 · 本地与网络播放 · 自适应画质增强")]
[assembly:AssemblyInformationalVersion("0.5.2")]
[assembly:AssemblyVersion("0.5.2.0")]
[assembly:AssemblyFileVersion("0.5.2.0")]
[assembly:AssemblyCopyright("Aurora Player contributors, GPL-3.0-or-later")]

namespace Aurora
{
    static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            string incoming=null;
            if (args.Length==1 && args[0]=="--cat-stdin")
            {
                try { incoming=CaptureInbox.Stdin(); }
                catch(Exception ex) { Trace.TraceWarning("Input rejected: "+ex.GetType().Name); return 2; }
                args=new string[0];
            }
            using (var gate = new Mutex(false, @"Local\Aurora-" + Files.Key(Files.Base.ToUpperInvariant())))
            {
                bool owned;
                try { owned=gate.WaitOne(0); } catch (AbandonedMutexException) { owned=true; }
                if (!owned)
                {
                    if (incoming!=null) return CaptureInbox.Forward(incoming)?0:3;
                    string local=CaptureInbox.PackFiles(args);
                    if(local!=null && CaptureInbox.Forward(local))return 0;
                    MessageBox.Show("这个便携目录已有一个运行中的窗口，请在该窗口中打开影片或将视频拖入窗口。","Aurora Player");
                    return 0;
                }
                try
                {
                    Directory.CreateDirectory(Files.Data);
                    Directory.CreateDirectory(Files.Cache);
                    Directory.CreateDirectory(Files.Config);
                    var app=new Application();
                    var ui=new Shell(args);
                    app.DispatcherUnhandledException+=(s,e)=>{
                        ui.Report("操作未完成 · " + Files.Brief(e.Exception));
                        e.Handled=true;
                    };
                    using(var inbox=new CaptureInbox(text=>ui.Window.Dispatcher.BeginInvoke(new Action(()=>ui.ReceiveInput(text)))))
                    {
                        if(incoming!=null)ui.EnqueueStream(incoming);
                        incoming=null;
                        return app.Run(ui.Window);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("无法启动 Aurora。请将整个 ZIP 解压至可写目录。\n\n"+Files.Brief(ex),
                        "Aurora Player",MessageBoxButton.OK,MessageBoxImage.Error);
                    return 1;
                }
                finally { Mpv.StopAll(); gate.ReleaseMutex(); }
            }
        }
    }

    sealed partial class Shell
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr handle,int attr,ref int value,int size);
        public Window Window { get; private set; }
        public Playback Player { get; private set; }
        public Library State { get; private set; }
        public bool Ready { get; private set; }
        public bool Checking { get; private set; }
        public string Page { get; private set; }
        public Probe Profile { get; private set; }
        readonly VideoHost[] hosts={ new VideoHost(),new VideoHost() };
        readonly VideoHost testHost=new VideoHost();
        readonly DispatcherTimer tick=new DispatcherTimer();
        readonly DispatcherTimer persist=new DispatcherTimer();
        readonly Stopwatch clock=Stopwatch.StartNew();
        readonly string[] startup;
        IntPtr hwnd;
        int slot=-1;
        bool closing, uiSync, installing, officialValid, stepBusy, fullscreen, setupShown;
        double lastSave, lastWall, lastScreen, lastNotice;
        int visibleBeforeSetup;
        Surface monitor;
        Film pendingFilm;
        CancellationTokenSource acquisition;
        string loadNote;
        readonly string[] pageNames={"Home","LibraryPage","Player","SettingsPage"};
        readonly string[] navNames={"ToHome","ToLibrary","ToPlayer","ToSettings"};
        // Each src/ui/*.xaml root owns its own name scope; Find looks through the
        // window and every fragment, and caches the result.
        internal static readonly string[] PageParts={"Home","Library","Player","Settings"};
        readonly List<FrameworkElement> scopes=new List<FrameworkElement>();
        readonly Dictionary<string,object> named=new Dictionary<string,object>(StringComparer.Ordinal);
        public T Find<T>(string name) where T:class
        {
            object item;
            if(!named.TryGetValue(name,out item))
            {
                item=Window.FindName(name);
                for(int i=0;item==null && i<scopes.Count;i++) item=scopes[i].FindName(name);
                if(item!=null) named[name]=item;
            }
            var result=item as T;
            if (result==null) throw new InvalidOperationException("控件缺失 " + name);
            return result;
        }
        static object LoadPart(string name)
        {
            using (var xaml=Assembly.GetExecutingAssembly().GetManifestResourceStream("Aurora."+name+".xaml"))
            {
                if(xaml==null) throw new InvalidOperationException("界面资源缺失 "+name);
                return XamlReader.Load(xaml);
            }
        }
        // Shared by the app and test/UiChecks.cs. The theme must already be merged
        // into Application.Resources because fragments resolve styles while loading.
        internal static Window LoadUi(List<FrameworkElement> roots)
        {
            var window=(Window)LoadPart("Main");
            var pages=(Grid)window.FindName("Pages");
            foreach(string part in PageParts)
            {
                var root=(FrameworkElement)LoadPart(part);
                pages.Children.Add(root); roots.Add(root);
            }
            var dialogs=(FrameworkElement)LoadPart("Dialogs");
            ((Grid)window.FindName("Overlays")).Children.Add(dialogs); roots.Add(dialogs);
            return window;
        }
        // Selected state for Nav, Chip, Seg, CardButton and plain buttons.
        static void Mark(Control control,bool on) { control.Tag=on?"on":null; }
        void Chrome(bool enabled)
        {
            El("Pages").IsEnabled=enabled; El("Header").IsEnabled=enabled; El("Sidebar").IsEnabled=enabled;
        }
        Button Btn(string name) { return Find<Button>(name); }
        ComboBox Combo(string name) { return Find<ComboBox>(name); }
        CheckBox Box(string name) { return Find<CheckBox>(name); }
        TextBlock Text(string name) { return Find<TextBlock>(name); }
        FrameworkElement El(string name) { return Find<FrameworkElement>(name); }
        void Show(string name,bool yes) { El(name).Visibility=yes ? Visibility.Visible : Visibility.Collapsed; }
        void On(string name,Action action) { Btn(name).Click+=(s,e)=>action(); }
        void OnTask(string name,Func<Task> action) { Btn(name).Click+=async (s,e)=>await Safe(action); }
        static Brush Color(string value)
        {
            var brush=(Brush)new BrushConverter().ConvertFromString(value);
            brush.Freeze(); return brush;
        }
        // Theme colours are DynamicResource keys (Theme.cs). Only fixed colours that sit
        // on top of images or video may be built here.
        static readonly Brush Transparent=Brushes.Transparent;
        public void Report(string msg)
        {
            if (closing) return;
            Text("Notice").Text=msg; Text("Notice").ToolTip=msg; lastNotice=clock.Elapsed.TotalSeconds;
        }
        async Task Safe(Func<Task> task)
        {
            try { await task(); }
            catch (Exception e) { if (!closing) Report("操作未完成 · " + Files.Brief(e)); }
        }
        public Shell(string[] args)
        {
            startup=args;
            bool fresh=!File.Exists(Files.StatePath) && !File.Exists(Files.StatePath+".bak");
            State=Library.Load(Files.StatePath,out loadNote);
            if(fresh && PrivateImport.NeuralReady && NeuralPolicy.Enabled())
            {
                State.Defaults.NeuralMode=1;
                State.Defaults.Aim=Aim.Screen;
            }
            InstallTheme();
            Window=LoadUi(scopes);
            Palette.Scope(El("Player"),darkScope);
            Microsoft.Win32.SystemEvents.UserPreferenceChanged+=PreferenceChanged;
            var area=SystemParameters.WorkArea;
            Window.Width=Math.Max(Window.MinWidth,Math.Min(area.Width,State.WindowW));
            Window.Height=Math.Max(Window.MinHeight,Math.Min(area.Height,State.WindowH));
            if (State.Maximized) Window.WindowState=WindowState.Maximized;
            Window.SourceInitialized+=(s,e)=>{
                hwnd=new WindowInteropHelper(Window).Handle;
                UpdateCaption();
            };
            foreach (var h in hosts)
            {
                h.Visibility=Visibility.Hidden;
                Find<Grid>("Viewport").Children.Add(h);
            }
            Find<Grid>("ProbeSlot").Children.Add(testHost);
            Player=new Playback(State, n=>{hosts[n].Visibility=Visibility.Visible; Window.UpdateLayout();return hosts[n].Hwnd;}, SwitchHost, PlaybackScreen, Report);
            for (int i=0;i<navNames.Length;i++)
            {
                string page=pageNames[i];
                On(navNames[i],()=>{ if(page=="LibraryPage") ShowLibrary(0,null); else Navigate(page); });
            }
            LinkMedia(); LinkHome(); LinkSettings(); LinkSettingsPage(); LinkControls(); LinkStreams(); LinkViewport(); LinkDailyKeys(); LinkSidebar();
            PaintThemeToggle();
            Window.PreviewKeyDown+=Keys;
            Window.Closing+=(s,e)=>Shutdown();
            Window.Loaded+=async (s,e)=>await Safe(Initialize);
            Window.SizeChanged+=(s,e)=>Compact();
            tick.Interval=TimeSpan.FromMilliseconds(235);
            tick.Tick+=async (s,e)=>await Safe(Pulse);
            persist.Interval=TimeSpan.FromMilliseconds(430);
            persist.Tick+=(s,e)=>{ persist.Stop(); Save(); };
            Navigate("Home");
        }

        string[] queuedFiles;
        public void ReceiveInput(string text)
        {
            if(closing)return;
            if(text.StartsWith(CaptureInbox.LocalPrefix,StringComparison.Ordinal))
            {
                queuedFiles=CaptureInbox.UnpackFiles(text);
                if(Window.WindowState==WindowState.Minimized)Window.WindowState=WindowState.Normal;
                Window.Activate();
            }
            else EnqueueStream(text);
        }
        public async Task Initialize()
        {
            monitor=Display.Current(hwnd,IntPtr.Zero);
            tick.Start();
            Report("正在校验播放环境…");
            officialValid=await Task.Run(()=>Components.Valid(Components.Player));
            if (State.Engine==Engine.Neural) State.Engine=Engine.Aurora;
            if (State.Engine==Engine.Local && !File.Exists(State.LocalExe)) State.Engine=Engine.Aurora;
            if (!officialValid && State.Engine!=Engine.Local)
                State.Engine=File.Exists(State.LocalExe)?Engine.Local:Engine.Aurora;
            await Detect(State.Engine==Engine.Local ? Engine.Local : Engine.Aurora);
            if (closing) return;
            Ready=true;
            if (Page=="Home") Home();
            if (!String.IsNullOrEmpty(loadNote)) Report(loadNote);
            if (startup.Length>0)
            {
                await OpenPaths(startup);
            }
            else if (Profile==null) Report("首次使用请先获取官方内核，或选择本地 mpv.exe");
        }
        // Window-size dependent layout. Page-specific parts live next to each page.
        void Compact()
        {
            SideCompact(Window.ActualWidth<1100);
            double content=Window.ActualWidth-(sideCompact?68:232)-60;
            Show("NetworkLabel",content>=720);
            Show("SearchKey",Search.Text.Length==0 && content>=760);
            CompactHome(); CompactLibrary(); CompactPlayer();
        }
        Surface PlaybackScreen()
        {
            if (Player.Running && Player.Session.Detached && Player.Session.Window!=IntPtr.Zero)
                return Display.Current(Player.Session.Window,Player.Session.Window);
            return Display.Current(hwnd,hosts[Math.Max(0,slot)].Hwnd);
        }
        void SwitchHost(int index)
        {
            if(index!=slot) ReleasePointer();
            slot=index;
            for(int i=0;i<hosts.Length;i++)
                hosts[i].Visibility=i==index && !setupShown ? Visibility.Visible : Visibility.Hidden;
            Show("PlayerEmpty",index<0);
            if (index<0)
            {
                bool external=Player.Running && Player.Session.Detached;
                Text("WaitingTitle").Text=external ? (index==-2 ? "AI 补帧 · 流畅窗口" : "DLSS 5 · 二次元 3D 建模与真人视频") : "还没有播放影片";
                Text("WaitingDetail").Text=!external ? "打开文件，或将本地视频拖到这里" :
                    (index==-2 ? "为避免嵌入窗口的呈现限速，补帧开启时使用独立窗口。关闭补帧后自动返回这里。" :
                    "独立窗口播放，放大时按需叠加超分。F6 开关插件，Alt + 6 返回常规播放。");
                Btn("OpenHere").Content=external?"显示视频窗口":"选择影片";
            }
            if (index<0 && fullscreen) Full(false);
            else if(index>=0 && Player.ReturnToFull && !fullscreen)Full(true);
            SyncViewport();
        }
        string returnPage="Home";
        bool statusDark;
        public void Navigate(string page)
        {
            if (setupShown || closing) return;
            if (page!="Player" && fullscreen) Full(false);
            string previous=Page;
            if(page=="Player" && Page!="Player")
            {
                // Free page images while a film plays; each page restores its own on return.
                if(Page!=null) returnPage=Page;
                ReleaseHome(); ReleaseLibrary(); ReleaseSettings();
                images.Clear(); covers.Clear();
            }
            Page=page;
            for(int i=0;i<pageNames.Length;i++) Show(pageNames[i],pageNames[i]==page);
            PaintChrome();
            PaintSidebar();
            if (page=="Home") Home();
            else if (page=="LibraryPage") RefreshList();
            else if (page=="SettingsPage") { UpdateOptions(); Wallpapers(); }
            else if (page=="Player") { UpdateOptions(); PaintStatus(); }
            Compact();
            if(previous!=page && page!="Player") Reveal(El(page));
        }
        // The player page covers the whole window: no sidebar, no top bar, no canvas inset.
        void PaintChrome()
        {
            bool player=Page=="Player";
            Show("Sidebar",!player);
            Show("Header",!player);
            var sheet=Find<Border>("Sheet");
            sheet.Margin=player?new Thickness(0):new Thickness(0,8,8,8);
            sheet.CornerRadius=new CornerRadius(player?0:14);
            sheet.BorderThickness=new Thickness(player?0:1);
            sheet.SetResourceReference(Border.BackgroundProperty,player?"Bg.Player":"Bg.Canvas");
            if(statusDark!=player)
            {
                statusDark=player;
                Palette.Scope(El("Status"),player?darkScope:null);
            }
            PaintTitle();
            UpdateCaption();
        }
        void PaintTitle()
        {
            string title="首页";
            if(Page=="LibraryPage")
                title=folderScope!=null ? FolderLabel(folderScope) : new[]{"全部影片","继续观看","收藏","已看","未看"}[Math.Max(0,Math.Min(4,filter))];
            else if(Page=="SettingsPage") title="设置";
            else if(Page=="Player") title="正在播放";
            Text("PageTitle").Text=title;
            Text("PageTitle").ToolTip=Page=="LibraryPage" && folderScope!=null ? folderScope : null;
        }
        void Dirty() { if(!closing) { persist.Stop(); persist.Start(); sideDirty=true; } }
        void Save()
        {
            if (!fullscreen)
            {
                State.Maximized=Window.WindowState==WindowState.Maximized;
                if (Window.WindowState==WindowState.Normal)
                {
                    State.WindowW=Window.Width; State.WindowH=Window.Height;
                }
            }
            try { State.Save(Files.StatePath); lastSave=clock.Elapsed.TotalSeconds; }
            catch (Exception e)
            {
                if (closing) MessageBox.Show("无法保存播放状态。\n"+Files.Brief(e),"Aurora Player");
                else Report("无法保存状态 · "+Files.Brief(e));
            }
        }
        void Shutdown()
        {
            if (closing) return;
            closing=true; tick.Stop(); persist.Stop(); click.Stop(); ReleasePointer(); streams.Clear(); ClearStreamInput();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged-=PreferenceChanged;
            if (acquisition!=null) acquisition.Cancel();
            Player.Dispose(); Save();
        }
        double sleepUntil;
        bool closeAfterFilm;
        internal static double SleepDeadline(int index,double now)
        {
            return index<2?0:now+60*new[]{0,0,15,30,60,90}[index];
        }
        async Task Pulse()
        {
            if (closing || stepBusy) return;
            stepBusy=true;
            try
            {
                var now=clock.Elapsed.TotalSeconds;
                if(sideDirty || sidePlaying!=Player.Running) PaintSidebar();
                else if(Page!="Player")PaintSideStatus();
                if(sleepUntil>0 && now>=sleepUntil && !installing && !Player.Busy && !Checking && !openingStream && !localOpening)
                {
                    sleepUntil=0;Window.Close();return;
                }
                if (now-lastScreen>=2 && !Checking && !installing)
                {
                    lastScreen=now;
                    var updated=Display.Current(hwnd,IntPtr.Zero);
                    if (monitor==null || monitor.Name!=updated.Name || monitor.Width!=updated.Width ||
                        monitor.Height!=updated.Height || monitor.Dpi!=updated.Dpi || monitor.Hdr!=updated.Hdr || Math.Abs(monitor.Hz-updated.Hz)>.01)
                    {
                        monitor=updated;
                        UpdateOptions();
                        if (Page=="Home") Home();
                        if (Ready && Profile!=null && Profile.DisplayName!=monitor.Name && !Player.Busy)
                            await Detect(State.Engine==Engine.Local ? Engine.Local : Engine.Aurora);
                    }
                }
                if (Ready && !Checking && !installing && !Player.Busy && !setupShown && !openingStream && streams.Count>0)
                {
                    if(Profile==null) { ShowSetup(); return; }
                    await OpenCapture(streams.Dequeue());
                }
                if(queuedFiles!=null && Ready && !Checking && !installing && !Player.Busy && !setupShown && !openingStream && !localOpening)
                {
                    var local=queuedFiles;queuedFiles=null;await OpenPaths(local);
                }
                if (pendingFilm!=null && Ready && !Player.Busy && !Checking && !installing && !setupShown && Profile!=null)
                    await StartFilm(pendingFilm);
                if (Page=="Home" && State.Rotate && now-lastWall>30 && !setupShown) ShiftWall(1);
                if (!Player.Busy && Player.Session!=null && !setupShown)
                {
                    bool focus = (Window.IsActive && Page=="Player" && Window.WindowState!=WindowState.Minimized)
                                || Display.Foreground(Player.Session.Id);
                    var previousSession=Player.Session;
                    await Player.Tick(focus);
                    if(!closing && previousSession!=Player.Session)UpdateOptions();
                    if (closing) return;
                    var inputSession=Player.Session;
                    for(int i=0;i<8 && Player.Session==inputSession && !Player.Busy;i++)
                    {
                        var key=Player.TakeKey();
                        if(key==null)break;
                        await KeyAction(key);
                    }
                    if (Player.Running && Player.Last!=null)
                    {
                        Player.Remember();
                        SyncViewport();
                        if(Page=="Player" && !fullscreen) PaintStatus();
                        await UpdateStatusOverlay();
                        if (now-lastSave>7) Save();
                        if (Player.Last.End && !Player.NetworkInterrupted && !atEnd)
                        {
                            atEnd=true;
                            if(Player.Current!=null && Player.Current.Network==null)
                            {
                                Player.Current.Watched=true;Dirty();
                                if(Page=="LibraryPage")RefreshList();
                            }
                            if(closeAfterFilm){Window.Close();return;}
                            if (State.AutoNext) await PlayNext(true);
                        }
                        else if (!Player.Last.End) atEnd=false;
                    }
                    else if (!Player.Running && Player.Session==null)
                    {
                        SwitchHost(-1);
                        Text("Live").Text="播放窗口已结束"; Text("Fps").Text="";
                    }
                }
                if (Page=="Player" && Player.Running && !Player.Busy && now-lastNotice>4)
                {
                    string network=Player.NetworkStatus;
                    if(network.Length>0){Text("Notice").Text=network;Text("Notice").ToolTip=network;return;}
                    if(Player.Applied==null)return;
                    string reason=Player.Applied.Reason;
                    Text("Notice").Text=Player.Engine==Engine.Neural ? "DLSS 5 · "+Player.Neural :
                        !String.IsNullOrEmpty(reason)?reason: State.For(Player.Current).Scene==Scene.Auto ?
                        "根据当前画面和设备能力自动适配" : "正在使用"+SceneNames[(int)State.For(Player.Current).Scene];
                    Text("Notice").ToolTip=Text("Notice").Text;
                }
            }
            finally { stepBusy=false; }
        }
    }
}
