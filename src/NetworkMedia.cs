// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace Aurora
{
    using Map=Dictionary<string,object>;

    // One relay belongs to a film, not the child renderer. It must survive a two-player handoff.
    sealed class NetworkMedia : IDisposable
    {
        readonly StreamRelay relay;
        [ScriptIgnore] public string Video { get; private set; }
        [ScriptIgnore] public string Audio { get; private set; }
        [ScriptIgnore] public string Identity { get; private set; }
        public int Failure { get { return relay.LastFailure; } }
        public int TransferFailure { get { int code=relay.FaultFor(Video,true);return code>0?code:relay.FaultFor(Audio,true); } }
        public int ActiveFailure { get { int code=relay.FaultFor(Video,false);return code>0?code:relay.FaultFor(Audio,false); } }
        public bool Recovering { get { return relay.Recovering; } }
        public void ClearTransferFailure(){relay.ClearFault(Video);relay.ClearFault(Audio);}
        public bool Closed { get; private set; }
        public NetworkMedia(CatStream stream, StreamRelay transport)
        {
            relay=transport;
            try
            {
                Video=Register(stream);
                Identity=Files.Key(stream.Url);
                if (stream.AudioStream!=null) Audio=Register(stream.AudioStream);
            }
            catch { Dispose(); throw; }
        }
        public string Register(CatStream s)
        {
            return relay.Add(s.Url,s.Referrer,s.UserAgent,s.Cookie);
        }
        public static bool Loopback(string input)
        {
            Uri uri;
            return Uri.TryCreate(input,UriKind.Absolute,out uri) && uri.Scheme=="http" && uri.Host=="127.0.0.1" &&
                   uri.UserInfo=="" && uri.Query=="" && uri.Fragment=="" && uri.Port>0;
        }
        public static async Task SelectAudio(Mpv mpv,string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            if (!Loopback(path)) throw new IOException("分离音轨未经过本地转发");
            await mpv.Command("audio-add",path,"select","网络音轨");
            for(int i=0;i<38;i++)
            {
                var check=await mpv.Read("track-list","aid","audio-params");
                if (check.Seq("track-list").OfType<Map>().Any(t=>t.Str("type")=="audio" &&
                    t.Str("external-filename")==path && t.Yes("selected") && t.Int("id")==check.Int("aid")) &&
                    check.Obj("audio-params").Int("samplerate")>0) return;
                await Task.Delay(100);
            }
            throw new IOException("未确认分离音轨解码");
        }
        public async Task Attach(Mpv mpv,CatStream audio)
        {
            string url=Register(audio);
            var old=await mpv.Read("aid","track-list");
            Exception error=null;
            try
            {
                await SelectAudio(mpv,url);
                Audio=url;
            }
            catch(Exception e) { error=e; }
            if (error!=null)
            {
                var after=await mpv.Read("track-list");
                var failed=after.Seq("track-list").OfType<Map>().FirstOrDefault(t=>t.Str("external-filename")==url);
                if(failed!=null)await mpv.Command("audio-remove",failed.Int("id"));
                await mpv.Set("aid",old.Value("aid") ?? "auto");
                throw new IOException("网络音轨解码失败",error);
            }
        }
        public void Dispose() { if(!Closed){Closed=true;relay.Dispose();} }
    }

    // Only an opaque session-local identity and the time survive a change of film.
    // Persistent resume is explicit, keyed by a user-defined alias, never a media URL.
    public sealed class NetworkPosition
    {
        public string Id {get;set;}
        public double Seconds {get;set;}
        public double Duration {get;set;}
        public long Viewed {get;set;}
    }

    public sealed partial class Library
    {
        [ScriptIgnore] readonly Dictionary<string,NetworkPosition> memory=new Dictionary<string,NetworkPosition>();
        public List<NetworkPosition> NetworkPositions {get;set;}
        public string ResolverExe {get;set;}

        internal Film RemoteFilm(NetworkMedia media,string alias)
        {
            var film=new Film{Network=media,Custom=Defaults.Copy()};
            NetworkPosition previous=null;
            if (!String.IsNullOrWhiteSpace(alias))
            {
                film.ResumeId=Files.Key("aurora-video:"+alias.Trim());
                previous=(NetworkPositions??new List<NetworkPosition>()).FirstOrDefault(x=>x!=null && x.Id==film.ResumeId);
            }
            if (previous==null) memory.TryGetValue(media.Identity,out previous);
            if (previous!=null) {film.Position=previous.Seconds; film.Duration=previous.Duration;}
            return film;
        }
        internal void RememberNetwork(Film film)
        {
            var value=new NetworkPosition{Seconds=film.Position,Duration=film.Duration,Viewed=film.Viewed,Id=film.ResumeId};
            if (value.Duration<=0) return;
            if(memory.Count>=128 && !memory.ContainsKey(film.Network.Identity))
                memory.Remove(memory.OrderBy(x=>x.Value.Viewed).First().Key);
            memory[film.Network.Identity]=value;
            if (value.Id==null) return;
            if(NetworkPositions==null)NetworkPositions=new List<NetworkPosition>();
            NetworkPositions.RemoveAll(x=>x==null || x.Id==value.Id);
            if(value.Seconds>=2)NetworkPositions.Insert(0,value);
            if(NetworkPositions.Count>100)NetworkPositions.RemoveRange(100,NetworkPositions.Count-100);
        }
    }
}
