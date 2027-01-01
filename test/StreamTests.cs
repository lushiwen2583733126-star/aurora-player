// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Linq;
using System.Text;
using System.Threading;

namespace Aurora
{
    // Synthetic addresses only. No network access and no extractor required.
    static class StreamTests
    {
        static int checks;
        static void Check(bool result, string name)
        {
            if (!result) throw new InvalidOperationException("StreamTests: " + name);
            checks++;
        }

        static string B64(string text) { return Convert.ToBase64String(Encoding.UTF8.GetBytes(text)); }

        static CatStream Capture(string raw, string web, string cookie = "")
        {
            return CatStream.Parse("mpv://play?u=" + B64(raw) + "&w=" + B64(web) + "&c=" + B64(cookie));
        }

        static StreamPlan Choose(CatStream input, params object[] formats)
        {
            return StreamResolver.Rank(input, Json.Encode(new { formats = formats }));
        }

        public static int Run()
        {
            checks = 0;
            var sample = new PlaybackSample(new System.Collections.Generic.Dictionary<string,object> {
                {"video-dec-params",new System.Collections.Generic.Dictionary<string,object>{{"w",1280},{"h",720},{"gamma","bt.1886"}}},
                {"video-out-params",new System.Collections.Generic.Dictionary<string,object>{{"w",1280},{"h",720}}},
                {"osd-dimensions",new System.Collections.Generic.Dictionary<string,object>{{"w",1920},{"h",1080}}},
                {"container-fps",24.0},{"frame-drop-count",3},{"decoder-frame-drop-count",2},{"avsync",0.014}
            },null);
            string osd=sample.StatusOverlay(null,23.8,null);
            Check(osd.Contains("1280 × 720") && osd.Contains("1920 × 1080") && osd.Contains("23.8 fps") &&
                osd.Contains("无音轨") && osd.Contains("输出 3 / 解码 2") && osd.Contains("检测中"),"fullscreen overlay reports actual metrics");
            var source = new Source{Width=1920,Height=1080,Fps=24,Ready=true,Par=1};
            var prefs = new Preferences{Aim=Aim.Window,Scene=Scene.Anime};
            var dev = new Features{Gpu=true,Vulkan=true};
            var windowed=EnhancementPolicy.Decide(source,new Surface{Width=3840,Height=2160,ViewW=1920,ViewH=1080,Hz=60},prefs,dev,new Limits());
            var fullscreenPlan=EnhancementPolicy.Decide(source,new Surface{Width=3840,Height=2160,ViewW=3840,ViewH=2160,Hz=60},prefs,dev,new Limits());
            Check(windowed.Route==Route.Direct && windowed.RequestedW==1920 && windowed.RequestedH==1080 &&
                fullscreenPlan.Shader && fullscreenPlan.RequestedW==3840 && fullscreenPlan.RequestedH==2160,
                "window and fullscreen distinct fit target");
            prefs.Ceiling=1080;
            var capped=EnhancementPolicy.Decide(source,new Surface{Width=3840,Height=2160,ViewW=3840,ViewH=2160,Hz=60},prefs,dev,new Limits());
            Check(capped.Route==Route.Direct && capped.RequestedH==1080,"manual cap not confused with 4K display");
            string folder=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"AuroraSibling-"+Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(folder);
            var a=System.IO.Path.Combine(folder,"Episode 2.mp4");
            var b=System.IO.Path.Combine(folder,"Episode 10.mp4");
            var ep11=System.IO.Path.Combine(folder,"Episode 11.mp4");
            var note=System.IO.Path.Combine(folder,"Episode 3.txt");
            try
            {
                foreach(var f in new[]{a,b,ep11,note})System.IO.File.WriteAllText(f,"test");
                Check(Files.SiblingVideo(b,-1)==a && Files.SiblingVideo(b,1)==ep11 && Files.SiblingVideo(ep11,1)==null,
                    "same-directory natural playlist without pre-import");
            }
            finally
            {
                foreach(var f in new[]{a,b,ep11,note})System.IO.File.Delete(f);
                System.IO.Directory.Delete(folder);
            }
            string marker = Guid.NewGuid().ToString("N");
            string cookie = "sample=" + marker;
            string url = "https://media.example/film.mp4?tag=a+b&detail=%2B&sample=" + marker;
            string referer = "https://media.example/watch?part=3";
            string page = "https://page.example/watch";
            string audio = "https://media.example/film.m4a";
            string other = "https://sound.example/film.m4a";
            string route = "mpv://play?u=" + B64(url);
            string enriched = route + "&r=" + B64(referer) + "&w=" + B64(page) + "&t=" + B64("画面测试") +
                              "&ua=" + B64("Video Client/1.0") + "&c=" + B64(cookie) + "&a=" + B64(audio);
            CatStream pair = CatStream.Parse(enriched);
            Check(pair.Url == url && pair.Audio == audio && pair.AudioStream.IsAudio, "signed video + audio");
            Check(pair.Referrer == referer && pair.WebUrl == page && pair.Origin == "https://media.example", "headers");
            Check(pair.Title == "画面测试" && pair.UserAgent == "Video Client/1.0", "metadata");
            Check(pair.Cookie == cookie && pair.AudioStream.Cookie == cookie, "same-origin audio");
            Check(pair.SameOrigin("https://MEDIA.example:443/another") && !pair.SameOrigin("http://media.example/") &&
                !pair.SameOrigin("https://media.example:8443/") && !pair.SameOrigin("https://media.example.not.example/"),
                "origin includes scheme and port");
            Check(!pair.WithAudio(other).AudioStream.Cookie.Any() && !pair.WithAudio(other).AudioStream.Referrer.Contains("?"),
                "no cross-origin credentials");
            Check(pair.WithAudio(Capture(other,page,"audio=one")).AudioStream.Cookie == "audio=one", "separate audio identity");
            Check(pair.WithAudio("").Audio == "" && pair.AudioStream != null, "immutable handoff");
            Check(!pair.ToString().Contains(marker) && Json.Encode(pair) == "{}", "redacted serialization");
            Check(CatStream.Parse(url + "#media").Url == url && CatStream.Parse("mpv://" + url).Url == url, "direct");
            Check(CatStream.Parse("mpv:" + Uri.EscapeDataString(url)).Url == url, "wrapped escaped URI");
            Check(CatStream.Parse("mpv://https//media.example/a").Url == "https://media.example/a", "legacy scheme");
            Check(CatStream.Parse("mpv://play?url=" + Uri.EscapeDataString(url)).Url == url, "escaped query");
            Check(CatStream.Parse("mpv:play/" + B64(url).TrimEnd('=')).Url == url, "path unpadded");
            Check(CatStream.Parse("mpv://play/?url=" + Uri.EscapeDataString(B64(url))).Url == url, "escaped base64");
            string plus = B64("https://media.example/测试?x=+++///>>>");
            Check(CatStream.Parse("mpv://play?u=" + plus.Replace('+','-').Replace('/','_').TrimEnd('=')).Url ==
                  CatStream.Parse("mpv://play?u=" + plus).Url, "URL-safe base64");
            Check(CatStream.Parse("mpv://dlss5?u=" + B64(url)).EngineHint == "dlss5" &&
                  CatStream.Parse(route + "&player=" + B64("mpv-dlss5")).EngineHint == "dlss5" &&
                  CatStream.Parse(route + "&e=1").EngineHint == "lite", "engine hints");
            Check(CatStream.Parse("http://127.0.0.1:23456/video.mp4").Url != "", "loopback parsed, transport decides");
            foreach(Scene scene in Enum.GetValues(typeof(Scene)))
            {
                var options=new Preferences {Scene=scene};
                var video=CatStream.Parse("https://media.example/test.mp4");
                Check(Shell.CaptureUsesChooser(video,options,true)==(scene==Scene.Film),"capture chooser only for explicit film scene");
                Check(!Shell.CaptureUsesChooser(video,options,false),"missing private component must not prompt");
                Check(Shell.CaptureDefaultHint(video)=="auto","capture follows current default, not old independent process");
            }
            var filmOptions=new Preferences {Scene=Scene.Film};
            var lite=CatStream.Parse(route+"&e=1");
            var forced=CatStream.Parse("mpv://dlss5?u="+B64(url));
            Check(!Shell.CaptureUsesChooser(lite,filmOptions,true) && Shell.CaptureDefaultHint(lite)=="lite","explicit lite bypasses chooser");
            Check(!Shell.CaptureUsesChooser(CatStream.Parse(audio),filmOptions,true),"audio still attaches without chooser");
            Check(Shell.CaptureDefaultHint(forced)=="dlss5","explicit neural hint preserved");
            foreach (string suffix in new[] {"/123-1-30280.m4s?x=1","/movie.M4A","/x.opus","/get?mime=audio%2Fmp4",
                                             "/get?mime%3daudio%2Fmp4","/music.weba","/0-30251.m4s"})
                Check(CatStream.Parse("https://media.example" + suffix).IsAudio, "audio detection");
            foreach (string suffix in new[] {"/123-1-30080.m4s","/file.mp4?redirect=foo%3Fmime%3Daudio","/a?name=b.mp3"})
                Check(!CatStream.Parse("https://media.example" + suffix).IsAudio, "video detection");
            foreach (string bad in new[] {null,"","file:///C:/movie.mp4","mpv://play?u=","mpv://play?u=/w==",
                "mpv://shell?url=" + B64(url), "mpv://play?u=abc%", "mpv://play?u=" + B64("file:///movie.mp4"),
                "https://u:p@media.example/a", "https://@media.example/a", "https://media.example\\evil/a",
                "https://media.example/a%0d%0aX-Foo:1", "https://media.example/a\r\nb",
                route + "&url=" + B64(url), route + "&engine=invalid", route + "&w=" + B64("file:///private"),
                route + "&a=" + B64("pipe://local"), route + "&a=" + B64(url),
                route + "&ua=" + B64("UA\r\nInjected: 1"), route + "&c=" + B64("v=abc\nTest:1"),
                route + "&c=" + B64(new string('a',8193)), route + "&t=" + B64(new string('a',1025)),
                route + "&r=" + B64("https://a.example/\u2028h"), "https://media.example/" + new string('x',16385) })
            {
                CatStream result;
                Check(!CatStream.TryParse(bad,out result) && result == null, "invalid input rejected");
            }
            try { CatStream.Parse(route + "&ua=" + B64(marker + "\r")); Check(false,"exception expected"); }
            catch (FormatException ex) { Check(!ex.ToString().Contains(marker), "error redaction"); }

            string biliPage = "https://www.bilibili.com/video/BVtest?p=3&sample=" + marker;
            string raw = "https://cdn.example/123-1-30032.m4s";
            var bili = Capture(raw,biliPage,cookie);
            Check(StreamResolver.PageFor(bili) == "https://www.bilibili.com/video/BVtest?p=3", "public page and part");
            Check(StreamResolver.PageFor(pair) == "" && StreamResolver.PageFor(CatStream.Parse(url)) == "" &&
                  StreamResolver.PageFor(CatStream.Parse("https://media.example/master.m3u8")) == "", "direct paths stay local");
            Check(StreamResolver.PageFor(CatStream.Parse("http://127.0.0.1:23456/watch")) == "" &&
                  StreamResolver.PageFor(CatStream.Parse("https://foo.internal/watch")) == "", "no internal lookup");
            Check(StreamResolver.PageFor(Capture(url,"https://www.youtube.com/watch?v=abc345ABCDE&sample=" + marker)) ==
                  "https://www.youtube.com/watch?v=abc345ABCDE", "public video id only");
            var low = new {url=raw, height=480, acodec="none", vcodec="avc1"};
            var high = new {url="https://better.example/123-1-30080.m4s", height=1080, acodec="none", vcodec="avc1",
                http_headers=new {Referer=page+"?sample="+marker, Cookie=cookie}};
            var track = new {url="https://sound.example/123-1-30280.m4s",abr=192,vcodec="none",acodec="aac"};
            var lossless = new {url="https://sound.example/123-1-30251.m4s",abr=800,vcodec="none",acodec="flac"};
            var wrong = new {url="https://sound.example/456-1-30251.m4s",abr=999,vcodec="none",acodec="flac"};
            var alien = new {url="https://cdn.example/456-1-30080.m4s",height=4320,acodec="none"};
            var ranked = Choose(bili,low,high,track,wrong,lossless,alien);
            Check(ranked.Resolved && ranked.Best.Url == high.url && ranked.Best.Audio == lossless.url, "DASH preferred pair");
            Check(ranked.Choices[1].Audio == track.url && ranked.Choices.Last() == bili, "DASH audio and original fallback");
            Check(ranked.Best.Cookie == "" && ranked.Best.AudioStream.Cookie == "" && ranked.Best.Referrer == page &&
                  ranked.Choices.First(c => c.Url == raw).Cookie == cookie, "per-origin candidate credentials");
            Check(ranked.Choices.All(c => c.Audio != wrong.url && c.Url != alien.url), "reject wrong Bilibili content");
            Check(!Json.Encode(ranked).Contains(marker), "selection redaction");
            Check(!Choose(bili,alien,wrong).Resolved && !Choose(bili,low,wrong).Resolved, "reject missing matching audio");
            Check(Choose(bili,high,track).Best.Url == raw && Choose(bili,high,track).Best.Audio == track.url,
                  "preserve captured rendition");
            Check(!Choose(bili,low).Resolved, "silent DASH without audio");
            Check(StreamResolver.AutoAudioEligible(bili) && !StreamResolver.AutoAudioEligible(pair) &&
                  !StreamResolver.AutoAudioEligible(CatStream.Parse(audio)) &&
                  !StreamResolver.AutoAudioEligible(Capture(raw,"https://page.example/watch")), "auto audio only eligible DASH");
            Check(StreamResolver.AutoAudioTrack(bili,ranked).Url == lossless.url && bili.Url == raw,
                  "auto audio uses matching audio without changing captured video");
            Check(StreamResolver.AutoAudioTrack(bili,Choose(bili,alien,wrong)) == null &&
                  StreamResolver.AutoAudioTrack(bili,Choose(bili,low)) == null,
                  "auto audio rejects mismatch and missing audio");
            var noTool = StreamResolver.ResolveAsync(bili, "").GetAwaiter().GetResult();
            Check(!noTool.Resolved && noTool.Best == bili && !StreamResolver.CheckAsync("").GetAwaiter().GetResult(), "optional tool");
            Check(!StreamResolver.Available("yt-dlp.exe") && !StreamResolver.Available(@"\\host\share\yt-dlp.exe"),
                  "no PATH or UNC dependency");
            Check(!StreamResolver.ResolveAsync(bili, "", new CancellationToken(true)).GetAwaiter().GetResult().Resolved,
                  "cancel before extraction");

            string iwPage = "https://www.iwara.tv/video/Test123";
            string iwUrl = "https://media.iwara.tv/view?path=sample&filename=480p.mp4";
            var iw = Capture(iwUrl,iwPage);
            var iw480 = new {url=iwUrl, format_id="480", height=480};
            var iwSource = new {url="https://media.iwara.tv/view?path=sample&filename=source.mp4", format_id="source"};
            var iwBad = new {url="https://media.iwara.tv/view?path=sample&filename=preview.mp4",format_id="preview",height=2160};
            Check(Choose(iw,iw480,iwSource,iwBad).Best.Url == iwSource.url && Choose(iw,iw480,iwBad).Best.Url == iw480.url,
                  "source and preview ranking");
            Check(!Choose(iw,iwSource).Resolved && StreamResolver.PageFor(Capture(iwSource.url,iwPage)) == "", "Iwara match and bypass");

            var generic = Capture(url,page + "?sample=" + marker);
            var matching = new {url=url, height=360};
            var v720 = new {url="https://media.example/720.mp4",height=720, fps=30};
            var v60 = new {url="https://media.example/720-60.mp4",height=720, fps=60};
            Check(Choose(generic,matching,v720,v60).Best.Url == v60.url, "generic resolution and frame rate");
            Check(Choose(generic,v720).Best == generic, "unrelated page");
            Check(Choose(generic,matching, new {url=other,height=2160,has_drm=true},
                new {url=other,height=4320,fragments=new[] {"x"}}, new {url=other,height=2000,protocol="file"},
                new {url="https://127.0.0.1/a",height=5000}, new {url=other,height=4000,ext="jpg"}).Best.Url == url,
                "exclude protected, fragment-only, invalid and non-video choices");
            foreach (string json in new[] {"","[]","not-json","{}", "null", "{\"_type\":\"playlist\",\"formats\":[]}",
                                            "{\"has_drm\":true}", "{\"formats\":[null,1,false,\"x\"]}"})
                Check(!StreamResolver.Rank(generic,json).Resolved, "invalid metadata fallback");
            return checks;
        }
    }
}
