// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Aurora
{
    using Map = Dictionary<string,object>;

    sealed class Snapshot
    {
        public double Position, Speed, Volume, SubDelay, AudioDelay;
        public bool Pause, Mute, SubHidden, SecondaryHidden;
        public string Secondary;
        public double SecondaryDelay;
        public double? SubScale, SubPosition;
        internal Map Adjustments;
        public string Audio, Subtitle;
        public string[] Subs, AudioFiles;

        public static Snapshot From(Film movie, Library state)
        {
            return new Snapshot { Position=movie.Resume(), Speed=state.Speed, Volume=state.Volume, Mute=state.Mute,
                SubDelay=movie.SubDelay, AudioDelay=movie.AudioDelay, Audio=movie.Audio, Subtitle=movie.Subtitle,
                SubHidden=movie.SubHidden,SubScale=movie.SubScale,SubPosition=movie.SubPosition,
                Secondary=movie.Secondary,SecondaryDelay=movie.SecondaryDelay,SecondaryHidden=movie.SecondaryHidden,
                Subs=movie.ExtraSubs.ToArray(), AudioFiles=movie.ExtraAudio.ToArray() };
        }

        public static string TrackKey(Map track)
        {
            string external = track.Str("external-filename");
            return external.Length > 0 ? "file:" + external : "track:" + track.Str("id");
        }
        public static string Selected(Map data, string type)
        {
            int wanted=data.Int(type=="audio"?"aid":type=="secondary"?"secondary-sid":"sid",-1);
            var tr = data.Seq("track-list").OfType<Map>().FirstOrDefault(x => x.Str("type") == (type=="secondary"?"sub":type) &&
                (wanted>0?x.Int("id")==wanted:type!="secondary" && x.Yes("selected") && x.Int("id")!=data.Int("secondary-sid",-1)));
            if (tr != null) return TrackKey(tr);
            return data.Str(type == "audio" ? "aid" : "sid") == "auto" ? null : "off";
        }
        public static Snapshot Capture(PlaybackSample sample, Film film, Library state)
        {
            var snap=From(film,state);
            snap.Position=sample.Pos; snap.Speed=sample.Raw.Num("user-data/aurora-hold",sample.Speed);
            snap.Volume=sample.Raw.Num("volume",state.Volume); snap.Mute=sample.Raw.Yes("mute");
            snap.Pause=sample.Paused; snap.SubDelay=sample.Raw.Num("sub-delay");
            snap.AudioDelay=sample.Raw.Num("audio-delay");
            snap.Audio=Selected(sample.Raw,"audio"); snap.Subtitle=Selected(sample.Raw,"sub");
            snap.Adjustments=new Map();
            foreach(string field in new[]{"video-rotate","video-zoom","video-pan-x","video-pan-y","keepaspect",
                "deband","audio-pitch-correction","contrast","brightness","gamma","saturation","hue","loop-file"})
            {
                object value=sample.Raw.Value(field);
                if(value!=null)snap.Adjustments[field]=value;
            }
            snap.Secondary=Selected(sample.Raw,"secondary");snap.SecondaryDelay=sample.Raw.Num("secondary-sub-delay");
            snap.SubHidden=!sample.Raw.Yes("sub-visibility");snap.SecondaryHidden=!sample.Raw.Yes("secondary-sub-visibility");
            snap.SubScale=sample.Raw.Num("sub-scale",1);snap.SubPosition=sample.Raw.Num("sub-pos",100);
            var ext=sample.Raw.Seq("track-list").OfType<Map>().Where(t => t.Yes("external") &&
                File.Exists(t.Str("external-filename"))).ToList();
            snap.AudioFiles=ext.Where(t => t.Str("type")=="audio").Select(t => t.Str("external-filename")).ToArray();
            snap.Subs=ext.Where(t => t.Str("type")=="sub").Select(t => t.Str("external-filename")).ToArray();
            return snap;
        }

        static async Task SelectTrack(Mpv m, Map tracks, string type, string wanted, bool strict)
        {
            if (String.IsNullOrEmpty(wanted)) return;
            string prop=type == "audio" ? "aid" : type=="secondary"?"secondary-sid":"sid";
            if (wanted=="off") { await m.Set(prop,"no"); return; }
            var tr=tracks.Seq("track-list").OfType<Map>().FirstOrDefault(t => t.Str("type")== (type=="secondary"?"sub":type) &&
                String.Equals(TrackKey(t),wanted,StringComparison.OrdinalIgnoreCase));
            if (tr != null) await m.Set(prop,tr.Int("id"));
            else if (strict) throw new IOException("目标内核缺少已选择的" + (type=="audio" ? "音轨" : "字幕"));
        }
        public async Task Restore(Mpv m, bool strict)
        {
            var tracks=await m.Read("track-list");
            var loaded=new HashSet<string>(tracks.Seq("track-list").OfType<Map>()
                .Select(t=>t.Str("external-filename")),StringComparer.OrdinalIgnoreCase);
            foreach (string file in AudioFiles.Concat(Subs))
            {
                if (loaded.Contains(file)) continue;
                if (!File.Exists(file)) { if (strict) throw new IOException("外部音轨或字幕已不可用"); continue; }
                await m.Command(AudioFiles.Contains(file) ? "audio-add" : "sub-add",file,"auto");
                loaded.Add(file);
            }
            tracks=await m.Read("track-list");
            await SelectTrack(m, tracks,"audio",Audio,strict);
            await SelectTrack(m, tracks,"sub",Subtitle,strict);
            if(Secondary!=null && Secondary!="off" && Secondary!=Subtitle)
                await SelectTrack(m,tracks,"secondary",Secondary,strict);
            if(SubHidden)await m.Set("sub-visibility",false);
            if(SecondaryHidden)await m.Set("secondary-sub-visibility",false);
            if(SecondaryDelay!=0)await m.Set("secondary-sub-delay",SecondaryDelay);
            if(SubScale.HasValue)await m.Set("sub-scale",SubScale.Value);
            if(SubPosition.HasValue)await m.Set("sub-pos",SubPosition.Value);
            if(Adjustments!=null)
                foreach(var change in Adjustments)await m.Set(change.Key,change.Value);
            await m.Set("sub-delay",SubDelay);
            await m.Set("audio-delay",AudioDelay);
            await m.Set("speed",Speed);
            await m.Set("volume",Volume);
            await m.Set("mute",Mute);
            if (!strict) return;
            var check=await m.Read("time-pos","pause","speed","volume","mute","sub-delay","audio-delay","track-list","aid","sid",
                "secondary-sid","sub-visibility","secondary-sub-visibility","secondary-sub-delay","sub-scale","sub-pos");
            if (!check.Yes("pause") || Math.Abs(check.Num("speed")-Speed)>.001 ||
                Math.Abs(check.Num("volume")-Volume)>.51 || check.Yes("mute")!=Mute ||
                Math.Abs(check.Num("sub-delay")-SubDelay)>.002 || Math.Abs(check.Num("audio-delay")-AudioDelay)>.002 ||
                check.Yes("sub-visibility")==SubHidden || Math.Abs(check.Num("secondary-sub-delay")-SecondaryDelay)>.002 ||
                (Secondary!=null && Secondary!="off" && !String.Equals(Selected(check,"secondary"),Secondary,StringComparison.OrdinalIgnoreCase)) ||
                (Audio!=null && !String.Equals(Selected(check,"audio"),Audio,StringComparison.OrdinalIgnoreCase)) ||
                (Subtitle!=null && !String.Equals(Selected(check,"sub"),Subtitle,StringComparison.OrdinalIgnoreCase)))
                throw new IOException("目标内核的音轨、字幕或播放状态与原会话不符");
        }
    }

    // Accessed on the window's dispatcher. Requests never block WPF on named-pipe reads.
    sealed class Playback : IDisposable
    {
        readonly Library state;
        readonly Func<int,IntPtr> view;
        readonly Action<int> show;
        readonly Func<Surface> surface;
        readonly Action<string> message;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Guard guard = new Guard();
        readonly RateMeter meter = new RateMeter();
        PresentationTrial pacing=new PresentationTrial();
        ContentProbe content = new ContentProbe();
        Limits limits=new Limits();
        double changed, appliedAt, lastRequest, runningSince, checkAfter;
        string proposed;
        int slot=1, lastKey, failures;
        bool polling, disposed, apiFailed, neuralBlocked;
        Mpv focusSession;
        bool focusValue;
        double neuralStart;
        public void RetryNeural(){neuralBlocked=false;}
        readonly System.Threading.SemaphoreSlim controls=new System.Threading.SemaphoreSlim(1,1);
        TaskCompletionSource<bool> changing;
        bool busy
        {
            get {return changing!=null;}
            set
            {
                if(value && changing==null)changing=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if(!value && changing!=null){var done=changing; changing=null; done.TrySetResult(true);}
            }
        }

        public Mpv Session { get; private set; }
        public Film Current { get; private set; }
        public PlaybackSample Last { get; private set; }
        public Plan Applied { get; private set; }
        public Probe Info { get; set; }
        public string LocalPath { get { return state.LocalExe; } }
        public bool Busy { get { return busy || disposed; } }
        public bool Running { get { return Session != null && Session.Alive; } }
        public bool ReturnToFull {get;private set;}
        public bool NetworkInterrupted
        {
            get
            {
                var net=Current==null?null:Current.Network;
                if(net==null || Last==null || !Last.End)return false;
                // A failed speculative request (e.g. loading an invalid alternate
                // audio) must not turn the genuine end of a finite video into a fault.
                return net.TransferFailure>0 || (net.ActiveFailure>0 &&
                    (Last.Duration<=0 || Last.Pos<Math.Max(Current.Duration,Last.Duration)-1));
            }
        }
        public string NetworkStatus
        {
            get
            {
                var net=Current==null?null:Current.Network;
                if(net==null)return "";
                if(NetworkInterrupted)
                {
                    int code=net.TransferFailure>0?net.TransferFailure:net.ActiveFailure;
                    return code==401 || code==403 || code==410 ?
                        "网络连接或授权已失效，播放位置已保留。请重新抓取该视频。" :
                        "网络媒体传输中断，未确认播完。已保留播放位置；请重试或重新抓取。";
                }
                return net.Recovering?"网络暂时中断，正在有限重试…":"";
            }
        }
        public double ActualFps { get { return meter.Fps; } }
        public int RecentDrops { get { return guard.DropDelta; } }
        public double Progress { get { return guard.Progress; } }
        public string Neural { get; private set; }
        public string Error { get; private set; }
        public string Pending { get; private set; }
        public string LastApi { get { return Running ? Session.Api : ""; } }
        public Engine Engine { get { return Running ? Session.Engine : state.Engine; } }
        readonly Queue<string> keyPresses = new Queue<string>();
        public Surface Screen { get; private set; }

        public Playback(Library library, Func<int,IntPtr> getHost, Action<int> showHost, Func<Surface> getScreen, Action<string> notify)
        {
            state=library; view=getHost; show=showHost; surface=getScreen; message=notify;
        }
        public string PathFor(Engine engine)
        {
            return engine == Engine.Neural ? PrivateImport.NativePlayer :
                engine == Engine.Local ? state.LocalExe : Components.Player;
        }
        public void Reconsider(bool reset)
        {
            proposed=null; lastRequest=clock.Elapsed.TotalSeconds;
            guard.Reset(lastRequest);
            runningSince=0;
            meter.Reset();
            if (reset) { pacing=new PresentationTrial(); limits=new Limits(); apiFailed=false; failures=0; }
        }
        public void Remember()
        {
            if (Current == null || Last == null || Last.Pos<0 || Last.Waiting) return;
            var f=Current;
            f.Duration=Last.Duration;
            f.Position=!NetworkInterrupted && (Last.End || (f.Duration>0 && Last.Pos>=f.Duration-3)) ? 0 : Math.Round(Last.Pos,3);
            if(f.Network!=null)state.RememberNetwork(f);
            f.W=Last.Input.Width; f.H=Last.Input.Height; f.Fps=Last.Input.Fps;
            f.Audio=Snapshot.Selected(Last.Raw,"audio");
            f.Subtitle=Snapshot.Selected(Last.Raw,"sub");
            f.SubDelay=Last.Raw.Num("sub-delay"); f.AudioDelay=Last.Raw.Num("audio-delay");
            f.SubHidden=!Last.Raw.Yes("sub-visibility");
            f.SubScale=Last.Raw.Num("sub-scale",1); f.SubPosition=Last.Raw.Num("sub-pos",100);
            f.Secondary=Snapshot.Selected(Last.Raw,"secondary"); f.SecondaryDelay=Last.Raw.Num("secondary-sub-delay");
            f.SecondaryHidden=!Last.Raw.Yes("secondary-sub-visibility");
            state.Speed=Last.Raw.Num("user-data/aurora-hold",Last.Speed); state.Volume=Last.Raw.Num("volume",state.Volume); state.Mute=Last.Raw.Yes("mute");
        }

        public async Task<bool> Open(Film film, Engine engine, Probe info, string api = null, bool keepLimits = false, bool? detached = null)
        {
            if (Busy || film==null) return false;
            busy=true;
            var old=Running ? Session : null;
            var previous=Current;
            var newSession=(Mpv)null;
            bool resume=false, committed=false; Exception failure=null;
            bool networkWasInterrupted=NetworkInterrupted;
            int networkFailureBefore=film.Network==null?0:film.Network.TransferFailure;
            try
            {
                Error="";
                if (film.Network==null && (!File.Exists(film.Path) || !Files.Video(film.Path))) throw new IOException("找不到可播放的本地影片");
                string exe=PathFor(engine);
                if (!File.Exists(exe)) throw new IOException("该内核不存在，请在设置中检查");
                if (engine == Engine.Neural && !PrivateImport.NeuralReady) throw new IOException("本机独立渲染组件不完整");
                var wanted=state.For(film);
                int neuralPercent=0;
                bool neuralFull=false;
                if(engine==Engine.Neural)
                {
                    var screen=surface();
                    if(old!=null && previous==film && Last!=null)
                    {
                        if(!NeuralPolicy.Safe(Last.Input) || screen.Hdr) throw new IOException("请使用低帧率 SDR 片源和 SDR 输出");
                        neuralFull=Last.OSD.Int("w")>=screen.Width-4 && Last.OSD.Int("h")>=screen.Height-4;
                        if(!neuralFull){screen.Width=Math.Min(1920,screen.Width);screen.Height=Math.Min(1080,screen.Height);}
                        neuralPercent=NeuralPolicy.Budget(Last.Input,screen,wanted);
                    }
                    else neuralPercent=NeuralPolicy.LoadLimit(wanted);
                }
                if (api == null)
                {
                    api=Renderer.Preferred(engine,info,wanted);
                    if(previous==film && engine!=Engine.Neural && wanted.Scene==Scene.Auto &&
                       content.Kind==PictureKind.Lines && info.Vulkan)api="vulkan";
                }
                bool same=old!=null && previous==film;
                var snap=Snapshot.From(film,state);
                if (old!=null)
                {
                    var before=await PlaybackSample.Read(old);
                    if (same && (!before.Raw.Yes("seekable") || before.Pos<0 || before.Waiting))
                        throw new IOException("请在影片可定位且缓冲完成后切换");
                    resume=!before.Paused;
                    if (resume) await old.Set("pause",true);
                    Last=await PlaybackSample.Read(old);
                    Remember();
                    if (same)
                    {
                        snap=Snapshot.Capture(Last,previous,state);
                        snap.Pause=!resume;
                    }
                }
                Pending=same ? "正在验证目标内核的画面和位置…" : "正在打开影片…";
                message(Pending);
                int next=1-slot;
                bool separate=engine==Engine.Neural || (detached ?? (api=="vulkan" && wanted.Motion>0 &&
                    wanted.Scene!=Scene.Original && engine==Engine.Aurora && info.Motion));
                bool preserveFull=old!=null && Last!=null && Last.Raw.Yes("fullscreen");
                IntPtr target=separate ? IntPtr.Zero : view(next);
                if (target==IntPtr.Zero && !separate) throw new IOException("视频区域还未就绪");

                var attempts=new List<string> { api };
                if (old==null && engine!=Engine.Neural && film.Network==null)
                {
                    if (api=="vulkan" && info.D3D) attempts.Add("d3d11");
                    else if (api=="d3d11" && info.Vulkan) attempts.Add("vulkan");
                    if (api!="basic") attempts.Add("basic");
                }
                foreach (string candidate in attempts)
                {
                    newSession=new Mpv(exe,engine,candidate);
                    try
                    {
                        // Probe the duration first on a fresh capture. An expired alias must never
                        // seek past EOF or jump into another video before the stream has been identified.
                        double start=film.Network!=null && !same ? 0 : snap.Position;
                        await newSession.Start(film.Path,target,start,snap.Speed,snap.Volume,snap.Mute,separate && (preserveFull || neuralFull) ? new[]{"--fullscreen=yes"} : null,film.Network,neuralPercent,
                            state.BufferMode!=2 && film.Network==null && wanted.Motion==0 &&
                            (engine==Engine.Neural || engine==Engine.Aurora && candidate=="vulkan" && info.RtxCandidate),
                            state.BufferMode==1 && film.Network==null && wanted.Motion==0 && engine==Engine.Aurora &&
                            candidate=="vulkan" && info.RtxCandidate,wanted);
                        var picture=await newSession.Picture(start, engine==Engine.Neural ? 26 : 14);
                        if (film.Network!=null)
                        {
                            if (picture.Str("path")!=film.Network.Video) throw new IOException("网络播放源不一致");
                            await NetworkMedia.SelectAudio(newSession,film.Network.Audio);
                            if (!same && snap.Position>0)
                            {
                                if(picture.Yes("seekable") && Math.Abs(film.Duration-picture.Num("duration"))<=1 &&
                                    snap.Position<picture.Num("duration")-2)
                                {
                                    await newSession.Command("seek",snap.Position,"absolute+exact");
                                    await newSession.Picture(snap.Position);
                                }
                                else snap.Position=0;
                            }
                        }
                        else if (!Files.Same(picture.Str("path"),film.Path)) throw new IOException("目标内核返回了不同的影片");
                        break;
                    }
                    catch (Exception startError)
                    {
                        newSession.Dispose(); newSession=null;
                        if (candidate==attempts.Last() || disposed) throw;
                        message("输出初始化失败，尝试兼容模式 · " + Files.Brief(startError));
                    }
                }
                await snap.Restore(newSession,same);
                if(state.SkipChapters)await newSession.Command("script-message-to","daily","aurora-skip",same?"keep":"yes");
                if (same) await newSession.Picture(snap.Position);
                if (disposed) throw new OperationCanceledException();
                var ready=await PlaybackSample.Read(newSession);
                if(engine==Engine.Neural && (!NeuralPolicy.Safe(ready.Input) || surface().Hdr))
                    throw new IOException("此片源或输出不适合神经增强");
                if (same && Math.Abs(ready.Pos-snap.Position)>.45) throw new IOException("定位校验未通过");
                // First presentation initializes the neural runtime. Keep the media clock
                // paused while the model compiles and the feed receives its warm-up frames.
                if(engine==Engine.Neural && newSession.Reconstruction!=null && !snap.Pause)
                {
                    var targetScreen=surface();
                    ready.Fit(targetScreen);
                    var first=EnhancementPolicy.Decide(ready.Input,targetScreen,wanted,
                        info.Capabilities(engine,targetScreen),keepLimits?limits:new Limits());
                    if(first.NeuralScale && File.Exists(Path.Combine(Files.Shaders,first.NeuralShader)))
                        await Renderer.Apply(newSession,first);
                    if(wanted.NeuralLoad==1 && ready.Duration>0 && ready.Duration<=30)
                        await newSession.Set("framedrop","no");
                }
                if (!snap.Pause) await newSession.Set("pause",false);
                if (disposed) throw new OperationCanceledException();
                var toClose=Session;
                Session=newSession; newSession=null; slot=next; committed=true;
                Info=info; Current=film; Last=ready;
                if(film.Network!=null && same && networkWasInterrupted && !ready.End &&
                    networkFailureBefore==film.Network.TransferFailure)film.Network.ClearTransferFailure();
                if (previous!=film){content=new ContentProbe();neuralBlocked=false;}
                neuralStart=clock.Elapsed.TotalSeconds;checkAfter=0;
                film.Viewed=DateTime.UtcNow.Ticks;
                Applied=null; proposed=null; runningSince=0; lastKey=0; keyPresses.Clear(); Neural="";
                ReturnToFull=preserveFull && old!=null && old.Detached && !Session.Detached;
                show(engine==Engine.Neural ? -1 : Session.Detached ? -2 : slot);
                ReturnToFull=false;
                Reconsider(!keepLimits);
                if (Session.Api!=api && !keepLimits)
                {
                    apiFailed=true; limits.NoBoost=true; limits.Reason="已回退至兼容输出";
                }
                if (toClose!=null) await Task.Run(() => toClose.Dispose());
                if (previous!=null && previous!=film && previous.Network!=null) previous.Network.Dispose();
                message(same ? "已核对画面、位置和播放状态" : "已打开 " + film.Title());
                return true;
            }
            catch (Exception caught) { failure=caught; }
            finally { if (failure==null) { busy=false; Pending=String.Empty; } }
            try
            {
                var e = failure;
                if (newSession!=null) await Task.Run(() => newSession.Dispose());
                if (!committed && !disposed) show(old==null ? -1 : old.Detached ? (old.Engine==Engine.Neural ? -1 : -2) : slot);
                if (!committed && old!=null && old.Alive && resume)
                {
                    try { await old.Set("pause",false); }
                    catch (IOException error) { Error="原会话未能继续 · " + Files.Brief(error); }
                }
                if (!disposed)
                {
                    Error=(film.Network!=null ? "网络播放未完成，请检查链接、音轨或内核"+
                        (film.Network.Failure>0 ? "（HTTP "+film.Network.Failure+"）" : "") : Files.Brief(e))+(old!=null && old.Alive && !committed ? "，已保留原播放" : "");
                    message(Error);
                }
                return false;
            }
            finally { busy=false; Pending=""; }
        }

        public async Task<bool> AttachNetworkAudio(CatStream audio)
        {
            if (Busy || !Running || Current==null || Current.Network==null) return false;
            busy=true;
            try
            {
                await Current.Network.Attach(Session,audio);
                Last=await PlaybackSample.Read(Session);
                Remember(); Reconsider(false); message("已挂载并核对网络音轨");
                return true;
            }
            catch (Exception) { Error="音轨加载失败，请检查来源与有效期"; message(Error); return false; }
            finally { busy=false; }
        }

        public async Task<bool> Send(params object[] command)
        {
            var film=Current;
            if(disposed || film==null)return false;
            await controls.WaitAsync();
            Mpv m=null;
            try
            {
                // Keep pause/seek ordering across shader compilation and same-film renderer handoff.
                while (busy && !disposed) await changing.Task;
                if(disposed || Current!=film || !Running)return false;
                m=Session;
                await m.Command(command);
                if ((string)command[0]=="seek" || (command.Length>1 && ((string)command[1]=="speed" || (string)command[1]=="pause")))
                    Reconsider(false);
                return true;
            }
            catch (Exception ex)
            {
                if (m==Session && !disposed) { Error=Files.Brief(ex); message(Error); }
                return false;
            }
            finally { controls.Release(); }
        }
        public Task<bool> Set(string name,object value) { return Send("set_property",name,value); }
        internal static bool VerificationDue(Plan plan,bool missingMotion,double sinceApply,double continuousPlayback)
        {
            // Paused/background/seek intervals do not count toward failure to observe a new pass.
            return sinceApply>3 && continuousPlayback>3 && (plan.Route!=Route.Motion || missingMotion || continuousPlayback>7);
        }
        void Fail(Plan plan,string reason)
        {
            if (plan.Route==Route.Motion)
            {
                limits.ReduceMotion(plan,reason,!apiFailed);
                reason=limits.Reason;
            }
            else if (plan.Route==Route.Rtx) limits.NoVsr=true;
            else if (!limits.Light && (plan.Route==Route.Art || plan.Route==Route.Classic || plan.Route==Route.Clean))
            { limits.Light=true;reason+="，改试轻量模型"; }
            else limits.NoBoost=true;
            limits.Reason=reason;
            Error=reason;
            message(reason);
            proposed=null; Applied=null; runningSince=0;
            guard.Reset(clock.Elapsed.TotalSeconds);
        }

        public async Task Tick(bool foreground)
        {
            if (Busy || polling || Session==null) return;
            polling=true;
            string recoverReason=null;
            var m=Session;
            try
            {
                if (!m.Alive) { await Recover(m,"内核已退出"); return; }
                if(focusSession!=m || focusValue!=foreground)
                {
                    await m.Set("user-data/aurora-active",foreground);
                    focusSession=m;focusValue=foreground;
                    if(m!=Session || Busy)return;
                }
                var s=await PlaybackSample.Read(m);
                if (m!=Session || Busy) return;
                bool seekChanged=Last!=null && s.Seeks!=Last.Seeks;
                Last=s;
                var now=clock.Elapsed.TotalSeconds;
                var events=s.Action.Seq("events").OfType<Map>().OrderBy(x=>x.Int("id")).ToArray();
                if(events.Length==0 && s.Action.Int("id")>lastKey) events=new[]{s.Action};
                foreach(var e in events)
                {
                    if(e.Int("id")<=lastKey)continue;
                    lastKey=e.Int("id");
                    string action=e.Str("action");
                    if(action.Length==0)continue;
                    if(keyPresses.Count>=32)keyPresses.Dequeue();
                    keyPresses.Enqueue(action);
                }
                meter.Add(s);
                if (s.Interrupted || !foreground || seekChanged) runningSince=0;
                else if (runningSince==0) runningSince=now;
                var d=surface();
                s.Fit(d);
                Screen=d;
                if (m.Engine==Engine.Neural && now>checkAfter)
                {
                    var nr=m.Reconstruction;
                    if(nr!=null){nr.Poll(); Neural=nr.StyleName+" · "+nr.State;s.NeuralVerified=nr.Verified;}
                    else Neural="未取得神经渲染证据";
                    checkAfter=now+2;
                }
                var features=Info.Capabilities(m.Engine,d);
                features.TargetHdr=s.HdrTarget;
                if (m.Api=="basic") features.Gpu=false;
                if (apiFailed || (!s.Raw.Yes("seekable") && m.Api!="vulkan")) features.Vulkan=false;
                var preferences=state.For(Current);
                // If both model budgets are exceeded and VSR is ineligible, a readback cannot
                // affect the plan. Avoid synchronizing a high-rate GPU surface to the CPU.
                bool skipReadback=preferences.Aim==Aim.Window && !preferences.TrueHdr && features.Vulkan &&
                    d.Hz>=48 && s.Input.EffectiveFps>=48 && s.Input.Pixels*s.Input.EffectiveFps>125e6;
                if (features.Gpu && !skipReadback && !(preferences.Motion>0 && features.Vfg &&
                    EnhancementPolicy.MotionRate(s.Input,d,preferences,limits)>0))
                {
                    await content.Observe(m,s,preferences,now);
                    if (Busy || Session!=m) return;
                }
                if(m.Engine!=Engine.Neural && !neuralBlocked && preferences.NeuralMode>0 && !s.Interrupted &&
                    s.Raw.Yes("seekable") && Info.RtxCandidate && NeuralPolicy.Wants(preferences,s.Input,d,limits) &&
                    PrivateImport.NeuralReady && (preferences.NeuralMode==2 || NeuralPolicy.Enabled()))
                {
                    neuralBlocked=true;
                    if(await Open(Current,Engine.Neural,Info,"d3d11",true,true))return;
                    limits.Reason="独立增强不可用，已保留标准播放";
                    return;
                }
                if(m.Engine==Engine.Neural && !s.Interrupted && s.Input.Ready && s.Raw.Yes("seekable") &&
                    now-neuralStart>2 && (!NeuralPolicy.Safe(s.Input) || d.Hdr ||
                    (runningSince>0 && now-runningSince>16 && m.Reconstruction!=null &&
                     (m.Reconstruction.Disabled ? preferences.NeuralMode==1 : m.Reconstruction.ConfirmationTimedOut))))
                {
                    await LeaveNeural("未满足安全条件或未检测到神经求值");return;
                }
                var plan=EnhancementPolicy.Decide(s.Input,d,preferences,features,limits);
                if (s.Waiting || s.End || s.Raw.Value("user-data/aurora-hold")!=null || !s.Input.Ready || d.ViewW<=0 || d.ViewH<=0) { guard.Reset(now); return; }
                if (proposed!=plan.Key) { proposed=plan.Key; changed=now; }
                bool needsChange=Applied==null || Applied.Key!=plan.Key;
                if (needsChange)
                {
                    bool immediate=s.Input.Hdr || Applied==null && now-lastRequest>.10;
                    if (!immediate && (now-changed<.48 || now-lastRequest<.32)) return;
                    string api=Renderer.ApiFor(plan,Info,m.Api);
                    if(!s.Raw.Yes("seekable") && plan.Shader && m.Api=="d3d11")api=m.Api;
                    bool separate=plan.Route==Route.Motion || m.Engine==Engine.Neural;
                    if (api!=m.Api || m.Detached!=separate)
                    {
                        if ((apiFailed && plan.Enhanced) || !await Open(Current,m.Engine,Info,api,true,separate))
                        {
                            apiFailed=true;
                            Fail(plan,"渲染器切换失败 · "+Error);
                        }
                        return;
                    }
                    busy=true;
                    Exception applyFailure=null;
                    try
                    {
                        Pending=plan.Shader ? "正在编译 " + plan.Name + "，初次可能需要数秒…" :
                            plan.Route==Route.Motion ? "正在启动补帧模块…" : "正在适配画面…";
                        if (plan.Enhanced) message(Pending);
                        bool firstPlain=Applied==null && !plan.NeuralScale && !plan.Enhanced && !s.Raw.Seq("vf").Any() && !s.Raw.Seq("glsl-shaders").Any();
                        bool preloaded=Applied==null && plan.NeuralScale && s.Raw.Seq("glsl-shaders").Count()==1 &&
                            Files.Same(s.Raw.Seq("glsl-shaders").First() as string,Path.Combine(Files.Shaders,plan.NeuralShader));
                        if (!firstPlain && !preloaded) await Renderer.Apply(m,plan);
                        Applied=plan; appliedAt=clock.Elapsed.TotalSeconds; runningSince=0;
                        guard.Reset(appliedAt); meter.Reset();
                    }
                    catch (Exception e) { applyFailure=e; }
                    try
                    {
                        if (applyFailure!=null)
                        {
                            if(plan.NeuralScale){limits.Light=true;message("超分加载失败，保留 DLSS 5 · "+Files.Brief(applyFailure));}
                            else Fail(plan,"增强启动失败 · "+Files.Brief(applyFailure));
                            if (m.Alive) await Renderer.Clear(m);
                        }
                    }
                    finally { busy=false; Pending=""; }
                    return;
                }
                Applied=plan;
                if (!plan.Enhanced && !limits.CanRecover && !pacing.Comparing && plan.Route!=Route.Neural) return;
                double active=runningSince==0 ? 0 : now-runningSince;
                bool missingMotion=plan.Route==Route.Motion && s.Filter("AuroraVfg")==null;
                if(plan.NeuralScale && foreground && !s.Interrupted && active>4 && now-appliedAt>4 && !s.NeuralScaleActive(plan))
                {
                    limits.Light=true;message("未核验到超分，保留 DLSS 5");return;
                }
                if (plan.Enhanced && foreground && !s.Interrupted &&
                    VerificationDue(plan,missingMotion,now-appliedAt,active) && !s.Verified(plan))
                {
                    busy=true;
                    try
                    {
                        await Renderer.Clear(m);
                        Fail(plan,plan.Name+" 未能核验，自动切回可用路线");
                    }
                    finally { busy=false; }
                    return;
                }
                var fault=guard.Sample(new Health { Time=now, Position=s.Pos, Speed=s.Speed, Expected=s.Input.EffectiveFps*plan.Multiplier,
                    OutputFps=meter.Fps, GpuMs=s.GpuMs, Drops=s.TotalDrops, DecoderDrops=s.DecDrops,
                    AvSync=s.Raw.Value("avsync")==null?(double?)null:s.Raw.Num("avsync"), Generates=s.Generated, Seeks=s.Seeks,
                    Interrupted=s.Interrupted, Focused=foreground, Interpolating=plan.Route==Route.Motion });
                if (pacing.Comparing)
                {
                    // Do not descend another tier during the A/B trial. The decision
                    // is made only on continuously running foreground playback.
                    var trialLoss=pacing.Measure(now,s.Drops,s.Seeks,!s.Interrupted && foreground && active>2 && now-appliedAt>2);
                    if (trialLoss.HasValue)
                    {
                        var prior=pacing.Complete(trialLoss.Value,guard.PresentationLimited);
                        if(prior!=null)
                        {
                            limits=prior;
                            limits.Reason="降低画质未改善呈现掉帧，恢复原画质；可按 Tab 查看掉帧";
                            message(limits.Reason);guard.Reset(now);proposed=null;return;
                        }
                    }
                    if(pacing.Comparing)
                    {
                        if(fault==Fault.Stalled || (fault==Fault.Overload && !guard.PresentationLimited))pacing.Cancel();
                        else return;
                    }
                }
                if (limits.CanRecover && guard.Stable && fault==Fault.None)
                {
                    limits.Recover(); guard.Reset(now); proposed=null; message(limits.Reason);
                }
                if(fault!=Fault.None && plan.Route==Route.Neural && s.Raw.Yes("seekable") && now-neuralStart>9)
                {
                    if(plan.NeuralScale){limits.Light=true;message("持续掉帧，先关闭超分，保留 DLSS 5");guard.Reset(now);return;}
                    await LeaveNeural("独立渲染持续掉帧");return;
                }
                if (fault!=Fault.None && plan.Enhanced)
                {
                    bool presentation=fault==Fault.Overload && preferences.QualityFirst &&
                        guard.PresentationLimited && !s.Interrupted && plan.Shader;
                    if(presentation && pacing.HoldQuality)return;
                    bool compare=presentation && !pacing.Comparing && pacing.Start(limits,guard.DropRate);
                    if(compare)limits=limits.TrialCopy();
                    if (fault==Fault.Stalled && plan.Route==Route.Motion)
                        limits.ReduceMotion(plan,"未检测到持续生成");
                    else limits.Reduce(plan);
                    if(compare)limits.Reason="检测到呈现掉帧，试降一级并对比实际掉帧；无改善将恢复画质";
                    message(limits.Reason);
                    guard.Reset(now); proposed=null;
                }
            }
            catch (Exception e)
            {
                if (m==Session && !Busy)
                {
                    if (!m.Alive) recoverReason=Files.Brief(e);
                    else { Error=Files.Brief(e); message(Error); }
                }
            }
            finally { polling=false; }
            if (recoverReason!=null) await Recover(m,recoverReason);
        }

        async Task LeaveNeural(string why)
        {
            neuralBlocked=true;
            neuralStart=clock.Elapsed.TotalSeconds;
            if(await Open(Current,state.Engine==Engine.Local?Engine.Local:Engine.Aurora,Info,null,true,false))
            {
                limits.Reason=why+"，已恢复标准播放"; message(limits.Reason);
            }
            else neuralStart+=30;
        }
        async Task Recover(Mpv m,string reason)
        {
            if (m!=Session || disposed) return;
            Remember();
            bool retry=Applied!=null && Applied.Enhanced && failures==0 && m.Engine!=Engine.Neural && Last!=null && !Last.End;
            Session=null; show(-1);
            await Task.Run(()=>m.Dispose());
            if (retry)
            {
                failures++;
                if (Applied.Route==Route.Motion)
                    limits.ReduceMotion(Applied,"补帧内核异常退出",false);
                limits.NoBoost=true; limits.Reason="增强异常退出，已回退至普通渲染";
                if (await Open(Current,m.Engine,Info,Info.D3D ? "d3d11" : "auto",true,false)) return;
            }
            Error=reason; message(reason);
        }

        public string TakeKey() { return keyPresses.Count>0?keyPresses.Dequeue():null; }
        public void Dispose()
        {
            disposed=true; busy=false; Remember();
            if(Current!=null && Current.Network!=null)Current.Network.Dispose();
            Mpv.StopAll();
        }
    }
}
