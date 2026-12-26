// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Cache;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Aurora
{
    // An unguessable loopback resource per media item. The child player never receives
    // upstream URLs or headers, including those found in redirects and HLS manifests.
    // No "url=" route, local files, arbitrary header forwarding, proxy or disk cache.
    sealed class StreamRelay : IDisposable
    {
        enum Kind { Media, Playlist, Segment }
        sealed class Resource
        {
            public Uri Url;
            public string Referer, Origin, Agent, Cookie, Path, Key;
            public volatile Kind Type;
            public bool Limited;
            public int Depth;
            public volatile bool MediaVerified;
            public Resource Root;
            public int Fault, BeforeHeadersFault;
        }
        sealed class Client
        {
            public TcpClient Socket;
            public volatile HttpWebRequest Request;
            public volatile bool Cancelled;
            public int Slot;
            public bool Sent, PreRetry;
            public Resource Item;
            public NetworkStream Stream { get { return Socket.GetStream(); } }
            public void Cancel()
            {
                Cancelled = true;
                Socket.Close();
                var req = Request;
                if (req != null) req.Abort();
            }
        }

        static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const int MaxList = 2 * 1024 * 1024, MaxLinks = 32768;
        readonly int testPort;
        readonly string endpoint, group = Guid.NewGuid().ToString("N");
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly object sync = new object();
        readonly Dictionary<string,Resource> resources = new Dictionary<string,Resource>(StringComparer.Ordinal);
        readonly Dictionary<string,Resource> children = new Dictionary<string,Resource>(StringComparer.Ordinal);
        readonly Queue<Resource> oldest = new Queue<Resource>();
        readonly HashSet<Client> clients = new HashSet<Client>();
        readonly Dictionary<string,ServicePoint> pools = new Dictionary<string,ServicePoint>();
        readonly Timer monitor;
        volatile bool closed;
        volatile int failure;
        int childChars, recovering, transferFailure;
        public int LastFailure { get { return failure; } }
        public bool Recovering { get { return Volatile.Read(ref recovering)>0; } }
        // A delivered response ended prematurely; unlike a failed speculative HEAD or
        // rejected second audio attachment, this may make a demuxer report false EOF.
        public int TransferFailure { get { return Volatile.Read(ref transferFailure); } }
        Resource RootFor(string link)
        {
            if(String.IsNullOrEmpty(link))return null;
            Uri uri;if(!Uri.TryCreate(link,UriKind.Absolute,out uri) || uri.Authority!=endpoint)return null;
            lock(sync){Resource found;return resources.TryGetValue(uri.AbsolutePath,out found)?found.Root:null;}
        }
        public int FaultFor(string link,bool delivered)
        {
            var root=RootFor(link);
            return root==null?0:delivered?Volatile.Read(ref root.Fault):Volatile.Read(ref root.BeforeHeadersFault);
        }
        public void ClearFault(string link)
        {
            var root=RootFor(link);
            if(root!=null){Interlocked.Exchange(ref root.Fault,0);Interlocked.Exchange(ref root.BeforeHeadersFault,0);}
        }
        void MarkTransfer(Client c,int code)
        {
            if(!Active(c))return;
            Interlocked.Exchange(ref transferFailure,code);
            if(c.Item!=null)Interlocked.Exchange(ref c.Item.Root.Fault,code);
        }

        public StreamRelay() : this(0) { }

        // The controlled test instance is limited to ONE explicit loopback origin.
        // Nothing in a captured URI can enable this path.
        internal StreamRelay(int loopbackOriginPort)
        {
            if (loopbackOriginPort < 0 || loopbackOriginPort > 65535) throw new ArgumentOutOfRangeException();
            testPort = loopbackOriginPort;
            listener.ExclusiveAddressUse = true;
            listener.Start(24);
            endpoint = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(Inv);
            monitor = new Timer(CheckClients, null, 500, 500);
            new Thread(Accept) { IsBackground = true, Name = "Aurora media relay" }.Start();
        }

        public string Add(string url, string referrer, string userAgent, string cookie)
        {
            var u = ParseUrl(url);
            var r = String.IsNullOrEmpty(referrer) ? null : ParseUrl(referrer);
            if (!Header(userAgent, 1024) || !Header(cookie, 16384))
                throw new ArgumentException("网络请求头无效。");
            if (testPort == 0 && u.Scheme != "https" && !String.IsNullOrEmpty(cookie))
                throw new ArgumentException("携带 Cookie 的媒体需要 HTTPS。");
            var item = new Resource {
                Url = u, Cookie = cookie, Agent = String.IsNullOrEmpty(userAgent) ? "AuroraPlayer" : userAgent,
                Origin = r == null ? null : r.GetLeftPart(UriPartial.Authority),
                Referer = r == null ? null : r.GetLeftPart(SameOrigin(r,u) ? UriPartial.Query : UriPartial.Path),
                Type = IsList(u) ? Kind.Playlist : Kind.Media
            };
            return Register(item, null, null);
        }

        static bool Header(string value, int max)
        {
            return String.IsNullOrEmpty(value) || (value.Length <= max && value.All(c => c >= 32 && c <= 126));
        }
        static void Require(bool ok) { if (!ok) throw new InvalidDataException("不支持的媒体响应。"); }
        static bool IsList(Uri url)
        {
            string path = url.AbsolutePath;
            return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
        }
        static string Extension(Resource item, string fallback)
        {
            if (item.Type == Kind.Playlist) return ".m3u8";
            string path = item.Url.AbsolutePath;
            int p = path.LastIndexOf('.');
            if (p >= 0 && path.Length - p <= 6)
            {
                string suffix = path.Substring(p).ToLowerInvariant();
                switch (suffix)
                {
                    case ".mp4": case ".m4v": case ".m4a": case ".mov": case ".mkv": case ".webm":
                    case ".m4s": case ".ts": case ".m2ts": case ".mpeg": case ".mpg": case ".aac":
                    case ".mp3": case ".mp2": case ".flac": case ".ogg": case ".opus": case ".wav":
                    case ".flv": case ".avi": case ".ac3": case ".eac3": case ".vtt": return suffix;
                }
            }
            return fallback ?? ".mp4";
        }
        static string Token()
        {
            var bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        }
        string Register(Resource item, string key, string fallback)
        {
            lock (sync)
            {
                if (closed) throw new ObjectDisposedException("StreamRelay");
                Resource known;
                if (key != null && children.TryGetValue(key, out known)) return "http://" + endpoint + known.Path;
                if (key == null && resources.Count - children.Count >= 128)
                    throw new ArgumentException("单次会话中的媒体数量过多。");
                item.Root=item.Root??item;
                item.Path = "/" + Token() + Extension(item, fallback);
                resources.Add(item.Path, item);
                if (key != null)
                {
                    item.Key = key;
                    children.Add(key, item);
                    oldest.Enqueue(item);
                    childChars += key.Length;
                    // Bound a sliding live window, including its signed URLs. Roots stay
                    // valid until Dispose so an engine handoff can reopen the same video.
                    while (oldest.Count > MaxLinks || childChars > 8 * MaxList)
                    {
                        var old = oldest.Dequeue();
                        childChars -= old.Key.Length;
                        resources.Remove(old.Path);
                        children.Remove(old.Key);
                    }
                }
                return "http://" + endpoint + item.Path;
            }
        }

        // Accept routable unicast only. Also deny transition, special-use and local
        // interface addresses. A second lookup by a proxy or HTTP layer is not used.
        internal static bool PublicAddress(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            if (b.Length == 16)
                return ip.ScopeId == 0 && (b[0] & 0xe0) == 0x20 &&
                    !(b[0] == 0x20 && (b[1] == 2 || (b[1] == 1 && (b[2] < 2 || (b[2] == 13 && b[3] == 184))))) &&
                    !(b[0] == 0x3f && b[1] == 0xff && b[2] < 16);
            return b[0] > 0 && b[0] < 224 && b[0] != 10 && b[0] != 127 &&
                !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) && !(b[0] == 169 && b[1] == 254) &&
                !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || (b[1] == 0 && (b[2] == 0 || b[2] == 2)) || (b[1] == 88 && b[2] == 99))) &&
                !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100))) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113) &&
                !(b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16);
        }
        static bool SameOrigin(Uri x, Uri y)
        {
            return x.Scheme == y.Scheme && x.Port == y.Port && String.Equals(x.IdnHost, y.IdnHost, StringComparison.OrdinalIgnoreCase);
        }
        static bool WebTarget(Uri u)
        {
            if (u == null || !u.IsAbsoluteUri || (u.Scheme != "https" && u.Scheme != "http") || u.IsLoopback ||
                u.UserInfo.Length != 0 || u.Fragment.Length != 0 || !(u.IsDefaultPort || u.Port == 8080 || u.Port == 8082 || u.Port == 4483))
                return false;
            IPAddress ip;
            string host = u.IdnHost.ToLowerInvariant();
            if (IPAddress.TryParse(host, out ip)) return PublicAddress(ip);
            return u.HostNameType == UriHostNameType.Dns && host.Length <= 253 && !host.Contains("..") &&
                Regex.IsMatch(host, @"^[a-z0-9.-]+\.[a-z][a-z0-9-]*$") &&
                !Regex.IsMatch(host, @"\.(local|localhost|home|lan|internal|localdomain|arpa|onion)$");
        }
        Uri ParseUrl(string value)
        {
            Uri u;
            if (String.IsNullOrEmpty(value) || value.Length > 16384 || value.Any(c => Char.IsWhiteSpace(c) || c == '\\' || c == '"' || Char.IsControl(c)) ||
                !Uri.TryCreate(value, UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http") ||
                !String.IsNullOrEmpty(u.UserInfo) || !String.IsNullOrEmpty(u.Fragment) || String.IsNullOrEmpty(u.Host))
                throw new ArgumentException("媒体地址无效。");
            int start = value.IndexOf("://",StringComparison.Ordinal) + 3;
            int end = value.IndexOfAny(new[] { '/', '?', '#' }, start);
            if (start < 3 || value.Substring(start,(end < 0 ? value.Length : end)-start).IndexOfAny(new[] {'@','%'}) >= 0)
                throw new ArgumentException("媒体主机无效。");
            if (testPort != 0)
            {
                if (u.Scheme == "http" && u.Host == "127.0.0.1" && u.Port == testPort) return u;
                throw new ArgumentException("测试流仅允许指定的回环服务。");
            }
            if (WebTarget(u)) return u;
            throw new ArgumentException("仅允许公网 HTTP(S) 媒体及支持的端口。");
        }
        static bool Mapped(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 198 && (b[1] == 18 || b[1] == 19);
        }
        // Some local TUN clients synthesize benchmark-range A records. This is
        // strictly a system-DNS HTTPS hostname exception, never a literal target.
        internal static bool AddressesAllowed(Uri url, IPAddress[] ips, bool mappedInterface, HashSet<IPAddress> excluded)
        {
            if (!WebTarget(url) || ips == null || ips.Length == 0) return false;
            bool mapped = mappedInterface && url.Scheme == "https" && url.HostNameType == UriHostNameType.Dns;
            return ips.All(ip => ip != null && !excluded.Contains(ip) && (PublicAddress(ip) || (mapped && Mapped(ip))));
        }
        internal static bool DestinationAllowed(Uri url, IPAddress[] ips)
        {
            var excluded = new HashSet<IPAddress> { IPAddress.Parse("198.18.0.0"), IPAddress.Parse("198.18.0.1"),
                IPAddress.Parse("198.18.0.2"), IPAddress.Parse("198.18.0.3"), IPAddress.Parse("198.19.255.255") };
            bool mapped = false;
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up) continue;
                var info = card.GetIPProperties();
                foreach (var addr in info.UnicastAddresses)
                {
                    excluded.Add(addr.Address);
                    if (!Mapped(addr.Address)) continue;
                    mapped = true;
                    var b = addr.Address.GetAddressBytes();
                    var mask = addr.IPv4Mask.GetAddressBytes();
                    excluded.Add(new IPAddress(b.Zip(mask, (v,m) => (byte)(v & m)).ToArray()));
                    excluded.Add(new IPAddress(b.Zip(mask, (v,m) => (byte)(v | ~m)).ToArray()));
                }
                foreach (var gateway in info.GatewayAddresses) excluded.Add(gateway.Address);
                foreach (var dns in info.DnsAddresses) if (Mapped(dns)) excluded.Add(dns);
            }
            return AddressesAllowed(url, ips, mapped, excluded);
        }
        internal static IPAddress[] ResolvePublic(Uri url)
        {
            if (!WebTarget(url)) return new IPAddress[0];
            IPAddress literal;
            var ips = IPAddress.TryParse(url.IdnHost, out literal) ? new[] { literal } : Dns.GetHostAddresses(url.IdnHost + ".");
            if (!DestinationAllowed(url, ips)) return new IPAddress[0];
            return ips.GroupBy(a => a.AddressFamily).Select(g => g.First()).Concat(ips).Distinct().Take(3).ToArray();
        }
        Resource Follow(Resource parent, string link, Kind type, int depth)
        {
            Require(depth <= 4 && !String.IsNullOrEmpty(link) && link.Length <= 16384 &&
                !link.Any(c => c <= 32 || c == '\\' || Char.IsControl(c)) && !link.Contains("{$"));
            Uri absolute;
            Require(Uri.TryCreate(parent.Url, link, out absolute));
            var url = ParseUrl(absolute.AbsoluteUri);
            Require(parent.Url.Scheme != "https" || url.Scheme == "https");
            bool same = SameOrigin(parent.Url, url);
            return new Resource {
                Url = url, Type = type, Depth = depth, Path = parent.Path, Limited = parent.Limited || !same,
                Cookie = same ? parent.Cookie : null, Agent = same ? parent.Agent : "AuroraPlayer",
                Origin = parent.Origin, Referer = same ? parent.Referer : (parent.Origin == null ? null : parent.Origin + "/")
            };
        }

        void Accept()
        {
            while (!closed)
            {
                TcpClient socket;
                try { socket = listener.AcceptTcpClient(); }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.ConnectionReset || ex.SocketErrorCode == SocketError.ConnectionAborted) continue;
                    if (!closed) Dispose();
                    break;
                }
                var client = new Client { Socket = socket };
                lock (sync)
                {
                    if (closed || clients.Count >= 16) { socket.Close(); continue; }
                    client.Slot = Enumerable.Range(0,16).First(i => !clients.Any(c => c.Slot == i));
                    clients.Add(client);
                }
                ThreadPool.QueueUserWorkItem(delegate { Serve(client); });
            }
        }
        void CheckClients(object state)
        {
            Client[] snapshot;
            lock (sync) snapshot = clients.ToArray();
            foreach (var item in snapshot)
            {
                try
                {
                    var s = item.Socket.Client;
                    if (s != null && item.Request != null && s.Poll(0, SelectMode.SelectRead) && s.Available == 0)
                        item.Cancel();
                }
                catch (ObjectDisposedException) { /* client is closing on another thread */ }
                catch (SocketException) { item.Cancel(); }
            }
        }
        static string[] RequestLines(NetworkStream stream)
        {
            var buffer = new byte[16384];
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int used = 0;
            while (used < buffer.Length && watch.ElapsedMilliseconds < 5000)
            {
                int n = stream.Read(buffer, used, buffer.Length-used);
                if (n == 0) return null; // a cancelled preconnection is not a failed movie
                int start = Math.Max(0, used-3);
                used += n;
                for (int i = start; i+3 < used; i++)
                    if (buffer[i] == 13 && buffer[i+1] == 10 && buffer[i+2] == 13 && buffer[i+3] == 10)
                        return Encoding.ASCII.GetString(buffer, 0, i).Split(new[] { "\r\n" }, StringSplitOptions.None);
            }
            throw new InvalidDataException();
        }
        void Serve(Client c)
        {
            try
            {
                c.Socket.ReceiveTimeout = 5000;
                c.Socket.SendTimeout = 300000; // paused players can stop reading
                var lines = RequestLines(c.Stream);
                if (lines == null) return;
                var parts = lines[0].Split(' ');
                if (parts.Length != 3 || (parts[0] != "GET" && parts[0] != "HEAD") ||
                    (parts[2] != "HTTP/1.1" && parts[2] != "HTTP/1.0")) { Error(c, 405); return; }
                Resource item;
                lock (sync) resources.TryGetValue(parts[1], out item);
                if (item == null) { Error(c, 404); return; }
                var headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in lines.Skip(1))
                {
                    int i = line.IndexOf(':');
                    if (i <= 0 || !Regex.IsMatch(line.Substring(0,i), "^[a-zA-Z0-9_-]+$") ||
                        headers.ContainsKey(line.Substring(0,i))) { Error(c, 400); return; }
                    headers[line.Substring(0,i)] = line.Substring(i+1).Trim();
                }
                string value;
                if (!headers.TryGetValue("Host", out value) || value != endpoint || headers.ContainsKey("Origin") ||
                    headers.ContainsKey("Sec-Fetch-Site") || headers.ContainsKey("Transfer-Encoding") ||
                    (headers.TryGetValue("Content-Length", out value) && value != "0"))
                    { Error(c, 403); return; }
                bool head = parts[0] == "HEAD";
                RangeItemHeaderValue range = null;
                if (headers.TryGetValue("Range", out value))
                {
                    RangeHeaderValue parsed;
                    if (value.Length > 64 || !RangeHeaderValue.TryParse(value, out parsed) ||
                        !String.Equals(parsed.Unit, "bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1)
                        { Error(c, 416); return; }
                    range = parsed.Ranges.First();
                    if (!range.From.HasValue && range.To == 0) { Error(c, 416); return; }
                }
                if(!head)c.Item=item;
                // A first request for the tail of a file must not bypass manifest checks.
                if (!head && range != null && (range.From != 0 || range.To < 511) && !item.MediaVerified && item.Type != Kind.Playlist)
                {
                    Forward(c, item, false, new RangeItemHeaderValue(0, 511), true);
                    if (c.Sent) return;
                }
                ForwardBeforeHeaders(c, item, head, range);
            }
            catch (Exception e)
            {
                if (e is OutOfMemoryException || e is StackOverflowException || e is ThreadAbortException) throw;
                // This is a request boundary: never forward exception messages, HTTP
                // reason phrases, Location, Set-Cookie, request URIs or response bodies.
                if (!closed && !c.Cancelled && !c.Sent) Error(c, e is InvalidDataException ? 415 : 502);
            }
            finally
            {
                lock (sync) clients.Remove(c);
                c.Socket.Close();
            }
        }
        // Transient origin failures before response headers are safe to retry. Do not
        // retry authentication failures, certificate failures, or rejected URL policy.
        static bool TransientCode(int code)
        {
            return code==408 || code==429 || code==500 || code==502 || code==503 || code==504;
        }
        static bool Transient(Exception error)
        {
            if (error is InvalidDataException) return false;
            var web=error as WebException;
            if (web != null) return web.Status==WebExceptionStatus.ConnectFailure ||
                web.Status==WebExceptionStatus.Timeout || web.Status==WebExceptionStatus.ReceiveFailure ||
                web.Status==WebExceptionStatus.SendFailure || web.Status==WebExceptionStatus.ConnectionClosed ||
                web.Status==WebExceptionStatus.KeepAliveFailure || web.Status==WebExceptionStatus.NameResolutionFailure;
            return error is IOException || error is SocketException;
        }
        bool Active(Client c){return !closed && !c.Cancelled;}
        bool RetryDelay(Client c,int attempt,System.Diagnostics.Stopwatch elapsed)
        {
            int ms=Math.Min(4000,500*(1<<Math.Min(attempt,3)));
            while (ms>0 && elapsed.ElapsedMilliseconds<36000 && Active(c))
            {
                Thread.Sleep(Math.Min(100,ms));ms-=100;
            }
            return Active(c) && elapsed.ElapsedMilliseconds<36000;
        }
        void ForwardBeforeHeaders(Client c,Resource item,bool head,RangeItemHeaderValue range)
        {
            // Eight attempts with capped exponential backoff; all loops are
            // cancellable when the child closes its socket or relay is disposed.
            var watch=System.Diagnostics.Stopwatch.StartNew();
            try
            {
                for(int retry=0;;retry++)
                {
                    try { Forward(c,item,head,range,false); return; }
                    catch(Exception e)
                    {
                        if(c.Sent || !Transient(e) || !Active(c) || retry>=7) throw;
                        if(!c.PreRetry){Interlocked.Increment(ref recovering);c.PreRetry=true;}
                        if(!RetryDelay(c,retry,watch))throw;
                    }
                }
            }
            finally {EndPreRetry(c);}
        }
        void EndPreRetry(Client c)
        {
            if(c.PreRetry){c.PreRetry=false;Interlocked.Decrement(ref recovering);}
        }
        void Error(Client c, int code, string range = null)
        {
            if (c.Sent) return;
            try
            {
                Reply(c,code,"application/octet-stream",0,false,range);failure=code;
                if(c.Item!=null && code!=416 && Active(c))Interlocked.Exchange(ref c.Item.Root.BeforeHeadersFault,code);
            }
            catch (IOException) { /* peer left */ }
            catch (InvalidOperationException) { /* peer left or session disposed */ }
            catch (SocketException) { /* peer left */ }
        }
        void Reply(Client c, int status, string mime, long length, bool seekable, string range)
        {
            string header = "HTTP/1.1 " + status.ToString(Inv) + (status == 200 ? " OK" : status == 206 ? " Partial Content" : " Error") +
                "\r\nConnection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Type: " + mime + "\r\n" +
                (length < 0 ? "" : "Content-Length: " + length.ToString(Inv) + "\r\n") +
                (seekable ? "Accept-Ranges: bytes\r\n" : "") + (range == null ? "" : "Content-Range: " + range + "\r\n") + "\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(header);
            c.Sent = true;
            c.Stream.Write(bytes, 0, bytes.Length);
            EndPreRetry(c);
        }

        HttpWebResponse Open(Client client, Resource item, bool head, RangeItemHeaderValue range, string ifRange=null)
        {
            var url = item.Url;
            var addresses = testPort != 0 ? new[] { IPAddress.Loopback } : ResolvePublic(url);
            Require(addresses.Length > 0);
            for (int i = 0;; i++)
            {
                // .NET Framework uses the explicit Host for TLS SNI and name validation.
                // Connect to the vetted IP, keep pools separated by origin, and avoid
                // making a signed media URL the first address retained by ServicePoint.
                string host = url.HostNameType == UriHostNameType.IPv6 ? url.Host : url.IdnHost;
                string authority = host + (url.IsDefaultPort ? "" : ":" + url.Port.ToString(Inv));
                var root = new UriBuilder(url.Scheme, addresses[i].ToString(), url.Port).Uri;
                // Isolate concurrent tracks/seek requests without changing global
                // connection limits. Reuse a free group when a previous request ends.
                string pool = group + "|" + root.Authority + "|" + url.Scheme + "|" + authority + "|" + client.Slot.ToString(Inv);
                lock (sync)
                {
                    if (closed) throw new ObjectDisposedException("StreamRelay");
                    if (!pools.ContainsKey(pool))
                    {
                        Require(pools.Count < 192);
                        pools.Add(pool, ServicePointManager.FindServicePoint(root, null));
                    }
                }
                var req = WebRequest.CreateHttp(root.GetLeftPart(UriPartial.Authority) + url.PathAndQuery);
                req.Host = authority;
                req.ConnectionGroupName = pool;
                req.Proxy = null;
                req.AllowAutoRedirect = false;
                req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.BypassCache);
                req.Headers["Cache-Control"] = "no-store";
                req.Headers["Accept-Encoding"] = "identity";
                req.MaximumResponseHeadersLength = 64;
                req.Timeout = 10000;
                req.ReadWriteTimeout = 20000;
                req.Method = head ? "HEAD" : "GET";
                req.UserAgent = item.Agent;
                if (item.Referer != null)
                {
                    req.Referer = item.Referer;
                    req.Headers["Origin"] = item.Origin;
                }
                if (!String.IsNullOrEmpty(item.Cookie)) req.Headers["Cookie"] = item.Cookie;
                if (range != null)
                {
                    if (range.From.HasValue && range.To.HasValue) req.AddRange(range.From.Value, range.To.Value);
                    else req.AddRange(range.From ?? -range.To.Value);
                }
                if(ifRange!=null)req.Headers["If-Range"]=ifRange;
                client.Request = req;
                if (closed || client.Cancelled || client.Socket.Client == null) throw new ObjectDisposedException("StreamRelay");
                try { return (HttpWebResponse)req.GetResponse(); }
                catch (WebException e)
                {
                    if (e.Response is HttpWebResponse) return (HttpWebResponse)e.Response;
                    if (i + 1 >= addresses.Length || (e.Status != WebExceptionStatus.ConnectFailure && e.Status != WebExceptionStatus.Timeout)) throw;
                }
            }
        }

        static bool ManifestType(string mime)
        {
            return mime.EndsWith("/vnd.apple.mpegurl", StringComparison.Ordinal) ||
                mime.EndsWith("/x-mpegurl", StringComparison.Ordinal) || mime.EndsWith("/mpegurl", StringComparison.Ordinal);
        }
        static string SafeMime(string mime)
        {
            switch (mime)
            {
                case "audio/mp4": case "video/mp4": case "video/webm": case "audio/webm": case "video/x-matroska":
                case "audio/mpeg": case "audio/aac": case "video/mp2t": case "audio/ogg": case "video/x-flv":
                case "audio/flac": case "audio/wav": case "audio/opus": case "text/vtt": return mime;
                default: return "application/octet-stream";
            }
        }
        static bool LooksLikeMedia(byte[] b, int n)
        {
            if (n < 4) return false;
            string head = Encoding.ASCII.GetString(b, 0, Math.Min(12, n));
            if (head.StartsWith("FLV", StringComparison.Ordinal) || head.StartsWith("ID3", StringComparison.Ordinal) ||
                head.StartsWith("fLaC", StringComparison.Ordinal) || head.StartsWith("OggS", StringComparison.Ordinal) ||
                head.StartsWith("RIFF", StringComparison.Ordinal) || head.StartsWith("RF64", StringComparison.Ordinal)) return true;
            if (n >= 8 && b[0] < 0x20)
            {
                switch (head.Substring(4, 4))
                {
                    case "ftyp": case "styp": case "moov": case "moof": case "mdat": case "sidx": case "emsg":
                    case "prft": case "wide": case "skip": case "free": return true;
                }
            }
            return (b[0] == 0x1a && b[1] == 0x45 && b[2] == 0xdf && b[3] == 0xa3) || // EBML
                (b[0] == 0x30 && b[1] == 0x26 && b[2] == 0xb2 && b[3] == 0x75) ||  // ASF
                (b[0] == 0xff && (b[1] & 0xe0) == 0xe0) || (b[0] == 0x0b && b[1] == 0x77) ||
                (b[0] == 0 && b[1] == 0 && (b[2] == 1 || (b[2] == 0 && b[3] == 1))) ||
                (n > 188 && b[0] == 0x47 && (b[188] == 0x47 || (n > 204 && b[204] == 0x47))) ||
                (n > 196 && b[4] == 0x47 && b[196] == 0x47);
        }
        void Forward(Client c, Resource original, bool head, RangeItemHeaderValue range, bool probe)
        {
            var item = original;
            for (int hop = 0; hop <= 5; hop++)
            {
                bool manifest = item.Type == Kind.Playlist || IsList(item.Url);
                using (var response = Open(c, item, head && !manifest, manifest ? null : range))
                {
                    int code = (int)response.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    {
                        item = Follow(item, response.Headers["Location"], item.Type, item.Depth);
                        continue;
                    }
                    ContentRangeHeaderValue span;
                    bool valid = ContentRangeHeaderValue.TryParse(response.Headers["Content-Range"], out span) &&
                        String.Equals(span.Unit, "bytes", StringComparison.OrdinalIgnoreCase);
                    if (code != 200 && code != 206)
                    {
                        if(TransientCode(code))throw new IOException("Temporary media response");
                        Error(c, code >= 400 && code <= 599 ? code : 502,
                            code == 416 && valid && !span.HasRange ? span.ToString() : null);
                        return;
                    }
                    long length = response.ContentLength;
                    if (code == 206)
                    {
                        Require(valid && span.HasRange && span.To.Value < Int64.MaxValue &&
                            (length < 0 || span.To.Value - span.From.Value + 1 == length));
                        if (range != null && range.From.HasValue && !manifest)
                            Require(range.From == span.From && (!range.To.HasValue || range.To >= span.To));
                    }
                    Require(String.IsNullOrEmpty(response.ContentEncoding) || response.ContentEncoding == "identity");
                    string mime = response.ContentType.Split(';')[0].Trim().ToLowerInvariant();
                    bool seekable = code == 206 || String.Equals(response.Headers["Accept-Ranges"], "bytes", StringComparison.OrdinalIgnoreCase);
                    if (head && !manifest)
                    {
                        if (ManifestType(mime)) { item.Type = original.Type = Kind.Playlist; continue; }
                        Reply(c, code, SafeMime(mime), length, seekable, code == 206 ? span.ToString() : null);
                        return;
                    }
                    using (var source = response.GetResponseStream())
                    {
                        var buffer = new byte[65536];
                        bool start = code == 200 || span.From == 0;
                        int n = 0;
                        while (start && n < 512)
                        {
                            int count = source.Read(buffer, n, 512-n);
                            if (count == 0) break;
                            n += count;
                        }
                        if (start && length>=0 && n<Math.Min(512L,length))
                            throw new IOException("Media response truncated before headers");
                        if (manifest || ManifestType(mime) || (n >= 7 && Encoding.ASCII.GetString(buffer, 0, 7) == "#EXTM3U"))
                        {
                            Require(item.Type != Kind.Segment);
                            item.Type = original.Type = Kind.Playlist;
                            if (probe) return;
                            if (!manifest && code == 206 && (!start || !span.HasLength || span.To+1 != span.Length)) continue;
                            Require(start && length <= MaxList && (code == 200 || span.To+1 == span.Length));
                            SendList(c, item, source, buffer, n, head, range, length);
                            return;
                        }
                        if (start && !(original.MediaVerified && code == 206 && n < 512 && range != null && range.To < 511))
                        {
                            Require(LooksLikeMedia(buffer,n) || (item.Type == Kind.Segment && mime == "text/vtt" &&
                                n >= 6 && Encoding.ASCII.GetString(buffer, 0, 6) == "WEBVTT"));
                            original.MediaVerified = true;
                        }
                        else Require(original.MediaVerified);
                        if (probe) return;
                        Reply(c, code, SafeMime(mime), length, seekable, code == 206 ? span.ToString() : null);
                        Deliver(c,item,response,span,source,buffer,n,code,mime,length,seekable);
                        return;
                    }
                }
            }
            throw new InvalidDataException();
        }

        // Continue an interrupted *finite* response without returning an EOF or
        // replacing the logical media resource. Only GET exact byte ranges from the
        // already security-checked final origin. A validator change, bad/missing
        // Content-Range, changed size, 401/403, or mismatched overlap fails closed.
        void Deliver(Client c,Resource item,HttpWebResponse initial,ContentRangeHeaderValue span,
            Stream original,byte[] buffer,int n,int code,string mime,long length,bool seekable)
        {
            long first=code==206?span.From.Value:0;
            long total=code==206 && span.HasLength?span.Length.Value:code==200?length:-1;
            if(code==206 && length<0)length=span.To.Value-first+1;
            bool canContinue=seekable && length>0 && total>0 && first>=0 && length<=total-first;
            long written=0;
            byte[] tail=new byte[8192], overlap=new byte[8192];int tailCount=0;
            string etag=initial.Headers["ETag"],modified=initial.Headers["Last-Modified"];
            string strong=!String.IsNullOrEmpty(etag) && !etag.StartsWith("W/",StringComparison.OrdinalIgnoreCase)?etag:null;
            var target=c.Stream;
            HttpWebResponse replacement=null;
            Stream source=original;
            int attempts=0;bool counted=false;
            var outage=System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while(Active(c))
                {
                    if(n>0)
                    {
                        if(length>=0 && n>length-written){MarkTransfer(c,502);return;}
                        target.Write(buffer,0,n);written+=n;
                        // Keep the last 8 KiB; exact overlap also catches unsafe range
                        // servers and changed entities when strong validators are absent.
                        int keep=Math.Min(n,tail.Length);
                        int previous=Math.Min(tailCount,tail.Length-keep);
                        if(previous>0)Buffer.BlockCopy(tail,tailCount-previous,tail,0,previous);
                        Buffer.BlockCopy(buffer,n-keep,tail,previous,keep);tailCount=previous+keep;
                    }
                    if(length>=0 && written==length)return;
                    int fault=0;
                    try { n=source.Read(buffer,0,length<0?buffer.Length:(int)Math.Min(buffer.Length,length-written)); }
                    catch(Exception e)
                    {
                        if(!Transient(e)){MarkTransfer(c,502);return;}
                        n=0;fault=502;
                    }
                    if(n>0)continue;
                    // A clean EOF is legitimate only for unknown-length responses
                    // that did not raise an exception (or exact length above).
                    if(length<0 && fault==0)return;
                    if(!Active(c))return;
                    if(!canContinue || tailCount==0){MarkTransfer(c,502);return;}
                    if(replacement!=null){replacement.Dispose();replacement=null;}
                    else initial.Close();
                    if(!counted){Interlocked.Increment(ref recovering);counted=true;}
                    outage.Restart();
                    bool resumed=false;
                    while(attempts<9 && RetryDelay(c,attempts,outage))
                    {
                        attempts++;
                        long begin=first+written-tailCount,end=first+length-1;
                        try
                        {
                            replacement=Open(c,item,false,new RangeItemHeaderValue(begin,end),strong);
                            int status=(int)replacement.StatusCode;
                            if(TransientCode(status))throw new IOException("Temporary range response");
                            if(status!=206)
                            {
                                MarkTransfer(c,status==401 || status==403 || status==410?status:502);
                                return;
                            }
                            ContentRangeHeaderValue next;
                            if(!ContentRangeHeaderValue.TryParse(replacement.Headers["Content-Range"],out next) ||
                                !String.Equals(next.Unit,"bytes",StringComparison.OrdinalIgnoreCase) ||
                                !next.HasRange || !next.HasLength || next.From!=begin || next.To!=end || next.Length!=total ||
                                (replacement.ContentLength>=0 && replacement.ContentLength!=end-begin+1) ||
                                replacement.ContentType.Split(';')[0].Trim().ToLowerInvariant()!=mime ||
                                (!String.IsNullOrEmpty(replacement.ContentEncoding) && replacement.ContentEncoding!="identity") ||
                                etag!=replacement.Headers["ETag"] || modified!=replacement.Headers["Last-Modified"])
                            {MarkTransfer(c,502);return;}
                            source=replacement.GetResponseStream();
                            int got=0;
                            while(got<tailCount)
                            {
                                int read=source.Read(overlap,got,tailCount-got);
                                if(read<=0)throw new IOException("Truncated resume overlap");
                                got+=read;
                            }
                            for(int i=0;i<got;i++)if(tail[i]!=overlap[i])
                            {MarkTransfer(c,502);return;}
                            // Verify forward progress before ending the recovery phase.
                            n=source.Read(buffer,0,(int)Math.Min(buffer.Length,length-written));
                            if(n<=0)throw new IOException("No forward progress");
                            resumed=true;break;
                        }
                        catch(Exception e)
                        {
                            if(replacement!=null){replacement.Dispose();replacement=null;}
                            if(!Transient(e) || !Active(c))break;
                        }
                    }
                    if(!resumed){if(Active(c))MarkTransfer(c,502);return;}
                    Interlocked.Decrement(ref recovering);counted=false;
                }
            }
            finally
            {
                if(counted)Interlocked.Decrement(ref recovering);
                if(replacement!=null)replacement.Dispose();
            }
        }
        string Child(Resource parent, string link, Kind kind, string fallback)
        {
            var child = Follow(parent, link, kind, parent.Depth + 1);
            string key = parent.Path + "|" + kind + "|" + child.Limited + "|" + child.Url.AbsoluteUri;
            return Register(child, key, fallback);
        }
        // RFC 8216: do not split a quoted attribute (CODECS and signed URIs can
        // contain commas). Construct fresh tags; never pass arbitrary URL fields,
        // comments, extractor options, upstream titles or session metadata through.
        string Attributes(Resource item, string tag, string line, Dictionary<string,string> groups, int track)
        {
            var list = new List<string>();
            var keys = new HashSet<string>();
            int i = tag.Length;
            while (i < line.Length)
            {
                int eq = line.IndexOf('=', i);
                Require(eq > i);
                string key = line.Substring(i,eq-i);
                Require(Regex.IsMatch(key, "^[A-Z0-9-]+$") && keys.Add(key));
                i = eq + 1;
                bool quoted = i < line.Length && line[i] == '"';
                if (quoted) i++;
                int end = line.IndexOf(quoted ? '"' : ',', i);
                if (!quoted && end < 0) end = line.Length;
                Require(end >= i);
                string value = line.Substring(i, end-i);
                i = end + (quoted ? 1 : 0);
                Require(i == line.Length || line[i] == ',');
                i++;
                if (key == "URI")
                {
                    Require(quoted && tag != "#EXT-X-STREAM-INF:");
                    value = Child(item, value, tag == "#EXT-X-MAP:" ? Kind.Segment : Kind.Playlist, ".mp4");
                }
                else if (key == "NAME") value = "Track " + track.ToString(Inv);
                else if (key == "GROUP-ID" || key == "AUDIO" || key == "VIDEO" || key == "SUBTITLES" ||
                    (key == "CLOSED-CAPTIONS" && value != "NONE"))
                {
                    Require(quoted);
                    if (!groups.ContainsKey(value)) groups.Add(value, "g" + groups.Count.ToString(Inv));
                    value = groups[value];
                }
                else
                {
                    switch (key)
                    {
                        case "BANDWIDTH": case "AVERAGE-BANDWIDTH": case "CODECS": case "RESOLUTION": case "FRAME-RATE":
                        case "VIDEO-RANGE": case "TYPE": case "LANGUAGE": case "DEFAULT": case "AUTOSELECT": case "FORCED":
                        case "CHANNELS": case "INSTREAM-ID": case "CLOSED-CAPTIONS": case "BYTERANGE": break;
                        default: continue;
                    }
                    Require(value.Length <= 256 && Regex.IsMatch(value, @"^[A-Za-z0-9._,@ /-]+$"));
                }
                list.Add(key + "=" + (quoted ? "\"" + value + "\"" : value));
            }
            Require(tag != "#EXT-X-MAP:" || keys.Contains("URI"));
            return tag + String.Join(",", list);
        }
        byte[] Rewrite(Resource item, string text)
        {
            var result = new StringBuilder("#EXTM3U\n");
            var groups = new Dictionary<string,string>(StringComparer.Ordinal);
            bool variant = false, segment = false, hasMap = false, target = false;
            int variants = 0, segments = 0, track = 0, count = 0;
            using (var reader = new StringReader(text))
            {
                Require(reader.ReadLine() == "#EXTM3U");
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    Require(++count <= 65536 && line.Length <= 16384 && !line.Any(Char.IsControl));
                    line = line.Trim();
                    if (line.Length == 0) continue;
                    if (line[0] != '#')
                    {
                        Require(variant != segment);
                        if (variant) variants++; else segments++;
                        line = Child(item, line, variant ? Kind.Playlist : Kind.Segment, hasMap ? ".m4s" : ".ts");
                        segment = variant = false;
                    }
                    else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                    {
                        Require(!variant && !segment);
                        int comma = line.IndexOf(',');
                        if (comma > 0) line = line.Substring(0,comma);
                        Require(Regex.IsMatch(line, @"^#EXTINF:[0-9]{1,10}(\.[0-9]{0,16})?$"));
                        line += ",";
                        segment = true;
                    }
                    else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                    {
                        Require(!variant && !segment);
                        line = Attributes(item, "#EXT-X-STREAM-INF:", line, groups, 0);
                        variant = true;
                    }
                    else if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                        line = Attributes(item, "#EXT-X-MEDIA:", line, groups, ++track);
                    else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                    {
                        hasMap = true;
                        line = Attributes(item, "#EXT-X-MAP:", line, groups, 0);
                    }
                    else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) ||
                             line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal) ||
                             line.StartsWith("#EXT-X-DEFINE:", StringComparison.Ordinal) ||
                             line.StartsWith("#EXT-X-CONTENT-STEERING:", StringComparison.Ordinal))
                        Require(line == "#EXT-X-KEY:METHOD=NONE");
                    else if (Regex.IsMatch(line, @"^#EXT-X-TARGETDURATION:[0-9]{1,10}$")) target = true;
                    else if (!Regex.IsMatch(line, @"^#EXT-X-((VERSION|MEDIA-SEQUENCE|DISCONTINUITY-SEQUENCE):[0-9]{1,20}|BYTERANGE:[0-9]{1,20}(@[0-9]{1,20})?|DISCONTINUITY|INDEPENDENT-SEGMENTS|ENDLIST|GAP|PLAYLIST-TYPE:(VOD|EVENT)|PROGRAM-DATE-TIME:[0-9TZ.:+-]{1,48})$")) continue;
                    result.Append(line).Append('\n');
                    Require(result.Length <= MaxList*2);
                }
            }
            Require(!variant && !segment && ((variants > 0 && segments == 0) || (variants == 0 && segments > 0 && target)));
            return Utf8.GetBytes(result.ToString());
        }
        void SendList(Client c, Resource item, Stream source, byte[] buffer, int size, bool head, RangeItemHeaderValue range,long expected)
        {
            byte[] bytes;
            using (var input = new MemoryStream())
            {
                input.Write(buffer, 0, size);
                int n;
                while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    Require(input.Length + n <= MaxList);
                    input.Write(buffer, 0, n);
                }
                if(expected>=0 && input.Length!=expected)throw new IOException("Manifest truncated");
                bytes = Rewrite(item, Utf8.GetString(input.GetBuffer(), 0, (int)input.Length));
            }
            long from = 0, to = bytes.Length-1;
            string span = null;
            if (range != null)
            {
                from = range.From ?? Math.Max(0, bytes.Length - range.To.Value);
                if (range.From.HasValue && range.To.HasValue) to = Math.Min(to, range.To.Value);
                if (from > to) { Error(c, 416, "bytes */" + bytes.Length.ToString(Inv)); return; }
                span = String.Format(Inv, "bytes {0}-{1}/{2}", from, to, bytes.Length);
            }
            Reply(c, range == null ? 200 : 206, "application/vnd.apple.mpegurl", to-from+1, true, span);
            if (!head) c.Stream.Write(bytes, (int)from, (int)(to-from+1));
        }
        public void Dispose()
        {
            Client[] snapshot;
            KeyValuePair<string,ServicePoint>[] groups;
            lock (sync)
            {
                if (closed) return;
                closed = true;
                resources.Clear(); children.Clear(); oldest.Clear();
                snapshot = clients.ToArray();
                groups = pools.ToArray();
                pools.Clear();
            }
            listener.Stop();
            monitor.Dispose();
            foreach (var c in snapshot) c.Cancel();
            foreach (var pair in groups) pair.Value.CloseConnectionGroup(pair.Key);
        }
    }
}
