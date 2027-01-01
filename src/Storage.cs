// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Aurora
{
    using Map = Dictionary<string,object>;
    static class Json
    {
        public static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        public static JavaScriptSerializer New() { return new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024, RecursionLimit = 60 }; }
        public static string Encode(object o) { return New().Serialize(o); }
        public static T Decode<T>(string s) { return New().Deserialize<T>(s); }
        public static object Value(this Map map, string key)
        {
            object result;
            return map != null && map.TryGetValue(key, out result) ? result : null;
        }
        public static Map Obj(this Map map, string key) { return map.Value(key) as Map; }
        public static IEnumerable<object> Seq(this Map map, string key)
        {
            var list = map.Value(key) as System.Collections.IList;
            return list == null ? Enumerable.Empty<object>() : list.Cast<object>();
        }
        public static string Str(this Map map, string key, string fallback = "")
        {
            var value = map.Value(key);
            return value == null ? fallback : Convert.ToString(value, Invariant);
        }
        public static double Num(this Map map, string key, double fallback = 0)
        {
            object raw=map.Value(key);
            if(raw==null)return fallback;
            if(raw is int)return (int)raw;
            if(raw is long)return (long)raw;
            if(raw is decimal)return (double)(decimal)raw;
            if(raw is double)
            {
                double n=(double)raw;
                return Double.IsNaN(n) || Double.IsInfinity(n)?fallback:n;
            }
            double result;
            return Double.TryParse(Convert.ToString(raw,Invariant), NumberStyles.Float, Invariant, out result)
                && !Double.IsNaN(result) && !Double.IsInfinity(result) ? result : fallback;
        }
        public static int Int(this Map map, string key, int fallback = 0) { return (int)map.Num(key, fallback); }
        public static bool Yes(this Map map, string key)
        {
            object raw=map.Value(key);
            if(raw==null)return false;
            if(raw is bool)return (bool)raw;
            string v=Convert.ToString(raw,Invariant);
            return v == "yes" || v == "1" || String.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }
        public static string Format(double n) { return n.ToString("0.######", Invariant); }
    }

    static class Files
    {
        public static readonly Encoding Utf8 = new UTF8Encoding(false);
        public static readonly string Base = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        public static readonly string Assets = Path.Combine(Base, "assets");
        public static readonly string Shaders = Path.Combine(Assets, "shaders");
        public static readonly string Data = Path.Combine(Base, "data");
        public static readonly string Runtime = Path.Combine(Base, "runtime");
        public static readonly string Private = Path.Combine(Runtime, "private");
        public static readonly string Config = Path.Combine(Data, "mpv");
        public static readonly string Cache = Path.Combine(Data, "cache");
        public static readonly string StatePath = Path.Combine(Data, "settings.json");
        public static string Sha(Stream stream)
        {
            using (var h = SHA256.Create())
                return BitConverter.ToString(h.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        public static string Sha(string file) { using (var stream = File.OpenRead(file)) return Sha(stream); }
        public static string Key(string value)
        {
            using (var s = new MemoryStream(Utf8.GetBytes(value))) return Sha(s).Substring(0, 28);
        }
        public static void Write(string file, string value, bool backup = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] data = Utf8.GetBytes(value);
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(file)) File.Replace(temp, file, backup ? file + ".bak" : null);
                else File.Move(temp, file);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        public static string Clock(double seconds)
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, Math.Min(1e8, seconds)));
            return (t.TotalHours >= 1 ? ((int)t.TotalHours) + ":" : "") + t.Minutes.ToString("00") + ":" + t.Seconds.ToString("00");
        }
        [System.Runtime.InteropServices.DllImport("shlwapi.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int StrCmpLogicalW(string a,string b);
        internal static int NaturalOrder(string a,string b)
        {
            int c=StrCmpLogicalW(a,b);
            return c!=0?c:StringComparer.OrdinalIgnoreCase.Compare(a,b);
        }
        internal static string[] Nearby(string path)
        {
            if(String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !File.Exists(path))return new string[0];
            try
            {
                string folder=Path.GetDirectoryName(path);
                if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)return new[]{path};
                var items=new List<string>();
                foreach(string item in Directory.EnumerateFiles(folder).Where(Video))
                {
                    try {if((File.GetAttributes(item)&FileAttributes.ReparsePoint)==0)items.Add(item);}
                    catch(IOException){continue;}
                    catch(UnauthorizedAccessException){continue;}
                }
                items.Sort((a,b)=>NaturalOrder(Path.GetFileName(a),Path.GetFileName(b)));
                return items.ToArray();
            }
            catch(IOException){return new[]{path};}
            catch(UnauthorizedAccessException){return new[]{path};}
            catch(ArgumentException){return new[]{path};}
        }
        internal static string SiblingVideo(string path,int direction)
        {
            var items=Nearby(path);
            int index=Array.FindIndex(items,x=>String.Equals(x,path,StringComparison.OrdinalIgnoreCase));
            int next=index+direction;
            return index>=0 && next>=0 && next<items.Length ? items[next] : null;
        }
        internal static bool Subtitle(string path)
        {
            return new[]{".srt",".ass",".ssa",".vtt",".sup",".sub",".idx",".smi",".lrc"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
        }
        internal static bool Audio(string path)
        {
            return new[]{".m4a",".aac",".mp3",".wav",".ac3",".eac3",".dts",".flac",".opus",".ogg",".mka",".weba",".wma",".alac"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
        }
        public static bool Video(string path)
        {
            return !String.IsNullOrWhiteSpace(path) && !path.Contains("://") &&
                new[] { ".mkv",".mp4",".webm",".m4v",".avi",".mov",".flv",".ts",".m2ts",".mts",".wmv",
                ".mpg",".mpeg",".vob",".rmvb",".asf",".3gp",".ogv",".mxf",".divx",".f4v",".y4m",".m2v",".mpe",".m2t",".ogm",".3g2",".h264",".h265",".hevc",".h26x",".rm",".m1v",".av1",".ivf",".ogx" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        }
        public static bool Same(string a, string b)
        {
            return !String.IsNullOrEmpty(a) && !String.IsNullOrEmpty(b) &&
                String.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        public static bool Within(string parent, string candidate)
        {
            return Path.GetFullPath(candidate).StartsWith(Path.GetFullPath(parent).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }
        public static string Brief(Exception ex)
        {
            var msg = ex.GetBaseException().Message;
            return msg.Length > 220 ? msg.Substring(0, 220) + "…" : msg;
        }
    }

    public sealed class Film
    {
        [ScriptIgnore] internal NetworkMedia Network { get; set; }
        [ScriptIgnore] internal string ResumeId { get; set; }
        public string Path { get; set; }
        public double Position { get; set; }
        public double Duration { get; set; }
        public bool Watched { get; set; }
        public bool Favorite { get; set; }
        public long Viewed { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        public double Fps { get; set; }
        public Preferences Custom { get; set; }
        public string Audio { get; set; }
        public string Subtitle { get; set; }
        public double SubDelay { get; set; }
        public bool SubHidden {get;set;}
        public double? SubScale {get;set;}
        public double? SubPosition {get;set;}
        public string Secondary {get;set;}
        public double SecondaryDelay {get;set;}
        public bool SecondaryHidden {get;set;}
        public double AudioDelay { get; set; }
        public List<string> ExtraSubs { get; set; }
        public List<string> ExtraAudio { get; set; }
        public Film() { ExtraAudio = new List<string>(); ExtraSubs = new List<string>(); }
        public double Resume() { return Position >= 2 && (Duration <= 0 || Position < Duration - 3) ? Position : 0; }
        public string Title() { return Network==null ? System.IO.Path.GetFileNameWithoutExtension(Path) : "网络视频"; }
        public string Detail()
        {
            return System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant() +
               (W > 0 ? "   ·   " + W + " × " + H : "") +
               (Fps > 0 ? "   ·   " + Fps.ToString("0.##") + " fps" : "") +
               (Duration > 0 ? "   ·   " + Files.Clock(Duration) : "");
        }
    }

    public sealed partial class Library
    {
        public List<Film> Films { get; set; }
        public Preferences Defaults { get; set; }
        public Dictionary<string,Scene> DirectoryScenes { get; set; }
        public List<string> Walls { get; set; }
        public int Wall { get; set; }
        public bool Rotate { get; set; }
        public bool Mute { get; set; }
        public int BufferMode { get; set; }
        public bool AutoNext { get; set; }
        public bool SkipChapters { get; set; }
        public double Volume { get; set; }
        public double Speed { get; set; }
        public string LocalExe { get; set; }
        public Engine Engine { get; set; }
        public double WindowW { get; set; }
        public double WindowH { get; set; }
        public bool Maximized { get; set; }
        // Interface only; 0.5.1 ignores these fields. Theme: dark | light | system.
        // Accent: a Palette preset id or #RRGGBB. Folders: imported library roots.
        // WallView: library card shape, 0 still (16:9) or 1 poster (2:3).
        // Remaining: the player shows time left instead of the duration.
        public string Theme { get; set; }
        public string Accent { get; set; }
        public List<string> Folders { get; set; }
        public int WallView { get; set; }
        public bool Remaining { get; set; }
        public bool ReduceMotion { get; set; }

        public Library()
        {
            Films = new List<Film>();
            Defaults = new Preferences();
            DirectoryScenes=new Dictionary<string,Scene>();
            Walls = new List<string>();
            Folders = new List<string>();
            Volume = 60; Speed = 1;
            WindowW = 1190; WindowH = 770;
            AutoNext = true;
            Theme = "dark"; Accent = "aurora";
        }
        public Film Find(string path)
        {
            return Films.FirstOrDefault(f => String.Equals(path, f.Path, StringComparison.OrdinalIgnoreCase));
        }
        internal static string FolderKey(Film f)
        {
            if(f==null || f.Network!=null || String.IsNullOrEmpty(f.Path) || !Path.IsPathRooted(f.Path))return null;
            return (Path.GetDirectoryName(f.Path)??"").ToUpperInvariant();
        }
        internal int FolderChoice(Film film)
        {
            if(DirectoryScenes==null || DirectoryScenes.Count==0)return 0;
            Scene scene;
            var key=FolderKey(film);
            return !String.IsNullOrEmpty(key) && DirectoryScenes.TryGetValue(key,out scene) &&
                Enum.IsDefined(typeof(Scene),scene) ? 1+(int)scene : 0;
        }
        public Preferences For(Film film)
        {
            if(film!=null && film.Custom!=null)return film.Custom;
            int i=FolderChoice(film);
            if(i==0)return Defaults;
            var p=Defaults.Copy();
            p.Scene=(Scene)(i-1);p.ManualShader=0;
            return p;
        }
        public static Library Load(string file, out string note)
        {
            note = "";
            foreach (var candidate in new[] { file, file + ".bak" })
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    var state = Json.Decode<Library>(File.ReadAllText(candidate, Files.Utf8));
                    if (state == null || state.Films == null || state.Defaults == null || state.Walls == null)
                        throw new InvalidDataException("配置结构不完整");
                    state.Defaults.Normalize();
                    if(state.BufferMode<0 || state.BufferMode>2)state.BufferMode=0;
                    if(state.DirectoryScenes==null)state.DirectoryScenes=new Dictionary<string,Scene>();
                    state.Films = state.Films.Where(f => f != null && Files.Video(f.Path)).ToList();
                    foreach (var f in state.Films)
                    {
                        if (f.Custom != null) f.Custom.Normalize();
                        if(f.SubScale<.1 || f.SubScale>10) f.SubScale=null;
                        if(f.SubPosition<0 || f.SubPosition>150) f.SubPosition=null;
                        if (f.ExtraAudio == null) f.ExtraAudio = new List<string>();
                        if (f.ExtraSubs == null) f.ExtraSubs = new List<string>();
                    }
                    state.Walls = state.Walls.Where(w => !String.IsNullOrWhiteSpace(w)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    state.Wall = Math.Max(0, state.Wall) % (3 + state.Walls.Count);
                    state.Volume = Math.Min(100, Math.Max(0, state.Volume));
                    if (state.Speed < .25 || state.Speed > 3) state.Speed = 1;
                    if (!Enum.IsDefined(typeof(Engine), state.Engine)) state.Engine = Engine.Aurora;
                    state.Theme = Palette.NormalizeTheme(state.Theme);
                    state.Accent = Palette.Normalize(state.Accent);
                    state.Folders = (state.Folders ?? new List<string>())
                        .Where(x => !String.IsNullOrWhiteSpace(x) && Path.IsPathRooted(x) && x.IndexOf("://", StringComparison.Ordinal) < 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (state.WallView < 0 || state.WallView > 1) state.WallView = 0;
                    if (candidate != file) note = "配置损坏，已从上一次备份恢复";
                    return state;
                }
                catch (Exception ex)
                {
                    note = "配置读取失败，已保留异常文件。 " + Files.Brief(ex);
                    if (candidate == file)
                        File.Copy(file, file + ".unreadable-" + DateTime.UtcNow.Ticks, false);
                }
            }
            return new Library();
        }
        public void Save(string file)
        {
            var persistent=(Library)MemberwiseClone();
            persistent.Films=Films.Where(f=>f!=null && f.Network==null && Files.Video(f.Path)).ToList();
            Files.Write(file,Json.Encode(persistent),true);
        }
    }
}
