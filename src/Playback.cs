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
        public bool Pause, Mute;
        public string Audio, Subtitle;
        public string[] Subs, AudioFiles;

        public static Snapshot From(Film movie, Library state)
        {
            return new Snapshot { Position=movie.Resume(), Speed=state.Speed, Volume=state.Volume, Mute=state.Mute,
                SubDelay=movie.SubDelay, AudioDelay=movie.AudioDelay, Audio=movie.Audio, Subtitle=movie.Subtitle,
                Subs=movie.ExtraSubs.ToArray(), AudioFiles=movie.ExtraAudio.ToArray() };
        }

        public static string TrackKey(Map track)
        {
            string external = track.Str("external-filename");
            return external.Length > 0 ? "file:" + external : "track:" + track.Str("id");
        }
        public static string Selected(Map data, string type)
        {
            var tr = data.Seq("track-list").OfType<Map>().FirstOrDefault(x => x.Str("type") == type && x.Yes("selected"));
            if (tr != null) return TrackKey(tr);
            return data.Str(type == "audio" ? "aid" : "sid") == "auto" ? null : "off";
        }
        public static Snapshot Capture(PlaybackSample sample, Film film, Library state)
        {
            var snap=From(film,state);
            snap.Position=sample.Pos; snap.Speed=sample.Speed;
            snap.Volume=sample.Raw.Num("volume",state.Volume); snap.Mute=sample.Raw.Yes("mute");
            snap.Pause=sample.Paused; snap.SubDelay=sample.Raw.Num("sub-delay");
            snap.AudioDelay=sample.Raw.Num("audio-delay");
            snap.Audio=Selected(sample.Raw,"audio"); snap.Subtitle=Selected(sample.Raw,"sub");
            var ext=sample.Raw.Seq("track-list").OfType<Map>().Where(t => t.Yes("external") &&
                File.Exists(t.Str("external-filename"))).ToList();
            snap.AudioFiles=ext.Where(t => t.Str("type")=="audio").Select(t => t.Str("external-filename")).ToArray();
            snap.Subs=ext.Where(t => t.Str("type")=="sub").Select(t => t.Str("external-filename")).ToArray();
            return snap;
        }

        static async Task SelectTrack(Mpv m, Map tracks, string type, string wanted, bool strict)
        {
            if (String.IsNullOrEmpty(wanted)) return;
            string prop=type == "audio" ? "aid" : "sid";
            if (wanted=="off") { await m.Set(prop,"no"); return; }
            var tr=tracks.Seq("track-list").OfType<Map>().FirstOrDefault(t => t.Str("type")==type &&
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
            await m.Set("sub-delay",SubDelay);
            await m.Set("audio-delay",AudioDelay);
            await m.Set("speed",Speed);
            await m.Set("volume",Volume);
            await m.Set("mute",Mute);
            if (!strict) return;
            var check=await m.Read("time-pos","pause","speed","volume","mute","sub-delay","audio-delay","track-list","aid","sid");
            if (!check.Yes("pause") || Math.Abs(check.Num("speed")-Speed)>.001 ||
                Math.Abs(check.Num("volume")-Volume)>.51 || check.Yes("mute")!=Mute ||
                Math.Abs(check.Num("sub-delay")-SubDelay)>.002 || Math.Abs(check.Num("audio-delay")-AudioDelay)>.002 ||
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
        Limits limits=new Limits();
        double changed, appliedAt, lastRequest, runningSince, checkAfter;
        string proposed;
        int slot=1, lastKey, failures;
        bool busy, polling, disposed, apiFailed;
        DateTime started;
        public Mpv Session { get; private set; }
        public Film Current { get; private set; }
        public PlaybackSample Last { get; private set; }
        public Plan Applied { get; private set; }
        public Probe Info { get; set; }
        public string LocalPath { get { return state.LocalExe; } }
        public bool Busy { get { return busy || disposed; } }
        public bool Running { get { return Session != null && Session.Alive; } }
        public double ActualFps { get { return meter.Fps; } }
        public int RecentDrops { get { return guard.DropDelta; } }
        public double Progress { get { return guard.Progress; } }
        public string Neural { get; private set; }
        public string Error { get; private set; }
        public string Pending { get; private set; }
        public string LastApi { get { return Running ? Session.Api : ""; } }
        public Engine Engine { get { return Running ? Session.Engine : state.Engine; } }
        public string KeyPress { get; private set; }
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
            meter.Reset();
            if (reset) { limits=new Limits(); apiFailed=false; failures=0; }
        }
        public void Remember()
        {
            if (Current == null || Last == null || Last.Pos<0 || Last.Waiting) return;
            var f=Current;
            f.Duration=Last.Duration;
            f.Position=Last.End || (f.Duration>0 && Last.Pos>=f.Duration-3) ? 0 : Math.Round(Last.Pos,3);
            f.W=Last.Input.Width; f.H=Last.Input.Height; f.Fps=Last.Input.Fps;
            f.Audio=Snapshot.Selected(Last.Raw,"audio");
            f.Subtitle=Snapshot.Selected(Last.Raw,"sub");
            f.SubDelay=Last.Raw.Num("sub-delay"); f.AudioDelay=Last.Raw.Num("audio-delay");
            state.Speed=Last.Speed; state.Volume=Last.Raw.Num("volume",state.Volume); state.Mute=Last.Raw.Yes("mute");
        }

        public async Task<bool> Open(Film film, Engine engine, Probe info, string api = null, bool keepLimits = false, bool? detached = null)
        {
            if (Busy || film==null) return false;
            busy=true;
            var old=Running ? Session : null;
            var previous=Current;
            var newSession=(Mpv)null;
            bool resume=false, committed=false; Exception failure=null;
            try
            {
                Error="";
                if (!File.Exists(film.Path) || !Files.Video(film.Path)) throw new IOException("找不到可播放的本地影片");
                string exe=PathFor(engine);
                if (!File.Exists(exe)) throw new IOException("该内核不存在，请在设置中检查");
                if (engine == Engine.Neural && !PrivateImport.NeuralReady) throw new IOException("本机独立渲染组件不完整");
                var wanted=state.For(film);
                if (api == null) api=Renderer.Preferred(engine,info,wanted);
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
                IntPtr target=separate ? IntPtr.Zero : view(next);
                if (target==IntPtr.Zero && !separate) throw new IOException("视频区域还未就绪");
                started=DateTime.UtcNow;
                var attempts=new List<string> { api };
                if (old==null && engine!=Engine.Neural)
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
                        await newSession.Start(film.Path,target,snap.Position,snap.Speed,snap.Volume,snap.Mute);
                        var picture=await newSession.Picture(snap.Position, engine==Engine.Neural ? 26 : 14);
                        if (!Files.Same(picture.Str("path"),film.Path)) throw new IOException("目标内核返回了不同的影片");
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
                if (same) await newSession.Picture(snap.Position);
                if (disposed) throw new OperationCanceledException();
                var ready=await PlaybackSample.Read(newSession);
                if (same && Math.Abs(ready.Pos-snap.Position)>.45) throw new IOException("定位校验未通过");
                if (!snap.Pause) await newSession.Set("pause",false);
                if (disposed) throw new OperationCanceledException();
                var toClose=Session;
                Session=newSession; newSession=null; slot=next; committed=true;
                Info=info; state.Engine=engine; Current=film; Last=ready;
                film.Viewed=DateTime.UtcNow.Ticks;
                Applied=null; proposed=null; runningSince=0; lastKey=0; KeyPress=null; Neural="";
                show(engine==Engine.Neural ? -1 : Session.Detached ? -2 : slot);
                Reconsider(!keepLimits);
                if (Session.Api!=api && !keepLimits)
                {
                    apiFailed=true; limits.NoBoost=true; limits.Reason="已回退至兼容输出";
                }
                if (toClose!=null) await Task.Run(() => toClose.Dispose());
                message(same ? "已核对画面、位置和播放状态" : "已打开 " + Path.GetFileName(film.Path));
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
                    Error=Files.Brief(e)+(old!=null && old.Alive && !committed ? "，已保留原播放" : "");
                    message(Error);
                }
                return false;
            }
            finally { busy=false; Pending=""; }
        }

        public async Task<bool> Send(params object[] command)
        {
            var m=Session;
            if (Busy || m==null || !m.Alive) return false;
            try
            {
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
        }
        public Task<bool> Set(string name,object value) { return Send("set_property",name,value); }
        void Fail(Plan plan,string reason)
        {
            if (plan.Route==Route.Motion) limits.Motion=0;
            else if (plan.Route==Route.Rtx) limits.NoVsr=true;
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
                var s=await PlaybackSample.Read(m);
                if (m!=Session || Busy) return;
                Last=s;
                var now=clock.Elapsed.TotalSeconds;
                if (s.Action.Int("id")!=lastKey)
                {
                    lastKey=s.Action.Int("id"); KeyPress=s.Action.Str("action");
                }
                meter.Add(s);
                if (s.Interrupted || !foreground) runningSince=0;
                else if (runningSince==0) runningSince=now;
                var d=surface();
                s.Fit(d);
                Screen=d;
                if (m.Engine==Engine.Neural && now>checkAfter)
                {
                    Neural=PrivateImport.NeuralStatus(started);
                    checkAfter=now+2;
                }
                var features=Info.Capabilities(m.Engine,d);
                features.TargetHdr=s.HdrTarget;
                if (m.Api=="basic") features.Gpu=false;
                var plan=EnhancementPolicy.Decide(s.Input,d,state.For(Current),features,limits);
                if (s.Waiting || s.End || !s.Input.Ready || d.ViewW<=0 || d.ViewH<=0) { guard.Reset(now); return; }
                if (proposed!=plan.Key) { proposed=plan.Key; changed=now; }
                bool needsChange=Applied==null || Applied.Key!=plan.Key;
                if (needsChange)
                {
                    bool immediate=s.Input.Hdr || Applied==null && now-lastRequest>.10;
                    if (!immediate && (now-changed<.48 || now-lastRequest<.32)) return;
                    string api=Renderer.ApiFor(plan,Info,m.Api);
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
                        bool firstPlain=Applied==null && !plan.Enhanced && !s.Raw.Seq("vf").Any() && !s.Raw.Seq("glsl-shaders").Any();
                        if (!firstPlain) await Renderer.Apply(m,plan);
                        Applied=plan; appliedAt=clock.Elapsed.TotalSeconds; runningSince=0;
                        guard.Reset(appliedAt); meter.Reset();
                    }
                    catch (Exception e) { applyFailure=e; }
                    try
                    {
                        if (applyFailure!=null)
                        {
                            Fail(plan,"增强启动失败 · "+Files.Brief(applyFailure));
                            if (m.Alive) await Renderer.Clear(m);
                        }
                    }
                    finally { busy=false; Pending=""; }
                    return;
                }
                Applied=plan;
                if (!plan.Enhanced) return;
                double active=runningSince==0 ? 0 : now-runningSince;
                bool missingMotion=plan.Route==Route.Motion && s.Filter("AuroraVfg")==null;
                if ((now-appliedAt>2 && (missingMotion || plan.Route!=Route.Motion) ||
                    (plan.Route==Route.Motion && active>7)) && !s.Verified(plan))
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
                    OutputFps=meter.Fps, Drops=s.TotalDrops, Generates=s.Generated, Seeks=s.Seeks,
                    Interrupted=s.Interrupted, Focused=foreground, Interpolating=plan.Route==Route.Motion });
                if (fault!=Fault.None)
                {
                    if (fault==Fault.Stalled) { limits.Motion=0; limits.Reason="未检测到持续生成，已暂停补帧"; }
                    else limits.Reduce(plan);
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

        async Task Recover(Mpv m,string reason)
        {
            if (m!=Session || disposed) return;
            Remember();
            bool retry=Applied!=null && Applied.Enhanced && failures==0 && m.Engine!=Engine.Neural && Last!=null && !Last.End;
            Session=null; show(-1);
            await Task.Run(()=>m.Dispose());
            if (retry)
            {
                failures++; limits.NoBoost=true; limits.Reason="增强异常退出，已回退至普通渲染";
                if (await Open(Current,m.Engine,Info,Info.D3D ? "d3d11" : "auto",true,false)) return;
            }
            Error=reason; message(reason);
        }

        public string TakeKey() { string result=KeyPress; KeyPress=null; return result; }
        public void Dispose()
        {
            disposed=true; Remember();
            Mpv.StopAll();
        }
    }
}

