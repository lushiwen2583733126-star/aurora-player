// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Aurora
{
    using Map = Dictionary<string, object>;

    sealed class StreamPlan
    {
        [ScriptIgnore] public CatStream[] Choices { get; private set; }
        [ScriptIgnore] public CatStream Best { get { return Choices[0]; } }
        public string Notice { get; private set; }
        public bool Resolved { get; private set; }

        internal StreamPlan(CatStream capture, string notice, IEnumerable<CatStream> candidates = null)
        {
            var items = (candidates ?? Enumerable.Empty<CatStream>()).Take(64).ToList();
            Resolved = items.Count != 0;
            // Preserve the exact original URL and request headers as a final fallback.
            items.Add(capture);
            Choices = items.ToArray();
            Notice = notice;
        }
    }

    // Explicit, optional public-page lookup only. Direct playback requires no extractor.
    static class StreamResolver
    {
        const string Failed = "未解析到可播放的视频，保留原直链";
        const string NoAudio = "缺少匹配音轨，保留原直链，可再附加音频";
        const string Different = "页面与抓取内容不匹配，保留原直链";
        const int MaxOutput = 8 * 1024 * 1024;
        const int TimeoutMs = 16000;
        const string Options = "--ignore-config --no-config-locations --no-plugin-dirs --no-cache-dir " +
            "--no-js-runtimes --no-remote-components --no-exec --no-cookies --no-cookies-from-browser " +
            "--no-playlist --flat-playlist --playlist-end 1 --no-mark-watched --no-check-formats " +
            "--no-warnings --quiet --socket-timeout 4 --retries 0 --extractor-retries 0 --simulate --encoding utf-8";

        public static bool Available(string exe)
        {
            if (String.IsNullOrWhiteSpace(exe) || !Regex.IsMatch(exe, @"^[A-Za-z]:[\\/]")) return false;
            try
            {
                return String.Equals(Path.GetFileName(exe), "yt-dlp.exe", StringComparison.OrdinalIgnoreCase) &&
                       new DriveInfo(exe.Substring(0,1)).DriveType != DriveType.Network && File.Exists(exe);
            }
            catch (ArgumentException) { return false; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        public static async Task<bool> CheckAsync(string trustedExe)
        {
            if (!Available(trustedExe)) return false;
            try
            {
                string version = await Invoke(trustedExe, null, CancellationToken.None).ConfigureAwait(false);
                return version != null && Regex.IsMatch(version.Trim(), @"^20[0-9]{2}\.[0-9]+\.[0-9]+(?:[.a-z0-9_-]+)?$");
            }
            catch (TimeoutException) { return false; }
        }

        public static async Task<StreamPlan> ResolveAsync(CatStream input, string trustedExe,
                                                          CancellationToken cancel = default(CancellationToken))
        {
            if (input == null) throw new ArgumentNullException("input");
            if (cancel.IsCancellationRequested) return new StreamPlan(input, "已取消网页选流");
            string page = PageFor(input);
            if (page == "") return new StreamPlan(input, "使用原直链");
            if (!Available(trustedExe)) return new StreamPlan(input, "未找到本机 yt-dlp，保留原直链");
            try
            {
                if (!await PublicDestination(page, cancel).ConfigureAwait(false))
                    return new StreamPlan(input, cancel.IsCancellationRequested ? "已取消网页选流" : "页面地址不可用，保留原直链");
                string json = await Invoke(trustedExe, page, cancel).ConfigureAwait(false);
                if (cancel.IsCancellationRequested) return new StreamPlan(input, "已取消网页选流");
                if (String.IsNullOrWhiteSpace(json))
                    return new StreamPlan(input, "网页解析失败或 yt-dlp 版本不兼容，保留原直链");
                var result = await Task.Run(() => Rank(input, json)).ConfigureAwait(false);
                return cancel.IsCancellationRequested ? new StreamPlan(input, "已取消网页选流") : result;
            }
            catch (TimeoutException) { return new StreamPlan(input, "网页选流超时，保留原直链"); }
        }

        // This preflight screens the initial page only. A user-supplied external extractor
        // performs its own later lookups and redirects, separately from the media relay.
        static async Task<bool> PublicDestination(string page, CancellationToken cancel)
        {
            var lookup = Task.Run(() => {
                try { return StreamRelay.ResolvePublic(new Uri(page)).Length > 0; }
                catch (Win32Exception) { return false; }
                catch (ArgumentException) { return false; }
                catch (InvalidOperationException) { return false; }
                catch (IOException) { return false; }
            });
            using (var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                if (await Task.WhenAny(lookup, Task.Delay(3000, timer.Token)).ConfigureAwait(false) != lookup)
                    return false;
                timer.Cancel();
                return !cancel.IsCancellationRequested && await lookup.ConfigureAwait(false);
            }
        }

        static bool Domain(Uri uri, string name)
        {
            return uri.Host.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                   uri.Host.EndsWith("." + name, StringComparison.OrdinalIgnoreCase);
        }

        // This is a syntactic restriction on public-page extraction, not a DNS or redirect sandbox.
        // The player transport independently checks the selected media addresses.
        static Uri Public(string url)
        {
            Uri uri;
            if (!CatStream.Http(url, out uri) || uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns ||
                uri.IdnHost.Length > 253 || !Regex.IsMatch(uri.IdnHost.ToLowerInvariant(), @"^[a-z0-9.-]*\.[a-z][a-z0-9-]*$") ||
                !uri.IsDefaultPort && !new[] {8080, 8082, 4483}.Contains(uri.Port) ||
                new[] {"localhost","local","lan","internal","home","localdomain","arpa","onion"}.Any(x => Domain(uri,x)))
                return null;
            return uri;
        }

        static bool Bili(Uri uri)
        {
            return Domain(uri,"bilibili.com") || uri.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase);
        }

        static string Param(Uri uri, string name)
        {
            string found = null;
            foreach (string part in uri.Query.TrimStart('?').Split('&'))
            {
                int n = part.IndexOf('=');
                if (n < 0 || Uri.UnescapeDataString(part.Substring(0,n)) != name) continue;
                if (found != null) return "";
                found = Uri.UnescapeDataString(part.Substring(n + 1).Replace('+',' '));
            }
            return found ?? "";
        }

        static string IwaraFile(Uri uri)
        {
            if (!Domain(uri,"iwara.tv") || uri.Scheme != "https" || uri.Port != 443 ||
                !new[] {"/view","/download"}.Contains(uri.AbsolutePath.TrimEnd('/'))) return "";
            string path = Param(uri,"path"), name = Param(uri,"filename");
            return path.Length > 0 && name.Length > 0 ? path + "\n" + name : "";
        }

        static string IwaraPage(Uri uri)
        {
            if (!new[] {"iwara.tv","www.iwara.tv","ecchi.iwara.tv"}.Contains(uri.Host.ToLowerInvariant())) return "";
            var m = Regex.Match(uri.AbsolutePath, @"^/videos?/([A-Za-z0-9]+)(?:/|$)");
            return m.Success ? "https://www.iwara.tv/video/" + m.Groups[1].Value : "";
        }

        // Never send the captured Cookie, a signed media URL or arbitrary page query to yt-dlp.
        internal static string PageFor(CatStream input)
        {
            Uri raw = Public(input.Url);
            if (raw == null || input.IsAudio || input.AudioStream != null) return "";
            string iw = IwaraFile(raw);
            if (iw != "" && Regex.IsMatch(Param(raw,"filename").ToLowerInvariant(), @"(?:^|[^a-z])source(?:[^a-z]|$)"))
                return "";
            string own = IwaraPage(raw);
            if (own != "") return own;
            if (Regex.IsMatch(raw.AbsolutePath.ToLowerInvariant(), @"\.(?:m3u8?|mpd)$")) return "";
            foreach (string link in new[] {input.WebUrl, input.Referrer, input.Url})
            {
                Uri page = Public(link);
                if (page == null || page.Scheme != "https" || page.Port != 443 || page.AbsolutePath.Trim('/') == "") continue;
                if (iw != "")
                {
                    string canonical = IwaraPage(page);
                    if (canonical != "") return canonical;
                    continue;
                }
                if (Bili(page))
                {
                    if (page.Host != "b23.tv" &&
                        !Regex.IsMatch(page.AbsolutePath, @"^/(?:video/|bangumi/play/|festival/|list/|medialist/)")) continue;
                    string part = Param(page, "p");
                    return page.GetLeftPart(UriPartial.Path) +
                           (Regex.IsMatch(part, @"^[1-9][0-9]{0,5}$") ? "?p=" + part : "");
                }
                if (Domain(page, "iwara.tv") ||
                    Regex.IsMatch(page.AbsolutePath.ToLowerInvariant(), @"\.(?:mp4|m4v|webm|mkv|m4s|flv|ts|mov|m3u8?|mpd|m4a|mp3|aac)$"))
                    continue;
                // Generic page IDs depend on the site. Only keep the public YouTube video ID.
                if (Domain(page,"youtube.com") && page.AbsolutePath == "/watch")
                {
                    string video = Param(page,"v");
                    if (Regex.IsMatch(video, @"^[A-Za-z0-9_-]{11}$")) return page.GetLeftPart(UriPartial.Path) + "?v=" + video;
                    continue;
                }
                if (link == input.Url && page.Query != "") continue;
                return page.GetLeftPart(UriPartial.Path);
            }
            return "";
        }

        static string Stem(Uri uri)
        {
            string file = uri.Segments.LastOrDefault() ?? "";
            var m = Regex.Match(file, @"^([0-9]+)[_-]");
            return m.Success ? m.Groups[1].Value : Regex.Replace(file, @"-[0-9]+\.m4s$", "");
        }

        // An automatic lookup is limited to a clicked Bilibili DASH video.
        // The explicit page selector remains available for other public media.
        internal static bool AutoAudioEligible(CatStream capture)
        {
            if (capture == null || capture.IsAudio || capture.AudioStream != null) return false;
            Uri raw = Public(capture.Url), page = Public(PageFor(capture));
            return raw != null && page != null && Bili(page) &&
                   raw.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) &&
                   Regex.IsMatch(raw.Segments.LastOrDefault() ?? "", @"^[0-9]+[-_]");
        }

        // Never substitute the original video. Rank has already matched its DASH
        // content stem; enforce the stem again before accepting only its audio.
        internal static CatStream AutoAudioTrack(CatStream capture, StreamPlan plan)
        {
            if (!AutoAudioEligible(capture) || plan == null || !plan.Resolved) return null;
            string stem = Stem(new Uri(capture.Url));
            return plan.Choices.Where(c => c.AudioStream != null &&
                Stem(new Uri(c.Url)) == stem && Stem(new Uri(c.AudioStream.Url)) == stem)
                .Select(c => c.AudioStream).FirstOrDefault();
        }

        static bool SameFile(Uri a, Uri b)
        {
            return a != null && b != null && a.Scheme == b.Scheme &&
                   a.Port == b.Port && a.Host == b.Host && a.AbsolutePath == b.AbsolutePath;
        }

        sealed class Format
        {
            public Map Data;
            public Uri Uri;
            public string Url, Id;
            public bool Audio { get { return Data.Str("vcodec") == "none"; } }
            public bool Silent { get { return Data.Str("acodec") == "none"; } }
            public bool Lossless { get { return Regex.IsMatch(Data.Str("acodec").ToLowerInvariant(), @"^(?:flac|alac|pcm)"); } }
            public double Abr { get { return Data.Num("abr", Data.Num("tbr")); } }
            public double Vbr { get { return Data.Num("vbr", Data.Num("tbr") - Data.Num("abr")); } }
            public int Height
            {
                get
                {
                    int n = Data.Int("height");
                    if (n == 0 && Domain(Uri,"iwara.tv")) Int32.TryParse(Id, out n);
                    return n > 0 && n < 65536 ? n : 0;
                }
            }

            public static Format Read(Map data)
            {
                string url = data.Str("url");
                Uri uri = Public(url);
                if (uri == null || uri.Scheme != "https" ||
                    !new[] {"","false","0"}.Contains(data.Str("has_drm").ToLowerInvariant()) ||
                    !new[] {"https","m3u8","m3u8_native",""}.Contains(data.Str("protocol")) || data.Seq("fragments").Any() ||
                    new[] {"jpg","jpeg","png","vtt","json","webp","gif","mhtml"}.Contains(data.Str("ext").ToLowerInvariant()) ||
                    Regex.IsMatch(uri.AbsolutePath.ToLowerInvariant(), @"\.(?:jpg|jpeg|png|vtt|json|webp|gif|mhtml|mpd)$"))
                    return null;
                return new Format { Data = data, Uri = uri, Url = url, Id = data.Str("format_id").ToLowerInvariant().Split('-')[0] };
            }

            public CatStream Build(CatStream input, Map root, Uri page, string label)
            {
                Map headers = Data.Obj("http_headers") ?? root.Obj("http_headers");
                Uri source = Public(headers.Str("Referer"));
                if (source == null || source.Scheme != "https") source = page;
                string ua = headers.Str("User-Agent");
                if (ua.Length > 1024 || ua.Any(c => c < ' ' || c > '~')) ua = "";
                return input.Candidate(Url, source.GetLeftPart(UriPartial.Path), ua, label);
            }
        }

        internal static StreamPlan Rank(CatStream capture, string json)
        {
            string page = PageFor(capture);
            if (page.Length == 0 || String.IsNullOrWhiteSpace(json) || json.Length > MaxOutput)
                return new StreamPlan(capture, Failed);
            try
            {
                var codec = new JavaScriptSerializer { MaxJsonLength = MaxOutput, RecursionLimit = 48 };
                Map data = codec.Deserialize<Map>(json);
                if (data == null || !new[] {"","video"}.Contains(data.Str("_type")) ||
                    !new[] {"","0","false"}.Contains(data.Str("has_drm").ToLowerInvariant()))
                    return new StreamPlan(capture, Failed);
                return RankFormats(capture, data, new Uri(page));
            }
            catch (ArgumentException) { return new StreamPlan(capture, Failed); }
            catch (InvalidOperationException) { return new StreamPlan(capture, Failed); }
            catch (FormatException) { return new StreamPlan(capture, Failed); }
            catch (OverflowException) { return new StreamPlan(capture, Failed); }
        }

        static StreamPlan RankFormats(CatStream capture, Map root, Uri page)
        {
            Uri raw = new Uri(capture.Url);
            bool bili = Bili(page);
            bool dash = bili && raw.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase);
            bool iwara = IwaraPage(page) != "";
            string iwFile = IwaraFile(raw);
            var formats = root.Seq("formats").OfType<Map>().Take(1024).Select(Format.Read).Where(f => f != null).ToList();
            if (root.Value("formats") == null)
            {
                var single = Format.Read(root);
                if (single != null) formats.Add(single);
            }
            if (iwara)
            {
                formats = formats.Where(f => IwaraFile(f.Uri) != "" && f.Id != "preview").ToList();
                if (iwFile != "" && !formats.Any(f => IwaraFile(f.Uri) == iwFile))
                    return new StreamPlan(capture, Different);
            }
            if (dash)
            {
                string stem = Stem(raw);
                formats = formats.Where(f => stem != "" && stem == Stem(f.Uri)).ToList();
                if (!formats.Any(f => !f.Audio)) return new StreamPlan(capture, Different);
            }
            else if (!iwara && !SameFile(raw,page) &&
                     !formats.Any(f => SameFile(raw,f.Uri) || SameFile(raw,Public(f.Data.Str("manifest_url")))))
                return new StreamPlan(capture, Different);
            var audio = formats.Where(f => f.Audio && !f.Silent)
                .OrderByDescending(f => f.Data.Num("language_preference")).ThenByDescending(f => f.Lossless)
                .ThenByDescending(f => f.Abr).ThenByDescending(f => f.Data.Num("asr"))
                .ThenByDescending(f => f.Data.Num("audio_channels")).GroupBy(f => f.Url)
                .Select(g => g.First()).Take(8).ToList();
            var videos = formats.Where(f => !f.Audio && (!f.Silent || audio.Count != 0))
                .OrderByDescending(f => iwara && f.Id == "source").ThenByDescending(f => f.Height)
                .ThenByDescending(f => f.Data.Num("width")).ThenByDescending(f => f.Data.Num("fps"))
                .ThenByDescending(f => f.Data.Num("quality")).ThenByDescending(f => f.Vbr)
                .ThenByDescending(f => f.Data.Num("filesize")).ThenByDescending(f => f.Data.Num("abr"))
                .GroupBy(f => f.Url).Select(g => g.First()).Take(64).ToList();
            if (videos.Count == 0)
                return new StreamPlan(capture, formats.Any(f => !f.Audio && f.Silent) ? NoAudio : Failed);
            var choices = new List<CatStream>();
            var tracks = audio.Select(a => a.Build(capture, root, page, "分离音轨")).ToList();
            // An explicitly captured rendition can be absent from an anonymous page lookup.
            if (dash && tracks.Count > 0 && !videos.Any(v => v.Uri.Segments.Last() == raw.Segments.Last()))
                choices.Add(capture.Candidate(capture.Url, capture.Referrer, capture.UserAgent, "B 站已抓取").WithAudio(tracks[0]));
            foreach (var video in videos)
            {
                string label = iwara && video.Id == "source" ? "Iwara 原始文件" :
                    (bili ? "B 站 " : "") + (video.Height > 0 ? video.Height + "p" : "网页选流");
                var choice = video.Build(capture, root, page, label);
                bool prefer = tracks.Count != 0 && (video.Silent || (video.Data.Num("abr") > 0 &&
                    (audio[0].Lossless && !video.Lossless || audio[0].Lossless == video.Lossless && audio[0].Abr > video.Abr)));
                if (prefer)
                {
                    foreach (var track in tracks.Where(t => t.Url != choice.Url))
                    {
                        choices.Add(choice.WithAudio(track));
                        if (choices.Count >= 64) break;
                    }
                }
                if (!video.Silent) choices.Add(choice);
                if (choices.Count >= 64) break;
            }
            return choices.Count == 0 ? new StreamPlan(capture, Failed) :
                   new StreamPlan(capture, "已选 " + choices[0].Quality, choices);
        }

        // The executable is supplied by the user. It never receives media via arguments or
        // environment variables. stdin is one canonical page, stdout is bounded, stderr discarded.
        static async Task<string> Invoke(string exe, string page, CancellationToken cancel)
        {
            try
            {
                var info = new ProcessStartInfo(exe, Options + (page == null ? " --version" : " --dump-single-json --batch-file -")) {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe),
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = new UTF8Encoding(false, true)
                };
                foreach (var key in info.EnvironmentVariables.Keys.Cast<string>().Where(k =>
                    k.StartsWith("CAT_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("SSLKEYLOGFILE", StringComparison.OrdinalIgnoreCase)).ToArray())
                    info.EnvironmentVariables.Remove(key);
                info.EnvironmentVariables["PYTHONUTF8"] = "1";
                info.EnvironmentVariables["PATH"] = Environment.SystemDirectory;
                using (var job = ResolverJob.Create())
                using (var process = new Process { StartInfo = info })
                {
                    if (job == null || cancel.IsCancellationRequested || !process.Start()) return null;
                    if (!ResolverJob.AssignProcessToJobObject(job, process.Handle))
                    {
                        if (!process.HasExited) process.Kill();
                        return null;
                    }
                    var output = Drain(process.StandardOutput, MaxOutput);
                    var errors = Drain(process.StandardError, 0);
                    var input = Feed(process.StandardInput, page);
                    var exit = new TaskCompletionSource<bool>();
                    process.Exited += (o,e) => exit.TrySetResult(true);
                    process.EnableRaisingEvents = true;
                    if (process.HasExited) exit.TrySetResult(true);
                    var complete = Task.WhenAll(exit.Task, input, output, errors);
                    using (var timer = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        if (await Task.WhenAny(complete, Task.Delay(TimeoutMs, timer.Token)).ConfigureAwait(false) != complete)
                        {
                            job.Dispose();
                            // Observe any I/O failure from closing pipes on timeout.
                            await Task.WhenAny(complete, Task.Delay(600)).ConfigureAwait(false);
                            if (complete.IsFaulted) complete.Exception.Handle(ex => ex is IOException || ex is ObjectDisposedException ||
                                ex is ArgumentException || ex is InvalidOperationException);
                            if (cancel.IsCancellationRequested) return null;
                            throw new TimeoutException();
                        }
                        timer.Cancel();
                        await complete.ConfigureAwait(false);
                        return process.ExitCode == 0 && !cancel.IsCancellationRequested ? output.Result : null;
                    }
                }
            }
            catch (Win32Exception) { return null; }
            catch (IOException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (ArgumentException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        static async Task Feed(StreamWriter writer, string page)
        {
            using (writer)
            {
                if (page == null) return;
                byte[] bytes = Encoding.UTF8.GetBytes(page + "\n");
                await writer.BaseStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            }
        }

        static async Task<string> Drain(StreamReader source, int max)
        {
            var data = new StringBuilder();
            var buffer = new char[8192];
            bool overflow = false;
            int count;
            while ((count = await source.ReadAsync(buffer,0,buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (data.Length + count > max) overflow = true;
                if (!overflow) data.Append(buffer,0,count);
            }
            return overflow ? null : data.ToString();
        }

        // A bundled yt-dlp can spawn a worker. Close the job on timeout or cancellation.
        static class ResolverJob
        {
            [StructLayout(LayoutKind.Sequential)]
            struct Limits
            {
                public long ProcessTime, JobTime;
                public uint Flags;
                public UIntPtr Minimum, Maximum;
                public uint ProcessCount;
                public UIntPtr Affinity;
                public uint Priority, Scheduling;
                public ulong Read, Write, Other, ReadBytes, WriteBytes, OtherBytes;
                public UIntPtr ProcessMax, JobMax, PeakProcess, PeakJob;
            }

            [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
            static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
            [DllImport("kernel32.dll")]
            static extern bool SetInformationJobObject(SafeFileHandle handle, int kind, ref Limits limits, int bytes);
            [DllImport("kernel32.dll")]
            public static extern bool AssignProcessToJobObject(SafeFileHandle handle, IntPtr process);

            public static SafeFileHandle Create()
            {
                var handle = CreateJobObject(IntPtr.Zero, null);
                var limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!handle.IsInvalid && SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf(limits))) return handle;
                handle.Dispose();
                return null;
            }
        }
    }
}
