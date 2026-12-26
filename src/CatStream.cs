// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Aurora
{
    // The protocol is data only. No command-line options or arbitrary headers are accepted.
    // A stream belongs to the active playback session, never to the library or diagnostics.
    sealed class CatStream
    {
        [ScriptIgnore] public string Url { get; private set; }
        [ScriptIgnore] public string Referrer { get; private set; }
        [ScriptIgnore] public string Origin { get; private set; }
        [ScriptIgnore] public string WebUrl { get; private set; }
        [ScriptIgnore] public string UserAgent { get; private set; }
        [ScriptIgnore] public string Cookie { get; private set; }
        [ScriptIgnore] public string EngineHint { get; private set; }
        [ScriptIgnore] public string Title { get; private set; }
        [ScriptIgnore] public string Quality { get; private set; }
        [ScriptIgnore] public bool IsAudio { get; private set; }
        [ScriptIgnore] public CatStream AudioStream { get; private set; }
        [ScriptIgnore] public string Audio { get { return AudioStream == null ? "" : AudioStream.Url; } }

        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        const int MaxUri = 16384;
        const string Invalid = "网络地址或猫抓模板无效，请检查链接、编码和请求头。";

        CatStream() { }

        public override string ToString() { return IsAudio ? "网络音轨" : "网络影片"; }

        public static CatStream Parse(string text)
        {
            try { return Read(text); }
            // Never include the input or third-party exception in a UI error.
            catch (FormatException) { throw new FormatException(Invalid); }
            catch (ArgumentException) { throw new FormatException(Invalid); }
        }

        public static bool TryParse(string text, out CatStream result)
        {
            try { result = Parse(text); return true; }
            catch (FormatException) { result = null; return false; }
        }

        static bool Starts(string value, string prefix)
        {
            return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        static bool HttpPrefix(string value)
        {
            return Starts(value, "https://") || Starts(value, "http://");
        }

        // Syntax only. The transport checks DNS, destination addresses, redirects and subresources.
        // Store the input exactly, including '+' and encoded delimiters in signed media URLs.
        internal static bool Http(string value, out Uri uri)
        {
            uri = null;
            if (String.IsNullOrEmpty(value) || value.Length > MaxUri || !HttpPrefix(value) ||
                value.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c) || c == '\\' || c == '"') ||
                Regex.IsMatch(value, "%0[AaDd0]")) return false;
            int start = value.IndexOf("://", StringComparison.Ordinal) + 3;
            int end = value.IndexOfAny(new[] {'/', '?', '#'}, start);
            string authority = value.Substring(start, (end < 0 ? value.Length : end) - start);
            if (authority.Length == 0 || authority.IndexOfAny(new[] {'@','%'}) >= 0 ||
                !Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.UserInfo.Length != 0 ||
                uri.Host.Length == 0 || uri.Port < 1 || uri.HostNameType == UriHostNameType.Unknown ||
                uri.HostNameType == UriHostNameType.Basic) return false;
            return true;
        }

        static Uri Address(string text)
        {
            Uri uri;
            if (!Http(text, out uri)) throw new FormatException(Invalid);
            return uri;
        }

        public bool SameOrigin(string url)
        {
            Uri other;
            if (!Http(url, out other)) return false;
            Uri own = Address(Url);
            return own.Scheme == other.Scheme && own.Port == other.Port &&
                   String.Equals(own.IdnHost, other.IdnHost, StringComparison.OrdinalIgnoreCase);
        }

        static string Header(string text, int maximum)
        {
            if (text.Length > maximum || text.Any(c => c < ' ' || c > '~')) throw new FormatException(Invalid);
            return text.Trim();
        }

        static CatStream Create(string url, string referer, string web, string ua, string cookie,
                                string title, string engine, string quality)
        {
            Uri media = Address(url);
            // Browser fragments are local navigation. They must not reach the media server.
            int fragment = url.IndexOf('#');
            if (fragment >= 0) url = url.Substring(0,fragment);
            if (web != "") Address(web);
            if (title.Length > 1024 || title.Any(Char.IsControl)) throw new FormatException(Invalid);
            var item = new CatStream {
                Url = url, Referrer = "", Origin = "", WebUrl = web, UserAgent = Header(ua, 1024),
                Cookie = Header(cookie, 8192), Title = title.Trim(), EngineHint = engine, Quality = quality
            };
            if (referer != "" || web != "")
            {
                Uri source = Address(referer != "" ? referer : web);
                item.Origin = source.GetLeftPart(UriPartial.Authority);
                // A web page can carry authentication in its query. Never reuse it on another origin.
                item.Referrer = source.GetLeftPart(referer != "" && item.SameOrigin(referer)
                                                    ? UriPartial.Query : UriPartial.Path);
            }
            item.IsAudio = Regex.IsMatch(media.AbsolutePath, @"(?:[-_]302[0-9]{2}\.m4s|\.(?:m4a|aac|mp3|flac|ogg|opus|wav|weba))$",
                                          RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                           media.Query.TrimStart('?').Split('&').Any(part => Regex.IsMatch(
                               Uri.UnescapeDataString(part), @"^mime=audio(?:/|$)",
                               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            return item;
        }

        public CatStream WithAudio(CatStream audio)
        {
            if (audio != null && (IsAudio || audio.AudioStream != null || audio.Url == Url)) throw new FormatException(Invalid);
            var pair = (CatStream)MemberwiseClone();
            pair.AudioStream = audio;
            return pair;
        }

        public CatStream WithAudio(string url)
        {
            return WithAudio(String.IsNullOrEmpty(url) ? null :
                Create(url, Referrer, WebUrl, UserAgent, SameOrigin(url) ? Cookie : "", Title, EngineHint, "分离音轨"));
        }

        // A page extractor cannot direct the capture Cookie to a URL of its choosing,
        // even on the same server. Only the exact captured URL can retain it.
        internal CatStream Candidate(string url, string referer, string ua, string quality)
        {
            return Create(url, referer, WebUrl, ua, Url == url ? Cookie : "", Title, EngineHint, quality);
        }

        static string Decode(string value)
        {
            if (value.Length > 24576 || value.Any(c => Char.IsControl(c))) throw new FormatException(Invalid);
            value = value.Replace(' ', '+').Replace('-', '+').Replace('_', '/');
            int rem = value.Length % 4;
            if (rem == 1) throw new FormatException(Invalid);
            if (rem != 0) value = value.PadRight(value.Length + 4 - rem, '=');
            return Utf8.GetString(Convert.FromBase64String(value));
        }

        static string Engine(string value)
        {
            switch (value.ToLowerInvariant())
            {
                case "1": case "lite": case "mpv.lite": case "mpv-lite": case "default": return "lite";
                case "2": case "dlss": case "dlss5": case "mpv-dlss5": case "mpv_dlss5": return "dlss5";
                default: return "";
            }
        }

        static string Field(string key)
        {
            switch (key.ToLowerInvariant())
            {
                case "u": case "url": return "url";
                case "a": case "audio": case "audiourl": return "audio";
                case "r": case "referer": case "referrer": return "ref";
                case "w": case "weburl": return "web";
                case "t": case "title": return "title";
                case "ua": return "ua";
                case "c": case "cookie": return "cookie";
                case "e": case "engine": case "player": return "engine";
                default: return "";
            }
        }

        static CatStream Read(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 131072) throw new FormatException(Invalid);
            text = text.Trim();
            if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
                text = text.Substring(1, text.Length - 2);
            if (text.Any(Char.IsControl)) throw new FormatException(Invalid);
            if (Starts(text, "mpv:"))
            {
                text = text.Substring(4).TrimStart('/');
                if (Starts(text, "https//")) text = "https://" + text.Substring(7);
                else if (Starts(text, "http//")) text = "http://" + text.Substring(6);
                else if (Starts(text, "http%3a") || Starts(text, "https%3a")) text = Uri.UnescapeDataString(text);
                else if (!HttpPrefix(text)) return Template(text);
            }
            return Create(text, "", "", "", "", "", "", "直链");
        }

        static CatStream Template(string body)
        {
            // Deliberately avoid form decoding: '+' is part of standard base64.
            int split = body.IndexOf('?');
            string route = split < 0 ? body : body.Substring(0, split);
            int path = route.IndexOf('/');
            string action = (path < 0 ? route : route.Substring(0, path)).ToLowerInvariant();
            if ((action != "play" && action != "dlss5") || body.Contains("#")) throw new FormatException(Invalid);
            var values = new Dictionary<string,string>();
            if (path >= 0 && path + 1 < route.Length)
                values.Add("url", Decode(Uri.UnescapeDataString(route.Substring(path + 1))));
            string[] parts = split < 0 ? new string[0] : body.Substring(split + 1).Split('&');
            if (parts.Length > 48) throw new FormatException(Invalid);
            foreach (string part in parts)
            {
                if (part.Length == 0) continue;
                int separator = part.IndexOf('=');
                if (separator <= 0) throw new FormatException(Invalid);
                string field = Field(Uri.UnescapeDataString(part.Substring(0, separator)));
                if (field == "") continue;
                if (values.ContainsKey(field)) throw new FormatException(Invalid);
                string value = Uri.UnescapeDataString(part.Substring(separator + 1));
                if (field == "engine")
                {
                    string hint = Engine(value);
                    if (hint == "" && value != "")
                    {
                        hint = Engine(Decode(value));
                        if (hint == "") throw new FormatException(Invalid);
                    }
                    value = hint;
                }
                else if (!((field == "url" || field == "audio" || field == "ref" || field == "web") && HttpPrefix(value)))
                    value = Decode(value);
                values.Add(field, value);
            }
            Func<string,string> get = k => values.ContainsKey(k) ? values[k] : "";
            string engine = get("engine");
            if (engine == "" && action == "dlss5") engine = "dlss5";
            var result = Create(get("url"), get("ref"), get("web"), get("ua"), get("cookie"),
                                get("title"), engine, "猫抓直链");
            return get("audio") == "" ? result : result.WithAudio(get("audio"));
        }
    }
}
