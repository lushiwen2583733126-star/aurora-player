// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Aurora
{
    using Map = Dictionary<string,object>;

    static class Run
    {
        // Windows CommandLineToArgvW quoting; neither a shell nor cmd.exe is involved.
        public static string Quote(string arg)
        {
            var sb = new StringBuilder("\"");
            int slash = 0;
            foreach (char ch in arg)
            {
                if (ch == '\\') { slash++; continue; }
                sb.Append('\\', ch == '"' ? 2 * slash + 1 : slash);
                sb.Append(ch); slash = 0;
            }
            return sb.Append('\\', slash * 2).Append('"').ToString();
        }

        public static ProcessStartInfo Info(string exe, IEnumerable<string> args, string cwd)
        {
            return new ProcessStartInfo(exe, String.Join(" ", args.Select(Quote))) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd };
        }

        public static string Output(string exe, params string[] args)
        {
            var info = Info(exe, new[] {"--no-config", "--load-scripts=no", "--terminal=yes"}.Concat(args), Files.Config);
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.StandardOutputEncoding = Files.Utf8;
            using (var p = Process.Start(info))
            {
                Task<string> output = p.StandardOutput.ReadToEndAsync();
                Task<string> errors = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(8000)) { p.Kill(); throw new TimeoutException("内核检测超时"); }
                return output.Result + "\n" + errors.Result;
            }
        }
    }

    // A dedicated random pipe per process. Serialize requests in one batch; UTF-8 line JSON.
    // No player logs, IPC data or private media names are written to a shared directory.
    sealed class Mpv : IDisposable
    {
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out int pid);
        bool remote,loadFailed;
        static readonly ConcurrentDictionary<int,Mpv> Children = new ConcurrentDictionary<int,Mpv>();
        readonly SemaphoreSlim gate = new SemaphoreSlim(1,1);
        readonly string endpoint = "Aurora-" + Guid.NewGuid().ToString("N");
        readonly JavaSerializer codec = new JavaSerializer();
        Process process;
        NamedPipeClientStream pipe;
        StreamReader reader;
        StreamWriter writer;
        int closed;
        long count;
        public readonly string Stats;
        public readonly string Exe, Api;
        public readonly Engine Engine;
        public readonly bool Probe;
        public NeuralRun Reconstruction {get;private set;}
        public bool Detached { get; private set; }
        public int Id { get; private set; }
        public bool Alive
        {
            get
            {
                try { return closed == 0 && process != null && !process.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }
        public IntPtr Window { get { if (!Alive) return IntPtr.Zero; process.Refresh(); return process.MainWindowHandle; } }

        public Mpv(string exe, Engine engine, string api, bool probe = false)
        {
            Exe = exe; Engine = engine; Api = api; Probe = probe;
            Stats = Path.Combine(Files.Cache, endpoint + ".stat");
        }

        internal static string Decoder(Engine engine,string api,bool direct)
        {
            // ReShade needs a copy-backed surface. Native D3D11 failed at feature evaluation.
            if(engine==Engine.Neural)return "nvdec-copy";
            if(api=="vulkan")return direct?"nvdec,d3d11va-copy":"d3d11va-copy";
            return api=="basic"?"no":"auto-safe";
        }

        public async Task Start(string file, IntPtr host, double position, double speed, double volume, bool mute,
                                IEnumerable<string> extras = null, NetworkMedia network = null,int neuralPercent=0,bool compact=false,bool nvdec=false,Preferences tuning=null)
        {
            Directory.CreateDirectory(Files.Cache);
            Directory.CreateDirectory(Files.Config);
            if (!File.Exists(Exe)) throw new FileNotFoundException("播放器内核不存在，请在设置中修复");
            remote=network!=null;
            if (remote)
            {
                if(network.Closed || !NetworkMedia.Loopback(network.Video))throw new IOException("网络播放会话不可用");
            }
            else if (!Path.IsPathRooted(file) || !File.Exists(file)) throw new FileNotFoundException("找不到本地影片");
            bool external = Engine == Engine.Neural;
            if(external && neuralPercent>0)Reconstruction=new NeuralRun(neuralPercent,tuning);
            Detached = !Probe && host == IntPtr.Zero;
            var args = new List<string> {
                "--no-config", "--player-operation-mode=cplayer", "--config-dir=" + Files.Config, "--load-scripts=no", "--no-ytdl",
                "--no-input-default-bindings", "--input-builtin-drag-and-drop=no", "--no-input-terminal",
                "--no-resume-playback", "--no-save-position-on-quit", "--no-terminal", "--pause=yes",
                "--input-ipc-server=\\\\.\\pipe\\" + endpoint, "--keep-open=yes", "--idle=no",
                "--volume-max=100", "--hwdec=" + Decoder(Engine,Api,nvdec),
                "--gpu-shader-cache=yes", "--gpu-shader-cache-dir=" + Path.Combine(Files.Cache,"gpu"),
                "--video-sync=audio", "--framedrop=vo", "--scale=ewa_lanczossharp", "--cscale=ewa_lanczos",
                "--dscale=mitchell", "--linear-downscaling=no", "--scale-antiring="+(external ? "0.35" : "0.6"), "--cscale-antiring=0.6",
                "--dscale-antiring=0.6", "--correct-downscaling=yes", "--sigmoid-upscaling=yes",
                "--dither-depth=auto","--hdr-compute-peak=yes","--target-colorspace-hint=auto",
                "--deband=no","--deband-iterations=1","--deband-threshold=24","--deband-range=12","--deband-grain=0",
                "--hr-seek-framedrop=no","--image-subs-hdr-peak=video","--slang=sc,chs,zh-cn,zh-hans,tc,cht,zh-hant,zh-hk,zh-mo,zh-tw",
                "--screenshot-format=png", "--screenshot-png-compression=1", "--screenshot-high-bit-depth=no",
                "--start=" + Json.Format(Math.Max(0, position)), "--speed=" + Json.Format(speed),
                "--volume=" + Json.Format(volume), "--mute=" + (mute ? "yes" : "no"),
                "--sub-auto=fuzzy", "--audio-file-auto=no", "--osd-level=1", "--osd-bar=no",
                "--osd-font=Microsoft YaHei UI", "--osd-font-size=28",
                // Softer navy outline for OSD text; also the menu background colour.
                "--osd-outline-color=#0B1420", "--osd-selected-color=#80EDCE",
                "--vo=" + (Api == "basic" ? "direct3d" : "gpu-next")
            };
            if (Api != "basic" && Api != "auto") args.Add("--gpu-api=" + Api);
            if (Api == "vulkan") args.Add(compact?"--vulkan-swap-mode=fifo":"--vulkan-swap-mode=mailbox");
            if(compact)
            {
                args.Add("--hwdec-extra-frames=2");
                args.Add("--swapchain-depth=1");
            }
            if (Probe)
            {
                args.AddRange(new[] { "--no-audio", "--no-sub", "--no-osc", "--no-border", "--focus-on=never", "--show-in-taskbar=no" });
                if (host == IntPtr.Zero) args.Add("--geometry=240x135+0+0");
            }
            else
            {
                args.Add("--script=" + Path.Combine(Files.Assets, "observe.lua"));
                args.Add("--script=" + Path.Combine(Files.Assets, "daily.lua"));
                if (!remote && Engine==Engine.Aurora) args.Add("--script=" + Path.Combine(Files.Assets, "preview.lua"));
                // The VO renders its own controls. In --wid mode the shell owns the
                // window and enables the OSC only while its normal toolbar is hidden.
                args.Add("--osc=yes");
                args.Add("--script-opts=" + OscOptions(Detached));
                if (!Detached) args.Add("--no-window-dragging");
                if (Detached) args.Add(external && neuralPercent>0 ? "--geometry=1920x1080" : "--geometry=1060x600");
            }
            if (host != IntPtr.Zero) args.Add("--wid=" + host.ToInt64());
            if (extras != null) args.AddRange(extras);
            if (remote)
            {
                const string protocols="http,tcp";
                const string formats="mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,mpegts,hls,flv,avi,aac,mp3,ogg,flac,wav,ac3,eac3,mpeg,asf,h264,hevc";
                args.AddRange(new[]{"--idle=yes","--autoload-files=no","--load-unsafe-playlists=no","--ordered-chapters=no",
                    "--cache-on-disk=no","--network-timeout=15","--demuxer=lavf","--sub-auto=no",
                    "--title=Aurora Player","--force-media-title=网络视频","--msg-level=all=no",
                    "--demuxer-lavf-o=protocol_whitelist=%"+protocols.Length+"%"+protocols+",format_whitelist=%"+formats.Length+"%"+formats});
            }
            else {args.Add("--");args.Add(file);}
            var info = Run.Info(Exe, args, external ? Path.GetDirectoryName(Exe) : Files.Config);
            if (remote)
            {
                // mpv only ever contacts our own loopback listener, never send it to an HTTP proxy.
                foreach(var key in new[]{"http_proxy","https_proxy","all_proxy"})
                    info.EnvironmentVariables.Remove(key);
                info.EnvironmentVariables["NO_PROXY"]="127.0.0.1,localhost";
            }
            info.EnvironmentVariables["AURORA_STATS"] = Stats;
            if(!Probe && !remote && Engine==Engine.Aurora)info.EnvironmentVariables["AURORA_PREVIEW_EXE"]=Exe;
            info.EnvironmentVariables["AURORA_NATIVE"] = Detached ? "1" : "0";
            info.EnvironmentVariables["AURORA_NEURAL"] = external ? "1" : "0";
            info.EnvironmentVariables["AURORA_REMOTE"] = remote ? "1" : "0";
            if (!Probe && Api == "vulkan" && Engine == Engine.Aurora && PrivateImport.VfgReady)
            {
                info.EnvironmentVariables["AURORA_VFG"] = PrivateImport.Vfg;
                info.EnvironmentVariables["PATH"] = PrivateImport.Vfg + ";" +
                    Path.Combine(PrivateImport.Vfg, @"Lib\site-packages\vapoursynth") + ";" + info.EnvironmentVariables["PATH"];
                info.EnvironmentVariables["AURORA_VFG_COUNTER"] = PrivateImport.CommunityBridge ? "luma" : "flag";
                info.EnvironmentVariables["PYTHONDONTWRITEBYTECODE"] = "1";
            }
            process = Process.Start(info);
            Id = process.Id;
            Children[Id] = this;
            pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
            var watch = Stopwatch.StartNew();
            await Task.Run(() => {
                while (Alive && watch.Elapsed.TotalSeconds < 10)
                {
                    try { pipe.Connect(250); break; }
                    catch (TimeoutException) { if (!Alive) break; }
                }
            });
            if (!Alive || !pipe.IsConnected) throw new IOException("内核未能启动或不支持当前输出模式");
            int server;
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out server) || server!=Id)
                throw new IOException("内核管道身份不匹配");
            reader = new StreamReader(pipe, Files.Utf8, false, 16384, true);
            writer = new StreamWriter(pipe, Files.Utf8, 8192, true) { NewLine = "\n" };
            var id = await Get("pid");
            if (Convert.ToInt32(id) != Id) throw new IOException("内核会话校验失败");
            if (remote) await Command("loadfile",network.Video,"replace");
        }

        sealed class JavaSerializer
        {
            readonly System.Web.Script.Serialization.JavaScriptSerializer instance = Json.New();
            public string Encode(object value) { return instance.Serialize(value); }
            public Map Decode(string line) { return instance.Deserialize<Map>(line); }
        }

        async Task<Map[]> Batch(object[][] commands, int timeout = 18000)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Alive) throw new IOException("播放会话已结束");
                var pending = Exchange(commands);
                using (var cancel = new CancellationTokenSource())
                {
                    if (await Task.WhenAny(pending, Task.Delay(timeout, cancel.Token)).ConfigureAwait(false) != pending)
                    {
                        Abort();
                        try { await pending.ConfigureAwait(false); } catch (IOException) { } catch (ObjectDisposedException) { }
                        throw new TimeoutException("内核响应超时，已停止本次播放");
                    }
                    cancel.Cancel();
                    return await pending.ConfigureAwait(false);
                }
            }
            finally { gate.Release(); }
        }

        // Only the fixed, public property names are cached. Never cache media or command arguments.
        internal static readonly object[][] SampleCommands=PlaybackSample.Keys.Select(k=>new object[]{"get_property",k}).ToArray();
        static readonly string[] SamplePrefixes=SampleCommands.Select(cmd=>
            "{\"command\":"+Json.Encode(cmd)+",\"request_id\":").ToArray();
        internal static string SampleRequest(ref long sequence)
        {
            var text=new StringBuilder(4096);
            foreach(var prefix in SamplePrefixes)
                text.Append(prefix).Append(++sequence).Append("}\n");
            return text.ToString();
        }

        async Task<Map[]> Exchange(object[][] commands)
        {
            long first = count + 1;
            string wire;
            if(ReferenceEquals(commands,SampleCommands))wire=SampleRequest(ref count);
            else
            {
                var text = new StringBuilder();
                foreach (var cmd in commands)
                    text.Append(codec.Encode(new {command = cmd, request_id = ++count})).Append('\n');
                wire=text.ToString();
            }
            await writer.WriteAsync(wire).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
            var answers = new Map[commands.Length];
            int pending = answers.Length;
            while (pending > 0)
            {
                string line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line == null) throw new EndOfStreamException("内核断开了播放会话");
                Map msg = codec.Decode(line);
                if(remote && msg.Str("event")=="end-file" && msg.Str("reason")=="error")loadFailed=true;
                long index = (long)msg.Num("request_id", -1) - first;
                if (index < 0 || index >= answers.Length || answers[index] != null) continue;
                answers[index] = msg;
                pending--;
            }
            return answers;
        }

        public async Task<object> Command(params object[] cmd)
        {
            var a = (await Batch(new[] { cmd }, 75000).ConfigureAwait(false))[0];
            if (a.Str("error") != "success") throw new IOException(cmd[0] + " 失败 · " + a.Str("error"));
            return a.Value("data");
        }
        public Task<object> Set(string property, object value) { return Command("set_property", property, value); }
        internal static string OscOptions(bool detached)
        {
            return String.Join(",",new[] {
                "osc-visibility="+(detached?"auto":"never"), "osc-layout=bottombar",
                "osc-max_thumb_size=360",
                "osc-windowcontrols=no", "osc-vidscale=yes", "osc-timetotal=yes",
                "osc-deadzonesize=0.91", "osc-hidetimeout=1650", "osc-fadeduration=120",
                "osc-seekbarkeyframes=no", "osc-seekbarstyle=knob", "osc-seekbarhandlesize=0.85",
                "osc-background_color=#111214", "osc-boxalpha=64", "osc-timecode_color="+Palette.OscAccent,
                "osc-icon_style=fluent", "osc-title_color=#EEEFF2", "osc-buttons_color=#EEEFF2",
                "osc-small_buttonsL_color=#C4C7CE", "osc-small_buttonsR_color=#C4C7CE",
                "osc-time_pos_color=#FFFFFF", "osc-time_pos_outline_color=#111214",
                "osc-held_element_color="+Palette.OscAccent, "osc-chapter_fmt=章节 · %s",
                "osc-dynamic_margins=yes", "osc-sub_margins=yes", "osc-boxvideo=no",
                "osc-fullscreen_mbtn_left_command=script-message aurora-full",
                "osc-fullscreen_mbtn_right_command=script-message aurora-full",
                "osc-play_pause_mbtn_left_command=script-message aurora-play",
                "osc-menu_mbtn_left_command=script-message aurora-menu",
                "osc-title_mbtn_left_command=script-message aurora-status-toggle",
                "osc-title_mbtn_mid_command=script-message aurora-status-toggle",
                "osc-title_mbtn_right_command=script-message aurora-menu",
                "osc-chapter_prev_mbtn_right_command=script-message aurora-prev",
                "osc-chapter_next_mbtn_right_command=script-message aurora-next",
                "osc-audio_track_mbtn_right_command=script-message aurora-audio",
                "osc-sub_track_mbtn_right_command=script-message aurora-sub",
                "osc-volume_mbtn_right_command=script-message aurora-volume",
                // Selection menus (playlist, tracks, chapters) drawn by mpv's console.
                "console-focused_back_color="+Palette.OscAccent,
                "console-focused_color="+(Palette.Luminance(Palette.Hex(Palette.OscAccent))>.5?"#111318":"#FFFFFF"),
                "console-match_color="+Palette.OscAccent, "console-background_alpha=48",
                "console-corner_radius=12", "console-padding=14",
                "console-menu_outline_size=1", "console-menu_outline_color=#2C2E34"
            });
        }
        internal async Task Pointer(int x,int y,string command,string key)
        {
            var move = new object[] {"mouse",x,y};
            var requests = command == null ? new[] {move} : new[] {move,new object[] {command,key}};
            foreach (var reply in await Batch(requests).ConfigureAwait(false))
                if (reply.Str("error")!="success") throw new IOException("鼠标输入失败 · "+reply.Str("error"));
        }
        public async Task<object> Get(string key)
        {
            var result = await Read(key).ConfigureAwait(false);
            return result.Value(key);
        }
        public async Task<Map> Read(params string[] keys)
        {
            var result = new Map(keys.Length);
            var requests=ReferenceEquals(keys,PlaybackSample.Keys)?SampleCommands:keys.Select(k => new object[] { "get_property", k }).ToArray();
            var a = await Batch(requests, 75000).ConfigureAwait(false);
            for (int i = 0; i < keys.Length; i++) result[keys[i]] = a[i].Value("data");
            return result;
        }
        public async Task<Map> Picture(double pos, int seconds = 14)
        {
            var watch = Stopwatch.StartNew();
            bool sought = false;
            string last="";
            do
            {
                var data = await Read("time-pos","video-dec-params","video-out-params","vo-configured","seeking","pause",
                                      "duration","current-vo","current-gpu-context","speed","path","seekable","eof-reached");
                if(remote && loadFailed) throw new IOException("网络媒体打开失败");
                last=String.Format("{0} VO={1} width={2} pos={3}/{4} seek={5}",Api,data.Yes("vo-configured"),data.Obj("video-out-params").Int("w"),data.Str("time-pos"),pos,data.Yes("seeking"));
                if (data.Yes("vo-configured") && data.Obj("video-out-params").Int("w") > 0 &&
                    data.Value("time-pos") != null && !data.Yes("seeking"))
                {
                    if (Math.Abs(data.Num("time-pos") - pos) <= .45 || !data.Yes("seekable") || (remote && pos==0)) return data;
                    if (!sought) { await Command("seek", pos, "absolute+exact"); sought = true; }
                }
                await Task.Delay(70);
            } while (Alive && watch.Elapsed.TotalSeconds < seconds);
            throw new IOException("未取得目标画面 · "+last);
        }

        public static void StopAll()
        {
            foreach (var child in Children.Values) child.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try
            {
                if (process != null && !process.HasExited)
                {
                    try
                    {
                        using (var stop = new NamedPipeClientStream(".", endpoint, PipeDirection.Out))
                        {
                            stop.Connect(300);
                            var quit = Files.Utf8.GetBytes("{\"command\":[\"quit\"]}\n");
                            stop.Write(quit, 0, quit.Length);
                        }
                    }
                    catch (IOException) { /* the process may already be shutting down */ }
                    catch (TimeoutException) { /* wait once below before stopping this child */ }
                    if (!process.WaitForExit(2200)) KillOwned();
                }
            }
            finally { Release(); }
        }
        void Abort()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try { KillOwned(); } finally { Release(); }
        }
        void KillOwned()
        {
            try { if (process != null && !process.HasExited) { process.Kill(); process.WaitForExit(1500); } }
            catch (InvalidOperationException) { /* already exited */ }
        }
        void Release()
        {
            Mpv item;
            Children.TryRemove(Id, out item);
            if(Reconstruction!=null){Reconstruction.Dispose();Reconstruction=null;}
            if (pipe != null) pipe.Dispose();
            if (process != null) process.Dispose();
            try { foreach (var file in new[]{Stats,Stats+".next",Stats+".bgra"}) if(File.Exists(file))File.Delete(file); }
            catch (IOException e) { Trace.TraceWarning(e.Message); }
        }
    }
}
