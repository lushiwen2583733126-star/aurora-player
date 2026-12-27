// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Aurora
{
    using Map=Dictionary<string,object>;

    sealed partial class Shell
    {
        bool atEnd, dragging, volumeBusy, restartVolume;
        bool statusOverlay;
        double lastOverlayAt;
        Mpv overlaySession;
        Rect oldBounds;
        WindowState oldWindowState;
        string trackList="";
        double queuedVolume;
        readonly DispatcherTimer click=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(290) };

        public async Task StartFilm(Film film)
        {
            if(film==null || closing) return;
            if (Player.Busy || Checking || !Ready)
            {
                pendingFilm=film; Report("准备完成后将打开所选影片"); return;
            }
            if (Profile==null) { pendingFilm=film; ShowSetup(); return; }
            pendingFilm=null;
            if (film.Network==null && !File.Exists(film.Path)) { Report("影片路径不可用，已保留片库记录"); return; }
            Navigate("Player"); Window.UpdateLayout();
            if (Player.Running && Player.Current==film)
            {
                if (Player.Session.Detached) Display.Raise(Player.Session.Window);
                else if (Player.Last!=null && Player.Last.End) await TogglePlay();
                return;
            }
            if (await Player.Open(film,State.Engine,Profile))
            {
                Text("NowTitle").Text=film.Title();
                Text("NowTitle").ToolTip=film.Path;
                atEnd=false; trackList="";
                UpdateOptions(); PaintStatus(); Dirty();
            }
            else if(!Player.Running) SwitchHost(-1);
        }
        async Task PlayNext(bool automatic)
        {
            var f=Player.Current;
            if (f==null || f.Network!=null || !State.Films.Contains(f))return;
            string nearby=Files.SiblingVideo(f.Path,1);
            if(nearby!=null){Add(new[]{nearby});await StartFilm(State.Find(nearby));return;}
            if(automatic)return; // Never autoplay a different directory.
            int index=State.Films.IndexOf(f);
            for(int i=index+1;i<State.Films.Count;i++)
            {
                var other=State.Films[i];
                if (automatic && !String.Equals(Path.GetDirectoryName(f.Path),Path.GetDirectoryName(other.Path),StringComparison.OrdinalIgnoreCase)) return;
                if (!File.Exists(other.Path)) continue;
                await StartFilm(other);
                return;
            }
            if(!automatic) Report("已是片库中的最后一部影片");
        }
        async Task PlayPrevious()
        {
            var f=Player.Current;
            if(f==null || f.Network!=null)return;
            string path=Files.SiblingVideo(f.Path,-1);
            if(path!=null){Add(new[]{path});await StartFilm(State.Find(path));}
            else Report("同目录已无上一部影片");
        }
        async Task TogglePlay()
        {
            if (!Player.Running)
            {
                if(Player.Current!=null)await StartFilm(Player.Current);
                else await OpenMedia();
                return;
            }
            if (Player.Last!=null && Player.Last.End)
            {
                if(Player.NetworkInterrupted)
                {
                    // Attempt to reopen the same film/relay at the last observed
                    // position, not a seek to zero and not a fresh unauthenticated URL.
                    if(await Player.Open(Player.Current,Player.Engine,Profile,Player.LastApi,true,Player.Session.Detached))
                        await Player.Set("pause",false);
                    else Report("网络媒体尚未恢复；请重新抓取该视频及音轨。");
                    return;
                }
                await Player.Send("seek",0,"absolute+exact");
                await Player.Set("pause",false); atEnd=false;
            }
            else await Player.Send("cycle","pause");
        }
        async Task Adjust(double delta)
        {
            if (Player.Running) await Player.Send("seek",delta,"relative+exact");
        }
        async Task SwitchEngine()
        {
            if(Player.Engine==Engine.Neural) await SelectEngine(officialValid?Engine.Aurora:Engine.Local);
            else if(PrivateImport.NeuralReady) await SelectEngine(Engine.Neural);
            else Report("尚未导入本机 ReShade 扩展");
        }
        public void Full(bool value)
        {
            if (fullscreen==value || closing) return;
            if (value)
            {
                Navigate("Player");
                var screen=Display.Current(hwnd,IntPtr.Zero);
                oldWindowState=Window.WindowState;
                oldBounds=Window.WindowState==WindowState.Normal ? new Rect(Window.Left,Window.Top,Window.Width,Window.Height) : Window.RestoreBounds;
                fullscreen=true;
                Window.WindowState=WindowState.Normal;
                Window.WindowStyle=WindowStyle.None; Window.ResizeMode=ResizeMode.NoResize;
                Show("Drawer",false);
                Display.Cover(hwnd,screen);
            }
            else
            {
                fullscreen=false;
                Window.ResizeMode=ResizeMode.CanResize; Window.WindowStyle=WindowStyle.SingleBorderWindow;
                Window.Left=oldBounds.X; Window.Top=oldBounds.Y; Window.Width=oldBounds.Width; Window.Height=oldBounds.Height;
                Window.WindowState=oldWindowState;
            }
            foreach(string name in new[]{"Header","PlayerBar","Controls","Status"}) Show(name,!value);
            Player.Reconsider(false);
        }
        async Task ToggleFull()
        {
            if(!Player.Running)return;
            if (Player.Session.Detached)
            {
                await Player.Send("cycle","fullscreen");
                Display.Raise(Player.Session.Window);
            }
            else Full(!fullscreen);
        }
        void Drawer(bool visible)
        {
            if (fullscreen) Full(false);
            Show("Drawer",visible);
            Btn("Panel").Background=visible?SelectedBg:Color("#202D3E");
            Btn("Panel").Foreground=visible?Mint:Light;
            if (visible) { UpdateOptions(); if (Player.Last!=null) PaintStatus(); }
        }
        void ChangeVolume(double value)
        {
            Find<Slider>("Volume").Value=Math.Max(0,Math.Min(100,value));
        }
        async Task Volume(double value)
        {
            if (uiSync || closing) return;
            State.Volume=value; queuedVolume=value;
            Text("VolText").Text=Math.Round(value).ToString();
            Dirty();
            if(!Player.Running)return;
            if(volumeBusy){restartVolume=true; return;}
            volumeBusy=true;
            try
            {
                do
                {
                    restartVolume=false;
                    await Player.Set("volume",queuedVolume);
                    if(State.Mute && queuedVolume>0) await Player.Set("mute",false);
                } while(restartVolume);
            }
            finally {volumeBusy=false;}
        }
        async Task Mute()
        {
            if (Player.Running) await Player.Send("cycle","mute");
            else { State.Mute=!State.Mute; Dirty(); }
        }
        void Track(string selector,string prop)
        {
            var combo=Combo(selector);
            combo.SelectionChanged+=async (s,e)=>{
                if (uiSync || combo.SelectedItem==null) return;
                object id=((ComboBoxItem)combo.SelectedItem).Tag;
                await Safe(()=>Player.Set(prop,id));
            };
        }
        void UpdateTracks(PlaybackSample s)
        {
            var tracks=s.Raw.Seq("track-list").OfType<Map>().Where(t=>t.Str("type")=="audio" || t.Str("type")=="sub").ToArray();
            string signature=String.Join(",",tracks.Select(t=>t.Str("type")+":"+t.Int("id")+":"+t.Str("lang")+":"+t.Str("codec")+":"+t.Yes("external")));
            foreach(string type in new[]{"audio","sub"})
            {
                var menu=Combo(type=="audio"?"Audio":"Subtitle");
                var list=tracks.Where(t=>t.Str("type")==type).ToArray();
                if(signature!=trackList || menu.Items.Count==0)
                {
                    menu.Items.Clear();
                    menu.Items.Add(new ComboBoxItem{Content=type=="audio"?"关闭音轨":"关闭字幕",Tag="no"});
                    foreach(var t in list)
                    {
                        string id=t.Str("id");
                        var fields=new[] {t.Str("lang"),Player.Current.Network==null?t.Str("title"):"",t.Str("codec"),t.Yes("external")?"外挂":""}
                            .Where(x=>!String.IsNullOrWhiteSpace(x));
                        string name=id+"  ·  "+String.Join(" / ",fields);
                        menu.Items.Add(new ComboBoxItem{Content=name.Length>28?name.Substring(0,27)+"…":name,Tag=t.Int("id"),ToolTip=name});
                    }
                }
                if(!menu.IsDropDownOpen) menu.SelectedIndex=Array.FindIndex(list,t=>t.Yes("selected"))+1;
                menu.IsEnabled=list.Length>0;
            }
            trackList=signature;
            Text("SubDelay").Text="字幕 "+s.Raw.Num("sub-delay").ToString("+0.0;-0.0;0.0")+" 秒";
            Text("AudioDelay").Text="音轨 "+s.Raw.Num("audio-delay").ToString("+0.0;-0.0;0.0")+" 秒";
        }
        async Task ExternalTrack(bool subtitle)
        {
            if(!Player.Running)return;
            string f=Pick(subtitle?"选择外挂字幕":"选择外挂音轨",
                subtitle?"字幕|*.srt;*.ass;*.ssa;*.vtt;*.sup;*.sub;*.idx":"音频|*.m4a;*.aac;*.mp3;*.wav;*.ac3;*.dts;*.flac;*.opus;*.ogg;*.mka",false).FirstOrDefault();
            if(f==null)return;
            var list=subtitle?Player.Current.ExtraSubs:Player.Current.ExtraAudio;
            if (list.Contains(f,StringComparer.OrdinalIgnoreCase)) {Report("文件已添加，请在轨道列表中切换");return;}
            if (await Player.Send(subtitle?"sub-add":"audio-add",f,"select"))
            { list.Add(f); Dirty(); Report("已加载 "+Path.GetFileName(f)); }
        }
        async Task DelayTrack(string prop,double delta)
        {
            if (Player.Running && Player.Last!=null) await Player.Send("add",prop,delta);
        }
        void LinkControls()
        {
            OnTask("Play",TogglePlay);
            OnTask("Back",()=>Adjust(-10));
            OnTask("Forward",()=>Adjust(10));
            OnTask("Next",()=>PlayNext(false));
            OnTask("Mute",Mute);
            OnTask("Full",ToggleFull);
            On("Panel",()=>Drawer(El("Drawer").Visibility!=Visibility.Visible));
            On("ClosePanel",()=>Drawer(false));
            Track("Audio","aid"); Track("Subtitle","sid");
            OnTask("SubMinus",()=>DelayTrack("sub-delay",-.1)); OnTask("SubPlus",()=>DelayTrack("sub-delay",.1));
            OnTask("AudioMinus",()=>DelayTrack("audio-delay",-.1)); OnTask("AudioPlus",()=>DelayTrack("audio-delay",.1));
            OnTask("AttachAudio",()=>ExternalTrack(false)); OnTask("AttachSub",()=>ExternalTrack(true));
            var vol=Find<Slider>("Volume");
            vol.Value=State.Volume; Text("VolText").Text=Math.Round(State.Volume).ToString();
            vol.ValueChanged+=async (s,e)=>await Safe(()=>Volume(e.NewValue));
            var seek=Find<Slider>("Seek");
            // Slider handles track presses itself when IsMoveToPointEnabled is true.
            seek.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,new MouseButtonEventHandler((s,e)=>{
                if(seek.IsEnabled)dragging=true;
            }),true);
            seek.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,new MouseButtonEventHandler(async (s,e)=>{
                if (!dragging) return;
                try { await Safe(Seek); } finally { dragging=false; }
            }),true);
            seek.LostMouseCapture+=(s,e)=>{ if(Mouse.LeftButton==MouseButtonState.Released)dragging=false; };
            seek.ValueChanged+=(s,e)=>{
                if (dragging && Player.Last!=null) Text("Time").Text=Files.Clock(BehindSlider());
            };
            click.Tick+=async (s,e)=>{ click.Stop(); await Safe(TogglePlay); };
        }
        double BehindSlider() { return Player.Last.Duration*Find<Slider>("Seek").Value/10000; }
        async Task Seek()
        {
            if (!Player.Running || Player.Last==null || Player.Last.Duration<=0)return;
            await Player.Send("seek",BehindSlider(),"absolute+exact");
        }
        async void Keys(object sender,KeyEventArgs e)
        {
            Key key=e.Key==Key.System ? e.SystemKey : e.Key;
            if(setupShown)
            {
                if(streamShown && key==Key.Enter) { e.Handled=true;await Safe(SubmitStream);return; }
                if (key==Key.Escape) { if (streamShown)HideStream(); else if (acquisition!=null)acquisition.Cancel(); else HideSetup(); e.Handled=true; }
                return;
            }
            string action=null;
            if (Keyboard.Modifiers==ModifierKeys.Control)
            {
                if(key==Key.K) { Search.Focus(); Search.SelectAll(); e.Handled=true; return; }
                if(key==Key.L)action="network";
                if(key==Key.O)action="open";
                if(key==Key.D8)action="anime";
                if(key==Key.D9)action="classic";
                if(key==Key.D0)action="film";
            }
            if (Keyboard.Modifiers==ModifierKeys.Alt)
            {
                if(key==Key.D6)action="switch";
                if(key==Key.D5)action="motion";
                if(key==Key.V)action="rtx";
            }
            if(Page=="Player" && !Search.IsKeyboardFocusWithin)
            {
                if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
                {
                    if(key==Key.Left)action="chapter-prev";
                    if(key==Key.Right)action="chapter-next";
                }
                if(Keyboard.Modifiers==ModifierKeys.Shift)
                {
                    if(key==Key.Left)action="seek-short-back";
                    if(key==Key.Right)action="seek-short-forward";
                    if(key==Key.L)action="ab-loop";
                }
            }
            if(key==Key.Escape)
            {
                if (Search.IsKeyboardFocusWithin) { Search.Clear(); Keyboard.ClearFocus(); e.Handled=true;return; }
                if (Page=="Player")action="escape";
            }
            if (Page=="Player" && !Search.IsKeyboardFocusWithin && Keyboard.Modifiers==ModifierKeys.None &&
                !(e.OriginalSource is ComboBoxItem || e.OriginalSource is ComboBox))
            {
                switch(key)
                {
                    case Key.F: case Key.F11:action="full";break;
                    case Key.Tab:action="status";break;
                    case Key.F1:action="sub-delay-down";break;
                    case Key.F2:action="sub-delay-up";break;
                    case Key.F3:action="sub-prev";break;
                    case Key.F4:action="sub-next";break;
                    case Key.F5:action="audio-delay-down";break;
                    case Key.F6:action="audio-delay-up";break;
                    case Key.F7:action="audio-prev";break;
                    case Key.F8:action="audio-next";break;
                    case Key.F10:action="screenshot";break;
                    case Key.F12:action="sub-visible";break;
                    case Key.OemOpenBrackets:action="playlist-prev";break;
                    case Key.OemCloseBrackets:action="playlist-next";break;
                    case Key.OemPeriod:action="frame-next";break;
                    case Key.OemComma:action="frame-prev";break;
                    case Key.M:action="mute";break;
                    case Key.Space:action="pause";break;
                    case Key.Right:action="forward";break;
                    case Key.Left:action="back";break;
                    case Key.Up:action="louder";break;
                    case Key.Down:action="quieter";break;
                }
            }
            if (action!=null)
            {
                e.Handled=true;
                if (!e.IsRepeat || new[]{"forward","back","louder","quieter"}.Contains(action))
                    await Safe(()=>KeyAction(action));
            }
        }
        async Task CycleMediaTrack(string kind,int direction)
        {
            if(!Player.Running || Player.Last==null)return;
            var all=Player.Last.Raw.Seq("track-list").OfType<Map>().Where(t=>t.Str("type")==kind && t.Int("id")>0).ToArray();
            if(all.Length==0){Report(kind=="audio"?"没有可用音轨":"没有可用字幕");return;}
            int i=Array.FindIndex(all,t=>t.Yes("selected"));
            int next=i<0?(direction>0?0:all.Length-1):(i+direction+all.Length)%all.Length;
            await Player.Set(kind=="audio"?"aid":"sid",all[next].Int("id"));
        }
        async Task SaveFrame()
        {
            if(!Player.Running)return;
            string dir=Path.Combine(Files.Data,"screenshots");
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".png");
            if(await Player.Send("screenshot-to-file",path,"video") && File.Exists(path))
                Report("视频帧已保存到 data/screenshots");
        }
        async Task KeyAction(string action)
        {
            switch(action)
            {
                case "network":ShowStream();break;
                case "open":await OpenMedia();break;
                case "switch":await SwitchEngine();break;
                case "motion":ToggleMotion();break;
                case "rtx":
                    if(Profile==null || !Profile.Vsr || Player.Engine==Engine.Neural){ Report("当前没有可用的 RTX VSR 路线");break; }
                    var prefs=EditOptions;
                    if (prefs.Scene==Scene.Vsr) { prefs.Scene=Scene.Auto; prefs.Rtx=false; }
                    else { prefs.Scene=Scene.Vsr; prefs.Motion=0; }
                    Changed(false);break;
                case "anime":case "classic":case "film":
                    EditOptions.Scene=action=="anime"?Scene.Anime:action=="classic"?Scene.Classic:Scene.Film;
                    EditOptions.Motion=0; Changed(false);break;
                case "status":statusOverlay=!statusOverlay;await UpdateStatusOverlay(true);break;
                case "sub-prev":await CycleMediaTrack("sub",-1);break;
                case "sub-next":await CycleMediaTrack("sub",1);break;
                case "audio-prev":await CycleMediaTrack("audio",-1);break;
                case "audio-next":await CycleMediaTrack("audio",1);break;
                case "sub-delay-down":await Player.Send("add","sub-delay",-.1);break;
                case "sub-delay-up":await Player.Send("add","sub-delay",.1);break;
                case "audio-delay-down":await Player.Send("add","audio-delay",-.1);break;
                case "audio-delay-up":await Player.Send("add","audio-delay",.1);break;
                case "sub-visible":await Player.Send("cycle","sub-visibility");break;
                case "chapter-prev":await Player.Send("add","chapter",-1);break;
                case "chapter-next":await Player.Send("add","chapter",1);break;
                case "seek-short-back":await Player.Send("seek",-3,"relative+exact");break;
                case "seek-short-forward":await Player.Send("seek",3,"relative+exact");break;
                case "playlist-prev":await PlayPrevious();break;
                case "playlist-next":await PlayNext(false);break;
                case "frame-next":await Player.Send("frame-step");break;
                case "frame-prev":await Player.Send("frame-back-step");break;
                case "ab-loop":await Player.Send("ab-loop");break;
                case "screenshot":await SaveFrame();break;
                case "pause":await TogglePlay();break;
                case "louder":case "wheelup": ChangeVolume(State.Volume+5);break;
                case "quieter":case "wheeldown": ChangeVolume(State.Volume-5);break;
                case "mute":await Mute();break;
                case "forward":await Adjust(10);break;
                case "back":await Adjust(-10);break;
                case "double":click.Stop();await ToggleFull();break;
                case "click":click.Stop();click.Start();break;
                case "panel":Drawer(El("Drawer").Visibility!=Visibility.Visible);break;
                case "enter":case "full":await ToggleFull();break;
                case "escape":
                    if (fullscreen)Full(false);
                    else if (Player.Running && Player.Session.Detached && Player.Last!=null && Player.Last.Raw.Yes("fullscreen"))
                        await Player.Set("fullscreen",false);
                    else Drawer(false);
                    break;
            }
        }
        async Task UpdateStatusOverlay(bool force=false)
        {
            if(!Player.Running || Player.Last==null)return;
            var session=Player.Session;
            if(!force && !statusOverlay)return;
            double now=clock.Elapsed.TotalSeconds;
            if(!force && overlaySession==session && now-lastOverlayAt<0.75)return;
            overlaySession=session;lastOverlayAt=now;
            try
            {
                await session.Command("script-message","aurora-status",statusOverlay?
                    Player.Last.StatusOverlay(Player.Applied,Player.ActualFps,Player.Screen):"");
            }
            catch(IOException) { /* renderer switch or closed window: next sample retries */ }
        }

        void PaintStatus()
        {
            var s=Player.Last;
            if(s==null || Player.Current==null)return;
            var p=Player.Applied;
            uiSync=true;
            try
            {
                Btn("Play").Content=s.Paused || s.End?"\uE768":"\uE769";
                Btn("Mute").Content=s.Raw.Yes("mute")?"\uE74F":"\uE767";
                if(!dragging)
                {
                    Text("Time").Text=Files.Clock(s.Pos);
                    Find<Slider>("Seek").Value=s.Duration>0 && s.Pos>=0?10000*s.Pos/s.Duration:0;
                }
                Text("Duration").Text=s.Duration>0 ? Files.Clock(s.Duration) : "直播";
                Find<Slider>("Seek").IsEnabled=s.Raw.Yes("seekable") && s.Duration>0;
                Btn("Next").IsEnabled=Player.Current.Network==null;
                if(!volumeBusy && !Find<Slider>("Volume").IsMouseCaptureWithin)
                {
                    double volume=s.Raw.Num("volume",State.Volume);
                    Find<Slider>("Volume").Value=volume;
                    Text("VolText").Text=Math.Round(volume).ToString();
                }
                if(!Combo("Speed").IsDropDownOpen)Combo("Speed").SelectedIndex=Array.IndexOf(Speeds,s.Speed);
                var src=s.Input;
                string source=src.Width+" × "+src.Height+"  "+src.Fps.ToString("0.##")+" fps";
                double visible=src.DisplayW>0 && src.DisplayH>0 ? Math.Min(s.AreaW/src.DisplayW,s.AreaH/src.DisplayH) : 0;
                string rate=Player.ActualFps>0 ? Player.ActualFps.ToString("0.0")+" fps" : s.Paused?"已暂停":"采样中";
                string status="片源 "+source+"  →  显示 "+s.RenderSize+"  ·  "+s.ModelOutput(p);
                Text("Live").Text=status; Text("Live").ToolTip=status;
                Text("Fps").Text="渲染 "+rate+"    ·    掉帧 "+s.TotalDrops;
                Text("Fps").ToolTip="新帧 GPU 渲染采样，不代表显示器扫描次数。掉帧包括解码与输出。";
                if (El("Drawer").Visibility==Visibility.Visible)
                {
                    Text("Actual").Text=s.ModelOutput(p)+"\n"+(Player.Engine==Engine.Neural ? Player.Neural : p==null?"":p.Reason);
                    string target=s.PolicyTarget(p);

                    var details="解码  "+source+(src.Hdr?" HDR":"")+
                        (src.Rotation!=0?"  "+src.Rotation+"°":"")+
                        (Math.Abs(src.Par-1)>.001?"  PAR "+src.Par.ToString("0.###"):"")+
                        "\n适配目标  "+target+"\n模型实况  "+s.ModelOutput(p)+
                        "\n内核滤镜输出  "+s.Size+(s.Rate>0?"  "+s.Rate.ToString("0.##")+" fps*":"")+
                        "\n最终可见画面  "+s.RenderSize+(visible>0?"  "+visible.ToString("0.###")+"×":"")+
                        "\n显示  "+(Player.Screen==null?"待测":Player.Screen.Size+"  "+Player.Screen.Hz.ToString("0.##")+" Hz")+
                        "\n后端  "+s.Context+"  /  "+(s.Hwdec=="no"?"软解":s.Hwdec)+
                        "\n渲染  "+rate+"   ·   GPU "+s.GpuMs.ToString("0.00")+" ms"+
                        "\n掉帧  输出 "+s.Drops+"   ·   解码 "+s.DecDrops+
                        (s.Rate>0?"\n* 滤镜帧率为内核估计值":"");
                    Text("Details").Text=details;
                    UpdateTracks(s);
                }
            }
            finally {uiSync=false;}
        }
    }
}
