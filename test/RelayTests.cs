// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Aurora
{
    // No DNS lookup, private library, system proxy, persistent listener or public request.
    static class RelayTests
    {
        static int checks;
        static void Check(bool value, string label)
        {
            if (!value) throw new Exception("relay: " + label);
            checks++;
        }
        static void Denied(Action action)
        {
            try { action(); }
            catch (ArgumentException) { checks++; return; }
            throw new Exception("relay: rejected input was accepted");
        }
        sealed class Origin : IDisposable
        {
            readonly TcpListener server = new TcpListener(IPAddress.Loopback,0);
            public readonly string Marker = Guid.NewGuid().ToString("N");
            public readonly int Port;
            public readonly string Root;
            public readonly byte[] Video = Enumerable.Range(0,4096).Select(i => (byte)i).ToArray();
            public volatile bool Head, Range;
            volatile bool done;
            public Origin()
            {
                Buffer.BlockCopy(Encoding.ASCII.GetBytes("\0\0\0\u0018ftypisom"),0,Video,0,12);
                server.Start();
                Port = ((IPEndPoint)server.LocalEndpoint).Port;
                Root = "http://127.0.0.1:" + Port;
                new Thread(Serve) { IsBackground = true }.Start();
            }
            public void Dispose() { done = true; server.Stop(); }
            void Serve()
            {
                while (!done)
                {
                    try
                    {
                        using (var client = server.AcceptTcpClient())
                        {
                            client.ReceiveTimeout = 5000;
                            ServeOne(client.GetStream());
                        }
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (IOException) { /* cancelled probes can close while the origin is replying */ }
                    catch (SocketException) { if (done) return; }
                }
            }
            void ServeOne(Stream stream)
            {
                using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                {
                    var first = reader.ReadLine();
                    if (first == null) return;
                    var parts = first.Split(' ');
                    var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    string line;
                    while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                    {
                        int key = line.IndexOf(':');
                        if (key > 0) headers[line.Substring(0,key)] = line.Substring(key+1).Trim();
                    }
                    string code = "200 OK", extra = "", type = "application/octet-stream";
                    byte[] body = Video;
                    string resource = parts[1].Split('?')[0];
                    string query = "?k=" + Marker + "&b=%2F%26+%3D";
                    if (!parts[1].EndsWith(query,StringComparison.Ordinal) ||
                        !headers.ContainsKey("Cookie") || headers["Cookie"] != "probe=" + Marker ||
                        !headers.ContainsKey("User-Agent") || headers["User-Agent"] != "RelayTest/1.0" ||
                        !headers.ContainsKey("Referer") || headers["Referer"] != Root + "/watch" + query ||
                        !headers.ContainsKey("Origin") || headers["Origin"] != Root || headers.ContainsKey("X-Foreign"))
                        code = "403 Invalid";
                    else switch (resource)
                    {
                        case "/movie.mp4": case "/clip.m4s": case "/init.mp4": case "/segment.ts": break;
                        case "/redirect": case "/loop": case "/blocked":
                            code = "302 Found";
                            extra = "Location: " + (resource == "/redirect" ? "movie.mp4" : resource == "/loop" ? "loop" : "http://127.0.0.1:1/") + query + "\r\n";
                            break;
                        case "/master.m3u8":
                            type = "application/vnd.apple.mpegurl";
                            body = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-VERSION:7\n#" + Marker + "\n" +
                                "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"" + Marker + "\",URI=\"audio.m3u8" + query + "\"\n" +
                                "#EXT-X-STREAM-INF:BANDWIDTH=1200000,CODECS=\"avc1.42e01e,mp4a.40.2\",AUDIO=\"sound\"\nchild.m3u8" + query + "\n");
                            break;
                        case "/audio.m3u8": case "/child.m3u8": case "/unknown":
                            bool init = resource == "/child.m3u8";
                            body = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:2\n" +
                                (init ? "#EXT-X-MAP:URI=\"init.mp4" + query + "\"\n" : "") +
                                "#EXTINF:2.0," + Marker + "\n" + (init ? "clip.m4s" : "segment.ts") + query + "\n#EXT-X-ENDLIST\n");
                            break;
                        case "/bad.m3u8": case "/encrypted.m3u8": case "/nested.m3u8":
                            body = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-TARGETDURATION:2\n" +
                                (resource == "/encrypted.m3u8" ? "#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n" : "") +
                                "#EXTINF:2.0,\n" + (resource == "/bad.m3u8" ? "file:///x.ts" : resource == "/nested.m3u8" ? "unknown" : "segment.ts") + query + "\n#EXT-X-ENDLIST\n");
                            break;
                        case "/unsafe": body = Encoding.UTF8.GetBytes("#EXTM3U\nhttp://127.0.0.1/private\n"); break;
                        case "/dash": body = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><MPD/>"); break;
                        default: code = "403 " + Marker; body = Encoding.UTF8.GetBytes(Marker); break;
                    }
                    if (parts[0] == "HEAD") Head = true;
                    if (code == "200 OK" && headers.ContainsKey("Range"))
                    {
                        string[] pair = headers["Range"].Substring(6).Split('-');
                        int offset = pair[0] == "" ? Math.Max(0,body.Length - Int32.Parse(pair[1])) : Int32.Parse(pair[0]);
                        int end = pair[1] == "" || pair[0] == "" ? body.Length-1 : Math.Min(body.Length-1,Int32.Parse(pair[1]));
                        if (offset > end) { code = "416 Range"; extra = "Content-Range: bytes */" + body.Length + "\r\n"; body = new byte[0]; }
                        else
                        {
                            code = "206 Partial Content";
                            extra = "Content-Range: bytes " + offset + "-" + end + "/" + body.Length + "\r\n";
                            body = body.Skip(offset).Take(end-offset+1).ToArray();
                            if (offset == 126 && end == 537) Range = true;
                        }
                    }
                    byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + "\r\nConnection: close\r\nContent-Type: " + type +
                        "\r\nAccept-Ranges: bytes\r\nSet-Cookie: " + Marker + "\r\nX-Private: " + Marker +
                        "\r\nContent-Length: " + body.Length + "\r\n" + extra + "\r\n");
                    stream.Write(bytes,0,bytes.Length);
                    if (parts[0] != "HEAD") stream.Write(body,0,body.Length);
                }
            }
        }
        sealed class Result
        {
            public int Status;
            public string Headers;
            public long Length;
            public byte[] Data;
            public string Text { get { return Encoding.UTF8.GetString(Data); } }
        }
        static Result Get(string url, string method = "GET", long? start = null, long? end = null, bool browser = false)
        {
            var request = WebRequest.CreateHttp(url);
            request.Proxy = null;
            request.Method = method;
            request.Timeout = request.ReadWriteTimeout = 6000;
            request.AllowAutoRedirect = false;
            request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
            request.Headers["X-Foreign"] = "deny";
            if (browser) request.Headers["Origin"] = "null";
            if (start.HasValue && end.HasValue) request.AddRange(start.Value,end.Value);
            else if (start.HasValue) request.AddRange(start.Value);
            HttpWebResponse response;
            try { response = (HttpWebResponse)request.GetResponse(); }
            catch (WebException e) { if (e.Response == null) throw; response = (HttpWebResponse)e.Response; }
            using (response)
            using (var input = response.GetResponseStream())
            using (var bytes = new MemoryStream())
            {
                input.CopyTo(bytes);
                return new Result { Status=(int)response.StatusCode, Headers=response.Headers.ToString(),
                    Length=response.ContentLength, Data=bytes.ToArray() };
            }
        }
        static string[] Links(Result r)
        {
            return Regex.Matches(r.Text, @"http://127\.0\.0\.1:[0-9]+/[a-zA-Z0-9_-]+\.[a-zA-Z0-9]+").Cast<Match>()
                .Select(m => m.Value).ToArray();
        }
        public static int Run()
        {
            checks = 0;
            foreach (string local in new[] { "0.0.0.0","127.0.0.1","10.5.2.4","169.254.169.254","172.20.0.1","100.67.12.1",
                "192.168.1.2","198.18.3.45","203.0.113.1","255.255.255.255","::1","::ffff:127.0.0.1","fe80::1","fc00::1",
                "2001:db8::1","2002:7f00:1::","3fff::1" })
                Check(!StreamRelay.PublicAddress(IPAddress.Parse(local)), "reserved IP");
            Check(StreamRelay.PublicAddress(IPAddress.Parse("8.8.8.8")) && StreamRelay.PublicAddress(IPAddress.Parse("2606:4700::1")), "global IP");
            using (var publicOnly = new StreamRelay())
            {
                foreach (string uri in new[] { "http://0x7f000001/", "http://127.1/", "http://localhost/", "file:///test", "ftp://example.invalid/test",
                    "https://user@example.invalid/", "http://192.168.1.1/", "http://thing.local/", "http://[::1]/", "https://example.invalid:25/" })
                    Denied(() => publicOnly.Add(uri,null,null,null));
                Denied(() => publicOnly.Add("http://example.invalid/test", null, null, "x"));
                Denied(() => publicOnly.Add("https://example.invalid/test",null,"User\r\nX: data",null));
                string local = publicOnly.Add("https://example.invalid/movie.MKV",null,null,null);
                Check(local.EndsWith(".mkv") && !local.Contains("example"),"masked extension");
            }
            using (var origin = new Origin())
            using (var relay = new StreamRelay(origin.Port))
            {
                string query = "?k=" + origin.Marker + "&b=%2F%26+%3D";
                Func<string,string> add = name => relay.Add(origin.Root + "/" + name + query, origin.Root + "/watch" + query, "RelayTest/1.0","probe=" + origin.Marker);
                Denied(() => relay.Add("https://example.invalid/",null,null,null));
                Denied(() => relay.Add(origin.Root + "/video",null,null,"\n"));
                string video = add("movie.mp4"), audio = add("clip.m4s");
                Check(!video.Contains(origin.Marker) && !video.Contains("movie") && video.EndsWith(".mp4") && audio.EndsWith(".m4s"),"opaque names");
                Check(Get(video + "?url=extra").Status == 404 && Get(video, browser:true).Status == 403, "closed routing");
                var result = Get(video, "HEAD");
                Check(result.Status == 200 && result.Data.Length == 0 && result.Length == 4096 && origin.Head, "HEAD");
                result = Get(video, start:126, end:537);
                Check(result.Status == 206 && result.Headers.Contains("126-537/4096") && origin.Range, "first request seek");
                Check(result.Data.SequenceEqual(origin.Video.Skip(126).Take(412)), "range bytes");
                Check(Get(audio, start:-31).Data.SequenceEqual(origin.Video.Skip(4096-31)), "suffix");
                Check(Get(add("movie.mp4"), start:0, end:2).Data.Length == 3, "short first range");
                Check(Get(video, start:5000).Status == 416, "invalid range");
                var pair = new[] { Task.Run(() => Get(video)), Task.Run(() => Get(audio)) };
                Task.WaitAll(pair);
                Check(pair.All(t => t.Result.Status == 200 && t.Result.Data.SequenceEqual(origin.Video)), "parallel tracks");
                Check(Get(add("redirect")).Data.SequenceEqual(origin.Video), "same-origin redirect");
                result = Get(add("forbidden"));
                Check(result.Status == 403 && result.Data.Length == 0 && !result.Headers.Contains(origin.Marker), "upstream error sanitization");
                foreach (string path in new[] {"blocked","loop","bad.m3u8","encrypted.m3u8","unsafe","dash"})
                    Check(Get(add(path)).Status >= 400, "blocked redirect or playlist");
                result = Get(add("master.m3u8"));
                var master = Links(result);
                Check(result.Status == 200 && master.Length == 2 && master.All(v => v.EndsWith(".m3u8")), "HLS master");
                Check(!result.Text.Contains(origin.Marker) && !result.Headers.Contains(origin.Marker), "HLS private metadata");
                var child = Get(master[1],start:0);
                var links = Links(child);
                Check(child.Status == 206 && links.Length == 2 && !child.Text.Contains(origin.Marker) &&
                    links[0].EndsWith(".mp4") && links[1].EndsWith(".m4s"), "HLS init and fragment");
                Check(links.SequenceEqual(Links(Get(master[1]))) && links.All(v => Get(v).Data.SequenceEqual(origin.Video)), "HLS stable identifiers");
                Check(Get(master[1],"HEAD").Length == child.Data.Length && Get(master[1],start:2,end:15).Data.SequenceEqual(child.Data.Skip(2).Take(14)), "HLS range");
                Check(Links(Get(add("unknown"))).Single().EndsWith(".ts"), "HLS content sniffing");
                Check(Get(Links(Get(add("nested.m3u8"))).Single()).Status >= 400, "segment cannot be a playlist");
                relay.Dispose();
                try { Get(video); throw new Exception("relay: stopped listener accepted connection"); }
                catch (WebException) { checks++; }
            }
            return checks;
        }
    }
}
