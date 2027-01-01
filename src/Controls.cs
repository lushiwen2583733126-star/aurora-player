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

        public async Task StartFilm(Film film,bool fromQueue=false)
        {
            if(film==null || closing) return;
            if (Player.Busy || Checking || !Ready)
            {
                pendingFilm=film; Report("准备完成后将打开所选影片"); return;
            }
            if (Profile==null) { pendingFilm=film; ShowSetup(); return; }
            pendingFilm=null;
            if (film.Network==null && !File.Exists(film.Path)) { Report("影片路径不可用，已保留片库记录"); return; }
            if(!fromQueue && film.Network==null && (!queue.Explicit || queue.Index(film.Path)<0))await LoadSiblings(film.Path);
            Navigate("Player"); Window.UpdateLayout();
            Viewport.Focus();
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
        Task PlayNext(bool automatic) {return NavigateQueue(1,automatic);}
        Task PlayPrevious() {return NavigateQueue(-1,false);}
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
            ReleasePointer();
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
            foreach(string name in new[]{"PlayerBar","Controls","Status"}) Show(name,!value);
            PaintChrome();
            Window.UpdateLayout();
            El("Viewport").Focus();
            SyncViewport();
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
            Mark(Btn("Panel"),visible);
            if (visible) { UpdateOptions(); if (Player.Last!=null) PaintStatus(); }
        }
        // Window-size layout of the player bars (the window can be 890 DIP wide). Lower-priority
        // pieces give way first; their keys keep working (F10, Tab, Up/Down, F9).
        void CompactPlayer()
        {
            double width=Window.ActualWidth;
            if(width<=0)return;
            bool labels=width>=1100, roomy=width>=1000;
            Show("PlayListLabel",labels);
            Show("PlayPanelLabel",labels);
            Combo("Engine").Width=roomy?156:140;
            Show("PlayToolIsland",width>=1060);
            Show("VolText",roomy);
            Find<Slider>("Volume").Width=roomy?88:64;
        }
        // Runs at the end of UpdateOptions (inside uiSync) for player-only presentation.
        // The bar controls are filled by FillOptions/UpdateOptions; nothing extra is needed yet.
        void PaintPlayerOptions() { }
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
                if(prop=="sid" && id is int)await Safe(()=>Player.Set("sub-visibility",true));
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
                if(!menu.IsDropDownOpen) menu.SelectedIndex=Array.FindIndex(list,t=>t.Int("id")==s.Raw.Int(type=="audio"?"aid":"sid",-1))+1;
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
            if(f!=null)await AddTrackFile(f,subtitle);
        }
        async Task AddTrackFile(string f,bool subtitle)
        {
            if(!Player.Running || !File.Exists(f))return;
            var film=Player.Current;
            var existing=(await Player.Session.Read("track-list")).Seq("track-list").OfType<Map>()
                .FirstOrDefault(t=>t.Str("type")== (subtitle?"sub":"audio") &&
                    String.Equals(t.Str("external-filename"),f,StringComparison.OrdinalIgnoreCase));
            if(film!=Player.Current)return;
            if(existing!=null)
            {
                await Player.Set(subtitle?"sid":"aid",existing.Int("id"));
                if(subtitle)await Player.Set("sub-visibility",true);
                return;
            }
            var list=subtitle?Player.Current.ExtraSubs:Player.Current.ExtraAudio;
            if (await Player.Send(subtitle?"sub-add":"audio-add",f,"select"))
            {
                if(!list.Contains(f,StringComparer.OrdinalIgnoreCase))list.Add(f);
                if(subtitle)await Player.Set("sub-visibility",true);
                Dirty();await Feedback("已加载"+(subtitle?"外挂字幕":"外挂音轨"));
            }
        }
        async Task DelayTrack(string prop,double delta)
        {
            if (Player.Running && Player.Last!=null) await Player.Send("add",prop,delta);
        }
        void LinkControls()
        {
            Options("SleepMode",new[]{"定时关闭","播完关闭","15 分钟后","30 分钟后","60 分钟后","90 分钟后"},i=>{
                sleepUntil=SleepDeadline(i,clock.Elapsed.TotalSeconds);
                closeAfterFilm=i==1;
                Report(i==0?"关闭计划已取消":i==1?"本片结束后关闭播放器":"将在 "+new[]{0,0,15,30,60,90}[i]+" 分钟后关闭播放器");
            });
            uiSync=true;
            try {Combo("SleepMode").SelectedIndex=0;} finally {uiSync=false;}
            OnTask("Play",TogglePlay);
            OnTask("Back",()=>Adjust(-10));
            OnTask("Forward",()=>Adjust(10));
            OnTask("Next",()=>PlayNext(false));
            OnTask("Previous",PlayPrevious);
            OnTask("Playlist",()=>ShowQueue());
            OnTask("Mute",Mute);
            OnTask("Full",ToggleFull);
            On("Panel",()=>Drawer(El("Drawer").Visibility!=Visibility.Visible));
            On("ClosePanel",()=>Drawer(false));
            Track("Audio","aid"); Track("Subtitle","sid");
            OnTask("SubMinus",()=>DelayTrack("sub-delay",-.1)); OnTask("SubPlus",()=>DelayTrack("sub-delay",.1));
            OnTask("AudioMinus",()=>DelayTrack("audio-delay",-.1)); OnTask("AudioPlus",()=>DelayTrack("audio-delay",.1));
            OnTask("AttachAudio",()=>ExternalTrack(false)); OnTask("AttachSub",()=>ExternalTrack(true));
            // Bar shortcuts for existing key actions (mpv menus, frame capture, Tab status).
            OnTask("PlaySubMenu",()=>KeyAction("sub-menu"));
            OnTask("PlayAudioMenu",()=>KeyAction("audio-menu"));
            OnTask("PlayShot",()=>KeyAction("screenshot"));
            OnTask("PlayInfo",()=>KeyAction("status"));
            var tail=Text("Duration");
            On("PlayDuration",()=>{
                State.Remaining=!State.Remaining; Dirty();
                if(Player.Last!=null) SetText(tail,ClockTail(Player.Last,dragging?BehindSlider():Player.Last.Pos));
            });
            var vol=Find<Slider>("Volume");
            vol.Value=State.Volume; Text("VolText").Text=Math.Round(State.Volume).ToString();
            vol.ValueChanged+=async (s,e)=>await Safe(()=>Volume(e.NewValue));
            var seek=Find<Slider>("Seek");
            // Capture even when starting on the track instead of the thumb.
            // Cancel a drag on focus/capture loss or when the film changes.
            Film dragFilm=null;
            Action<MouseEventArgs> follow=e=>{
                if(seek.ActualWidth<=12)return;
                double x=e.GetPosition(seek).X;
                seek.Value=10000*Math.Max(0,Math.Min(1,(x-6)/(seek.ActualWidth-12)));
            };
            seek.PreviewMouseLeftButtonDown+=(s,e)=>{
                if(!seek.IsEnabled || Player.Last==null || !Player.Running || !seek.CaptureMouse())return;
                e.Handled=true;dragging=true;dragFilm=Player.Current;follow(e);
            };
            seek.PreviewMouseMove+=(s,e)=>{
                if(dragging && seek.IsMouseCaptured) {follow(e);e.Handled=true;}
                if(seek.IsEnabled && Player.Last!=null && seek.ActualWidth>12)
                    seek.ToolTip=Files.Clock(Player.Last.Duration*Math.Max(0,Math.Min(1,(e.GetPosition(seek).X-6)/(seek.ActualWidth-12))));
            };
            seek.PreviewMouseLeftButtonUp+=async (s,e)=>{
                if(!dragging)return;
                e.Handled=true;follow(e);bool same=Player.Current==dragFilm;
                dragging=false;seek.ReleaseMouseCapture();
                if(same)await Safe(Seek);
            };
            seek.LostMouseCapture+=(s,e)=>{dragging=false;dragFilm=null;};
            seek.ValueChanged+=(s,e)=>{
                if (dragging && Player.Last!=null)
                {
                    Text("Time").Text=Files.Clock(BehindSlider());
                    if(State.Remaining) SetText(tail,ClockTail(Player.Last,BehindSlider()));
                }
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
            bool inPlayer=Page=="Player" && !Search.IsKeyboardFocusWithin;
            if(inPlayer && Player.Running && !Player.Session.Detached && Player.Last!=null && Player.Last.Raw.Yes("user-data/mpv/console/open"))
            {
                e.Handled=true;
                string menuKey=MenuKey(key);
                if(menuKey!=null)await Safe(()=>Player.Send("keypress",menuKey));
                return;
            }
            if(inPlayer && (e.OriginalSource is ComboBoxItem || e.OriginalSource is ComboBox) &&
                new[]{"Speed","Engine","Preset","MorePreset","Audio","Subtitle","Aim","Cap","Manual","Motion"}.Any(x=>Combo(x).IsDropDownOpen))return;
            string action=null;
            if(inPlayer && Player.Running)
            {
                string daily=DailyKey(key,Keyboard.Modifiers);
                if(daily!=null)
                {
                    e.Handled=true;
                    if(daily=="Ctrl+LEFT" || daily=="Ctrl+RIGHT")
                    {
                        if(!e.IsRepeat && speedHold==null)
                        {
                            speedHold=daily;
                            await Safe(()=>Player.Send("keydown",daily));
                        }
                    }
                    else if(!e.IsRepeat || RepeatKey(daily))await Safe(()=>Player.Send("keypress",daily));
                    return;
                }
            }
            if (Keyboard.Modifiers==ModifierKeys.Control)
            {
                if(key==Key.K) { Search.Focus(); Search.SelectAll(); e.Handled=true; return; }
                if(key==Key.L)action="network";
                if(key==Key.O || key==Key.Q)action="open";
                if(key==Key.D8)action="anime";
                if(key==Key.D9)action="classic";
                if(key==Key.D0)action="film";
            }
            if (Keyboard.Modifiers==ModifierKeys.Alt)
            {
                if(key==Key.D6)action="switch";
                if(key==Key.D5)action="motion";
                if(key==Key.V)action="rtx";
                if(key==Key.Enter)action="full";
                if(key==Key.D7)action="status";
                if(key==Key.H)action="hdr";
            }
            if(Page=="Player" && !Search.IsKeyboardFocusWithin)
            {
                if(Keyboard.Modifiers==(ModifierKeys.Control|ModifierKeys.Shift))
                {
                    if(key==Key.O)action="append";
                    if(key==Key.Left)action="chapter-prev";
                    if(key==Key.Right)action="chapter-next";
                }
                if(Keyboard.Modifiers==ModifierKeys.Shift)
                {
                    if(key==Key.Left)action="seek-short-back";
                    if(key==Key.Right)action="seek-short-forward";
                    if(key==Key.L)action="ab-loop";
                    if(key==Key.F9)action="manage";
                }
            }
            if(key==Key.Escape)
            {
                if (Search.IsKeyboardFocusWithin) { Search.Clear(); Keyboard.ClearFocus(); e.Handled=true;return; }
                if (Page=="Player")action="escape";
            }
            if (inPlayer && Keyboard.Modifiers==ModifierKeys.None)
            {
                switch(key)
                {
                    case Key.Enter: case Key.F: case Key.F11:action="full";break;
                    case Key.F9:action="playlist";break;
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
            var session=Player.Session;
            string prop=kind=="audio"?"aid":"sid";
            int selected=(await session.Read(prop)).Int(prop,-1);
            if(session!=Player.Session)return;
            int i=Array.FindIndex(all,t=>t.Int("id")==selected);
            int next=i<0?(direction>0?0:all.Length-1):(i+direction+all.Length)%all.Length;
            await Player.Set(kind=="audio"?"aid":"sid",all[next].Int("id"));
            if(kind=="sub")await Player.Set("sub-visibility",true);
            await Feedback((kind=="audio"?"音轨":"字幕")+"  "+(next+1)+" / "+all.Length+"  "+all[next].Str("lang"));
        }
        async Task SaveFrame()
        {
            if(!Player.Running)return;
            string dir=Path.Combine(Files.Data,"screenshots");
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".png");
            if(await Player.Send("screenshot-to-file",path,"video") && File.Exists(path))
                await Feedback("视频帧已保存到 data/screenshots");
        }
        async Task KeyAction(string action)
        {
            if(action.StartsWith("choice:",StringComparison.Ordinal)){await ChooseAction(action);return;}
            if(action.StartsWith("shader-",StringComparison.Ordinal)){await SelectLocalShader(action);return;}
            switch(action)
            {
                case "actions":await ShowActions();break;
                case "playlist":await ShowQueue();break;
                case "manage":await ManageQueue();break;
                case "edit-list":await ShowQueue(true);break;
                case "append":await AppendMedia();break;
                case "autonext":State.AutoNext=!State.AutoNext;Dirty();UpdateOptions();await ManageQueue();break;
                case "repeat":queue.Repeat=!queue.Repeat;await ManageQueue();break;
                case "shuffle":queue.Shuffle(Player.Current.Path,orderRandom);await ShowQueue();break;
                case "reload":await LoadSiblings(Player.Current.Path);await ShowQueue();break;
                case "save-list":SaveQueue();break;
                case "skip-chapters":
                    State.SkipChapters=!State.SkipChapters;Box("ChapterSkip").IsChecked=State.SkipChapters;Dirty();
                    await Player.Send("script-message-to","daily","aurora-skip",State.SkipChapters?"yes":"no");
                    await Feedback("跳过片头片尾   "+(State.SkipChapters?"开":"关"));break;
                case "loop-file":await Player.Send("cycle-values","loop-file","inf","no");break;
                case "speed-menu":await Player.Send("script-message","aurora-speed");break;
                case "audio-menu":await Player.Send("script-message","aurora-audio");break;
                case "sub-menu":await Player.Send("script-message","aurora-sub");break;
                case "volume-menu":await Player.Send("script-message","aurora-volume");break;
                case "chapters":await Player.Send("script-message","aurora-chapters");break;
                case "add-audio":await ExternalTrack(false);break;
                case "add-sub":await ExternalTrack(true);break;
                case "hdr":EditOptions.TrueHdr=!CurrentOptions.TrueHdr;Changed(false);break;
                case "manual-film":
                    if(Player.Engine==Engine.Neural){await Feedback("请先关闭独立神经增强");break;}
                    EditOptions.Scene=Scene.Film; EditOptions.ManualShader=4;
                    EditOptions.Motion=0; EditOptions.NeuralMode=0; Changed(false);break;
                case "anime-no-deband":case "vsr-no-deband":case "vsr-deband":case "original":case "manual-art":
                    EditOptions.Scene=action=="original"?Scene.Original:action.StartsWith("vsr")?Scene.Vsr:Scene.Anime;
                    EditOptions.ManualShader=action=="manual-art"?7:0;
                    EditOptions.Motion=0;
                    if(action!="manual-art")await Player.Set("deband",action=="vsr-deband");
                    Changed(false);break;
                case "network":ShowStream();break;
                case "open":await OpenMedia();break;
                case "switch":await SwitchEngine();break;
                case "motion":ToggleMotion();break;
                case "rtx":
                    if(Profile==null || !Profile.Vsr || Player.Engine==Engine.Neural){ Report("当前没有可用的 RTX VSR 路线");break; }
                    var prefs=EditOptions;prefs.ManualShader=0;
                    if (prefs.Scene==Scene.Vsr) { prefs.Scene=Scene.Auto; prefs.Rtx=false; }
                    else { prefs.Scene=Scene.Vsr; prefs.Motion=0; }
                    Changed(false);break;
                case "anime":case "classic":case "film":
                    EditOptions.ManualShader=0;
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
                case "louder":case "wheelup": ChangeVolume(Find<Slider>("Volume").Value+(action=="louder"?1:5));break;
                case "quieter":case "wheeldown": ChangeVolume(Find<Slider>("Volume").Value-(action=="quieter"?1:5));break;
                case "mute":await Mute();break;
                case "forward":await Adjust(3);break;
                case "back":await Adjust(-3);break;
                case "double":click.Stop();await ToggleFull();break;
                case "click":click.Stop();click.Start();break;
                case "panel":
                    if(fullscreen || (Player.Running && Player.Session.Detached))await ShowActions();
                    else Drawer(El("Drawer").Visibility!=Visibility.Visible);
                    break;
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

        // PaintStatus runs about four times a second. Each assignment below is skipped when the
        // value is unchanged, and the badge row is rebuilt only when its content changes.
        static void SetText(TextBlock block,string text)
        {
            if(block.Text!=text) block.Text=text;
        }
        static void SetTip(FrameworkElement element,string tip)
        {
            if(!String.Equals(element.ToolTip as string,tip,StringComparison.Ordinal)) element.ToolTip=tip;
        }
        static void SetGlyph(ContentControl control,string glyph)
        {
            if(!String.Equals(control.Content as string,glyph,StringComparison.Ordinal)) control.Content=glyph;
        }
        static void SetShown(UIElement element,bool yes)
        {
            var state=yes?Visibility.Visible:Visibility.Collapsed;
            if(element.Visibility!=state) element.Visibility=state;
        }
        // The duration, or the time left ("-mm:ss") while State.Remaining is on; click toggles it.
        string ClockTail(PlaybackSample s,double at)
        {
            if(s.Duration<=0)return "直播";
            return State.Remaining ? "-"+Files.Clock(s.Duration-Math.Max(0,at)) : Files.Clock(s.Duration);
        }
        // Current chapter title in the middle of the bar; hidden when the film has no chapters.
        void PaintChapter(PlaybackSample s)
        {
            var label=Text("PlayChapter");
            int count=s.Raw.Int("chapter-list/count"), index=s.Raw.Int("chapter",-1);
            string title="";
            if(count>0 && index>=0)
            {
                title=s.Raw.Str("chapter-metadata/by-key/title").Replace('\r',' ').Replace('\n',' ').Trim();
                // mpv names untitled Matroska chapters "(unnamed)".
                if(title.Length==0 || title=="(unnamed)") title="第 "+(index+1)+" 章";
            }
            SetText(label,title);
            SetTip(label,title.Length>0 ? "第 "+(index+1)+" / "+count+" 章    Ctrl + Shift + ← / →" : null);
            SetShown(label,title.Length>0);
        }
        string badgeKey="";
        // Format badges after the title, from the live sample: decoded size class, HDR or
        // Dolby Vision, the video codec and the selected audio track with its channels.
        void PaintBadges(PlaybackSample s)
        {
            var src=s.Input;
            bool vision=s.Raw.Str("video-format").IndexOf("Dolby Vision",StringComparison.OrdinalIgnoreCase)>=0;
            Map video=null, audio=null;
            foreach(var item in s.Raw.Seq("track-list"))
            {
                var t=item as Map;
                if(t==null || !t.Yes("selected"))continue;
                string type=t.Str("type");
                if(type=="video" && video==null && !t.Yes("albumart"))video=t;
                else if(type=="audio" && audio==null)audio=t;
            }
            string vcodec=video==null?"":video.Str("codec"), acodec=audio==null?"":audio.Str("codec");
            string profile=audio==null?"":audio.Str("codec-profile");
            int channels=audio==null?0:audio.Int("demux-channel-count");
            string key=src.Width+"x"+src.Height+"|"+(vision?"dv":src.Hdr?"hdr":"")+"|"+vcodec+"|"+acodec+"|"+profile+"|"+channels;
            if(key==badgeKey)return;
            badgeKey=key;
            var row=Find<StackPanel>("PlayBadges");
            row.Children.Clear();
            if(src.Width>0 && src.Height>0)
            {
                string size=src.Width>=3800 || src.Height>=2000 ? "4K" : src.Width>=1900 || src.Height>=1000 ? "FHD" :
                    src.Width>=1200 || src.Height>=700 ? "HD" : "SD";
                row.Children.Add(MakeBadge(size,true,"解码尺寸  "+src.Width+" × "+src.Height));
            }
            if(vision) row.Children.Add(MakeBadge("Dolby Vision",false,"杜比视界片源"));
            else if(src.Hdr) row.Children.Add(MakeBadge("HDR",false,"HDR 片源"));
            if(vcodec.Length>0) row.Children.Add(MakeBadge(CodecLabel(vcodec,""),false,"视频编码  "+vcodec));
            if(acodec.Length>0) row.Children.Add(MakeBadge(CodecLabel(acodec,profile),false,"音频编码  "+acodec+(profile.Length>0?"  ·  "+profile:"")));
            string layout=ChannelLabel(channels);
            if(layout.Length>0) row.Children.Add(MakeBadge(layout,false,channels+" 声道"));
        }
        static Border MakeBadge(string text,bool fill,string tip)
        {
            var label=new TextBlock{Text=text};
            label.SetResourceReference(FrameworkElement.StyleProperty,"BadgeText");
            var badge=new Border{Child=label,Margin=new Thickness(0,0,6,0),ToolTip=tip};
            if(fill) badge.SetResourceReference(FrameworkElement.StyleProperty,"BadgeFill");
            else badge.SetResourceReference(FrameworkElement.StyleProperty,"BadgeLine");
            return badge;
        }
        static string CodecLabel(string codec,string profile)
        {
            string c=codec.Trim().ToLowerInvariant();
            if(c=="dts")
            {
                string kind=profile.ToUpperInvariant();
                return kind.Contains("MA") ? "DTS-HD MA" : kind.Contains("HR") ? "DTS-HD HR" : "DTS";
            }
            if(c.StartsWith("pcm",StringComparison.Ordinal))return "PCM";
            switch(c)
            {
                case "hevc": case "h265": return "HEVC";
                case "h264": case "avc": case "avc1": return "AVC";
                case "vvc": case "h266": return "VVC";
                case "mpeg2video": return "MPEG-2";
                case "mpeg4": return "MPEG-4";
                case "vc1": return "VC-1";
                case "prores": return "ProRes";
                case "ac3": return "AC-3";
                case "eac3": return "E-AC-3";
                case "truehd": return "TrueHD";
                case "opus": return "Opus";
                case "vorbis": return "Vorbis";
            }
            return (c.Length>10 ? c.Substring(0,10) : c).ToUpperInvariant();
        }
        static string ChannelLabel(int count)
        {
            switch(count)
            {
                case 1: return "1.0";
                case 2: return "2.0";
                case 3: return "3.0";
                case 4: return "4.0";
                case 5: return "5.0";
                case 6: return "5.1";
                case 7: return "6.1";
                case 8: return "7.1";
            }
            return count>8 ? count+"ch" : "";
        }

        void PaintStatus()
        {
            var s=Player.Last;
            if(s==null || Player.Current==null)return;
            var p=Player.Applied;
            uiSync=true;
            try
            {
                SetGlyph(Btn("Play"),s.Paused || s.End?"\uE768":"\uE769");
                SetGlyph(Btn("Mute"),s.Raw.Yes("mute")?"\uE74F":"\uE767");
                var seek=Find<Slider>("Seek");
                if(!dragging)
                {
                    SetText(Text("Time"),Files.Clock(s.Pos));
                    seek.Value=s.Duration>0 && s.Pos>=0?10000*s.Pos/s.Duration:0;
                }
                SetText(Text("Duration"),ClockTail(s,dragging?BehindSlider():s.Pos));
                seek.IsEnabled=s.Raw.Yes("seekable") && s.Duration>0;
                bool local=Player.Current.Network==null;
                Btn("Next").IsEnabled=Btn("Previous").IsEnabled=local;
                SetText(Text("PlayListLabel"),local?"播放列表":"播放控制");
                if(!volumeBusy && !Find<Slider>("Volume").IsMouseCaptureWithin)
                {
                    double volume=s.Raw.Num("volume",State.Volume);
                    Find<Slider>("Volume").Value=volume;
                    SetText(Text("VolText"),Math.Round(volume).ToString());
                }
                if(!Combo("Speed").IsDropDownOpen)PaintSpeed(s.Speed);
                var src=s.Input;
                string model=s.ModelOutput(p);
                string source=src.Width+" × "+src.Height+"  "+src.Fps.ToString("0.##")+" fps";
                double visible=src.DisplayW>0 && src.DisplayH>0 ? Math.Min(s.FrameW/src.DisplayW,s.FrameH/src.DisplayH) : 0;
                string rate=Player.ActualFps>0 ? Player.ActualFps.ToString("0.0")+" fps" : s.Paused?"已暂停":"采样中";
                string status="片源 "+source+"  →  显示 "+s.RenderSize+"  ·  "+model;
                SetText(Text("Live"),status); SetTip(Text("Live"),status);
                SetText(Text("Fps"),"渲染 "+rate+"    ·    掉帧 "+s.TotalDrops);
                SetTip(Text("Fps"),"新帧 GPU 渲染采样，不代表显示器扫描次数。掉帧包括解码与输出。");
                PaintChapter(s);
                PaintBadges(s);
                var info=Btn("PlayInfo");
                if(statusOverlay!=("on".Equals(info.Tag))) Mark(info,statusOverlay);
                if (El("Drawer").Visibility==Visibility.Visible)
                {
                    SetText(Text("Actual"),model+"\n"+(Player.Engine==Engine.Neural ? Player.Neural : p==null?"":p.Reason));
                    string target=s.PolicyTarget(p);

                    var details="解码  "+source+(src.Hdr?" HDR":"")+
                        (src.Rotation!=0?"  "+src.Rotation+"°":"")+
                        (Math.Abs(src.Par-1)>.001?"  PAR "+src.Par.ToString("0.###"):"")+
                        "\n适配目标  "+target+"\n模型实况  "+model+
                        "\n内核滤镜输出  "+s.Size+(s.Rate>0?"  "+s.Rate.ToString("0.##")+" fps*":"")+
                        "\n最终可见画面  "+s.RenderSize+(visible>0?"  "+visible.ToString("0.###")+"×":"")+
                        "\n显示  "+(Player.Screen==null?"待测":Player.Screen.Size+"  "+Player.Screen.Hz.ToString("0.##")+" Hz")+
                        "\n后端  "+s.Context+"  /  "+(s.Hwdec=="no"?"软解":s.Hwdec)+
                        "\n渲染  "+rate+"   ·   GPU "+s.GpuMs.ToString("0.00")+" ms"+
                        "\n掉帧  输出 "+s.Drops+"   ·   解码 "+s.DecDrops+
                        (s.Rate>0?"\n* 滤镜帧率为内核估计值":"");
                    SetText(Text("Details"),details);
                    UpdateTracks(s);
                }
            }
            finally {uiSync=false;}
        }
    }
}
