// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Aurora
{
    sealed partial class Shell
    {
        readonly Queue<CatStream> streams=new Queue<CatStream>();
        bool streamShown,openingStream;
        CancellationTokenSource lookup;
        StreamPlan choices;
        PasswordBox MediaInput {get{return Find<PasswordBox>("StreamInput");}}
        PasswordBox SoundInput {get{return Find<PasswordBox>("AudioInput");}}
        string Resolver
        {
            get {return !String.IsNullOrEmpty(State.ResolverExe) ? State.ResolverExe :
                Path.Combine(Files.Runtime,"tools","yt-dlp.exe");}
        }
        // Called only by the local inbox after protocol and peer validation.
        internal void EnqueueStream(string text)
        {
            CatStream item;
            if(closing)return;
            if(!CatStream.TryParse(text,out item)){Report("网络地址不可用");return;}
            if(streams.Count>=8){Report("网络播放队列已满");return;}
            streams.Enqueue(item);
        }
        void LinkStreams()
        {
            On("Network",ShowStream);
            On("CloseStream",HideStream);
            OnTask("StartStream",SubmitStream);
            OnTask("ResolveStream",ResolvePage);
            OnTask("BindResolver",async ()=>{
                string file=Pick("选择可信的 yt-dlp.exe，确认后会运行版本检测","yt-dlp.exe|yt-dlp.exe",false).FirstOrDefault();
                if(file==null)return;
                Btn("BindResolver").IsEnabled=false;
                try
                {
                    if(!await StreamResolver.CheckAsync(file)) {Text("NetworkNote").Text="工具不兼容或无法运行，仍可使用直链。";return;}
                    State.ResolverExe=file; Dirty(); ResolverStatus();
                    Text("NetworkNote").Text="已通过版本检测。点击「解析网页」时才会访问公开页面。";
                }
                finally {Btn("BindResolver").IsEnabled=true;}
            });
            MediaInput.PasswordChanged+=(s,e)=>ResetChoices();
            SoundInput.PasswordChanged+=(s,e)=>ResetChoices();
        }
        void ResetChoices()
        {
            if(lookup!=null)lookup.Cancel();
            choices=null; Combo("StreamVariants").Items.Clear(); Show("StreamVariants",false);
        }
        void ClearStreamInput()
        {
            ResetChoices();
            MediaInput.Clear(); SoundInput.Clear(); Find<TextBox>("ResumeAlias").Clear();
        }
        void ResolverStatus()
        {
            bool found=StreamResolver.Available(Resolver);
            Btn("ResolveStream").IsEnabled=found;
            Text("ResolverHint").Text=found ? "用本机 yt-dlp 解析公开页面的画质与音轨，不传 Cookie。" :
                "选流需要自备 yt-dlp，播放直链无需安装。";
        }
        void ShowStream()
        {
            if(Checking || !Ready || installing || setupShown || Player.Busy || openingStream)
            {Report("正在准备播放环境，请稍候");return;}
            if(Profile==null){ShowSetup();return;}
            if(fullscreen)Full(false);
            streamShown=setupShown=true;
            foreach(var h in hosts) h.Visibility=Visibility.Hidden;
            Chrome(false);
            Text("NetworkNote").Text="网络画质调整只在本次有效。请勿将认证信息填入续播代号。";
            Combo("StreamEngine").SelectedIndex=0;
            ((ComboBoxItem)Combo("StreamEngine").Items[2]).IsEnabled=PrivateImport.NeuralReady;
            ResolverStatus(); Show("NetworkPane",true); MediaInput.Focus();
        }
        void HideStream()
        {
            if(!streamShown)return;
            streamShown=setupShown=false;
            ClearStreamInput(); Show("NetworkPane",false);
            Chrome(true);
            if(Player.Running && !Player.Session.Detached && slot>=0)SwitchHost(slot);
        }
        CatStream ReadCapture()
        {
            var item=CatStream.Parse(MediaInput.Password);
            if(SoundInput.SecurePassword.Length>0)
            {
                string value=SoundInput.Password.Trim();
                CatStream audio=CatStream.Parse(value);
                item=value.StartsWith("mpv:",StringComparison.OrdinalIgnoreCase) ?
                    item.WithAudio(audio) : item.WithAudio(audio.Url);
            }
            return item;
        }
        async Task ResolvePage()
        {
            if(lookup!=null)return;
            CatStream capture;
            try {capture=ReadCapture();}
            catch(FormatException){Text("NetworkNote").Text="请先填写有效的猫抓模板或公开页面地址。";return;}
            if(capture.AudioStream!=null){Text("NetworkNote").Text="已指定音轨，请直接开始播放。";return;}
            var cancel=new CancellationTokenSource();lookup=cancel;
            Btn("ResolveStream").IsEnabled=false;
            Text("NetworkNote").Text="正在查找可用的画质与音轨…";
            try
            {
                var plan=await StreamResolver.ResolveAsync(capture,Resolver,cancel.Token);
                if(cancel.IsCancellationRequested || !streamShown)return;
                Text("NetworkNote").Text=plan.Notice;
                if(plan.Resolved)
                {
                    choices=plan;
                    var menu=Combo("StreamVariants");menu.Items.Clear();
                    foreach(var option in plan.Choices)
                        menu.Items.Add(new ComboBoxItem{Content=(String.IsNullOrWhiteSpace(option.Quality)?"原始直链":option.Quality)+
                            (option.Audio!=""?" · 分离音轨":"")});
                    menu.SelectedIndex=0;Show("StreamVariants",true);
                }
            }
            finally {lookup=null;cancel.Dispose();if(streamShown)ResolverStatus();}
        }
        internal static bool CaptureUsesChooser(CatStream stream,Preferences effective,bool neuralReady)
        {
            return !stream.IsAudio && stream.EngineHint!="lite" && neuralReady && effective.Scene==Scene.Film;
        }
        internal static string CaptureDefaultHint(CatStream stream)
        {
            // Without a chooser, follow the configured scene rather than inherit a
            // previous independent process. Explicit protocol engine hints still win.
            return String.IsNullOrEmpty(stream.EngineHint)?"auto":stream.EngineHint;
        }
        async Task OpenCapture(CatStream stream)
        {
            // Network captures have no filesystem directory or persisted per-film
            // quality settings; each new session takes a snapshot of the default.
            var draft=State.Defaults.Copy();
            if(!CaptureUsesChooser(stream,draft,PrivateImport.NeuralReady))
            {
                await OpenStream(stream,CaptureDefaultHint(stream),"",null,true);
                return;
            }
            if(Window.WindowState==WindowState.Minimized)Window.WindowState=WindowState.Normal;
            Window.Activate();
            var dlg=MakeLook(draft,true,false,false);
            // Give the incoming video its own taskbar entry even when the browser owns focus.
            dlg.ShowInTaskbar=true;
            dlg.WindowStartupLocation=WindowStartupLocation.CenterScreen;
            dlg.ContentRendered+=(sender,args)=>dlg.Activate();
            if(dlg.ShowDialog()!=true || closing)return;
            int engine=((ComboBox)dlg.FindName("LookEngine")).SelectedIndex;
            await OpenStream(stream,engine==2?"dlss5":engine==1?"lite":"auto","",null,true,engine==2?draft:null);
        }
        async Task SubmitStream()
        {
            if(!streamShown || Player.Busy || openingStream)return;
            CatStream stream;
            int index=Combo("StreamVariants").SelectedIndex;
            var plan=choices;
            try {stream=plan!=null && index>=0 ? plan.Choices[index] : ReadCapture();}
            catch(FormatException){Text("NetworkNote").Text="请检查链接、编码和请求头，只接受 HTTP(S) 媒体。";return;}
            string alias=Find<TextBox>("ResumeAlias").Text.Trim();
            if(alias.Contains("://") || alias.IndexOfAny(new[]{'?','&','='})>=0)
            {Text("NetworkNote").Text="请选择简短的续播代号，请勿填写链接或认证信息。";return;}
            int option=Combo("StreamEngine").SelectedIndex;
            string hint=option==1?"lite":option==2?"dlss5":null;
            Preferences draft=null;
            if(!stream.IsAudio && (hint??stream.EngineHint)=="dlss5" && PrivateImport.NeuralReady)
            {
                draft=State.Defaults.Copy();
                var dialog=MakeLook(draft,false,false,false,true);
                dialog.Owner=Window;
                if(dialog.ShowDialog()!=true || closing)return;
            }
            HideStream();
            bool ok=await OpenStream(stream,hint,alias,null,false,draft);
            if(!ok && !closing && plan!=null && index>=0 && index<plan.Choices.Length-1 &&
                plan.Choices.Last().Url!=stream.Url)
            {
                Report("选流失败，尝试猫抓原始直链");
                await OpenStream(plan.Choices.Last(),hint,alias,null,false,draft);
            }
        }
        async void ObserveAutoAudio(CatStream stream, NetworkMedia media)
        {
            try
            {
                if (!Player.Running || Player.Current.Network != media || !String.IsNullOrEmpty(media.Audio)) return;
                var tracks = await Player.Session.Read("track-list");
                if (tracks.Seq("track-list").OfType<Dictionary<string,object>>().Any(t=>t.Str("type")=="audio")) return;
                if (!StreamResolver.Available(Resolver)) { Report("缺少本机选流工具，可点对应音轨挂载"); return; }
                Report("正在为已抓取的纯视频查找匹配音轨…");
                var plan = await StreamResolver.ResolveAsync(stream,Resolver);
                var audio = StreamResolver.AutoAudioTrack(stream,plan);
                if(closing || Player.Busy || !Player.Running || Player.Current.Network != media ||
                   !String.IsNullOrEmpty(media.Audio) || streams.Any(t=>t.IsAudio)) return;
                if(audio==null) { Report("未找到匹配音轨，可点对应音频条目挂载"); return; }
                tracks = await Player.Session.Read("track-list");
                if(closing || Player.Busy || !Player.Running || Player.Current.Network!=media ||
                   !String.IsNullOrEmpty(media.Audio) || streams.Any(t=>t.IsAudio) ||
                   tracks.Seq("track-list").OfType<Dictionary<string,object>>().Any(t=>t.Str("type")=="audio")) return;
                await Player.AttachNetworkAudio(audio);
            }
            catch(Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Auto audio: "+ex.GetType().Name);
                if(!closing && Player.Current!=null && Player.Current.Network==media)
                    Report("自动音轨解析未完成，可手动挂载对应音频");
            }
        }

        // In tests only, the caller can supply a relay scoped to one synthetic origin.
        // There is no command-line, URL or preference flag to enable local destinations.
        internal async Task<bool> OpenStream(CatStream stream,string hint,string alias,StreamRelay transport=null,bool captured=false,Preferences tuning=null)
        {
            if(openingStream || closing || !Ready || Checking || Player.Busy || Profile==null)
            {if(transport!=null)transport.Dispose(); Report("请等待播放环境就绪");return false;}
            openingStream=true;
            NetworkMedia media=null;
            bool success=false;
            try
            {
                if(stream.IsAudio)
                {
                    if(transport!=null)transport.Dispose();
                    if(!Player.Running || Player.Current.Network==null){Report("请先打开对应的网络视频，再挂载音轨");return false;}
                    return await Player.AttachNetworkAudio(stream);
                }
                media=new NetworkMedia(stream,transport??new StreamRelay());
                var film=State.RemoteFilm(media,alias);
                var choice=hint??stream.EngineHint;
                var standard=State.Engine==Engine.Local ? Engine.Local : officialValid ? Engine.Aurora : Engine.Local;
                bool neural=choice=="dlss5" || (choice=="" && Player.Engine==Engine.Neural);
                Engine backend=neural && PrivateImport.NeuralReady ? Engine.Neural : standard;
                if(choice=="lite")film.Custom.NeuralMode=0;
                if(backend==Engine.Neural)
                {
                    if(tuning!=null)film.Custom=tuning.Copy();
                    film.Custom.NeuralMode=2;film.Custom.Motion=0;film.Custom.TrueHdr=false;
                    film.Custom.Scene=Scene.Film;film.Custom.ManualShader=0;
                    // Only one child can own RenoDX. Release the previous lease through a
                    // standard launch, then let Tick switch once the new source is seekable.
                    if(Player.Engine==Engine.Neural)backend=standard;
                }
                pendingFilm=null;
                Navigate("Player"); Window.UpdateLayout();
                success=await Player.Open(film,backend,Profile);
                if(!success && backend==Engine.Neural && !closing)
                {
                    film.Custom.NeuralMode=0;
                    backend=standard;
                    success=await Player.Open(film,standard,Profile);
                }
                if(!success)return false;
                folderRequest++;queue.Set(new string[0],false);
                Viewport.Focus();
                Text("NowTitle").Text="网络视频";Text("NowTitle").ToolTip="链接和请求头仅用于当前网络会话";
                atEnd=false;trackList="";UpdateOptions();PaintStatus();
                if(neural && backend!=Engine.Neural && film.Custom.NeuralMode!=2)Report("本机扩展不可用，已选择常规内核");
                if(captured && transport==null && StreamResolver.AutoAudioEligible(stream))
                    ObserveAutoAudio(stream,media);
                return true;
            }
            catch(Exception e)
            {
                System.Diagnostics.Trace.TraceWarning("Stream error: "+e.GetType().Name);
                Report("无法打开网络流，请检查地址、授权或音轨。");return false;
            }
            finally
            {
                if(!success && media!=null && (Player.Current==null || Player.Current.Network!=media))media.Dispose();
                openingStream=false;
            }
        }
    }
}
