// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Aurora
{
    enum NeuralSetting { Unknown, Off, On }

    struct NeuralConfig
    {
        public NeuralSetting Value;
        long stamp;
        public static NeuralConfig Read(string path)
        {
            try
            {
                long before=File.GetLastWriteTimeUtc(path).Ticks;
                string text=File.ReadAllText(path);
                long after=File.GetLastWriteTimeUtc(path).Ticks;
                var matches=Regex.Matches(text,@"(?m)^[ \t]*NeuralUplift[ \t]*=([^\r\n]*)");
                string value=matches.Count==1?matches[0].Groups[1].Value.Trim():"";
                if(before==after && (value=="0" || value=="1"))
                    return new NeuralConfig {Value=value=="1" ? NeuralSetting.On : NeuralSetting.Off,stamp=after};
            }
            catch(IOException){}
            catch(UnauthorizedAccessException){}
            return new NeuralConfig();
        }
        public bool Same(NeuralConfig other) {return Value==other.Value && stamp==other.stamp;}
    }

    // Bound the *working* pixel rate separately from the actual swapchain and source.
    static class NeuralPolicy
    {
        public static bool Enabled()
        {
            return NeuralConfig.Read(Path.Combine(PrivateImport.Dlss,"ReShade.ini")).Value==NeuralSetting.On;
        }
        public static bool Safe(Source s)
        {
            return s.Ready && !s.Hdr && !s.Interlaced && !s.ColorUncertain && !s.PreservePrecision &&
                s.EffectiveFps>0 && s.EffectiveFps<=40 && s.Pixels<=3840L*2160;
        }
        public static bool Wants(Preferences p,Source s,Surface d,Limits limits)
        {
            if(p.NeuralMode==0 || !Safe(s) || p.Scene==Scene.Original || p.Motion>0 || p.TrueHdr ||
                p.Manual==1 || limits.NoBoost || d.Hdr) return false;
            if(p.NeuralMode==2)return true;
            if(p.ManualShader!=0)return false;
            return (p.Scene==Scene.Film || p.Scene==Scene.Auto && s.Kind==PictureKind.Natural) &&
                s.EffectiveFps<=30.1 && s.Pixels<=1920L*1080 && EnhancementPolicy.Factor(s,d,p,limits)>=1.3;
        }
        public static int LoadLimit(Preferences p)
        {
            return p.NeuralLoad==1?100:p.NeuralLoad==2?50:75;
        }
        public static int Budget(Source s,Surface d,Preferences p)
        {
            double width=Math.Max(1,d.Width),height=Math.Max(1,d.Height);
            double factor=Math.Sqrt(2560.0*1440*24/(width*height*Math.Max(24,s.EffectiveFps)));
            if(p.Ceiling>0)factor=Math.Min(factor,p.Ceiling/Math.Min(width,height));
            if(p.Manual>0)factor=Math.Min(factor,p.Manual*Math.Max(s.DisplayW/width,s.DisplayH/height));
            // Balanced keeps at least the decoded dimensions when the existing safety cap allows it.
            int limit=LoadLimit(p);
            if(p.NeuralLoad==0)
            {
                // Keep the balanced working surface near 1080p on UHD displays.
                limit=Math.Min(limit,Math.Max(50,(int)Math.Round(108000/Math.Min(width,height))));
                limit=Math.Max(limit,Math.Min(100,(int)Math.Ceiling(100*Math.Max(s.DisplayW/width,s.DisplayH/height))));
            }
            return Math.Min(limit,Math.Max(1,(int)Math.Round(100*factor)));
        }
    }

    // Append-only evidence since a known boundary. File identity plus bounded
    // head/tail witnesses detect a replaced or rewritten log, not just a timestamp.
    // After a discontinuity we deliberately wait for an additional complete line.
    sealed class NeuralLog
    {
        [StructLayout(LayoutKind.Sequential)]
        struct FileInfo
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation,Access,Write;
            public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow;
            public bool Same(FileInfo v)
            { return Volume==v.Volume && IndexHigh==v.IndexHigh && IndexLow==v.IndexLow; }
            static ulong AsTime(System.Runtime.InteropServices.ComTypes.FILETIME t)
            { return ((ulong)(uint)t.dwHighDateTime<<32)|(uint)t.dwLowDateTime; }
            public bool NewSince(long boundary)
            { return AsTime(Creation)>=(ulong)boundary && AsTime(Write)>=(ulong)boundary; }
        }
        [DllImport("kernel32.dll",SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfo info);

        const int Witness=256, MaxRead=512000, MaxLine=16384;
        readonly string path;
        // 0 unknown (e.g. failed read), 1 absent, 2 known open generation.
        int cursor;
        bool fromNew,discard;
        FileInfo identity;
        long offset,creationFloor;
        byte[] head=new byte[0],tail=new byte[0];
        readonly List<byte> line=new List<byte>();
        public NeuralLog(string path) {this.path=path;}
        FileStream Open()
        { return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete); }
        static FileInfo Identity(FileStream f)
        {
            FileInfo info;
            if(!GetFileInformationByHandle(f.SafeFileHandle,out info))throw new IOException("Unable to identify neural log");
            return info;
        }
        static byte[] Bytes(FileStream f,long position,int count)
        {
            var bytes=new byte[count];
            f.Position=position;
            for(int n=0;n<count;)
            {
                int read=f.Read(bytes,n,count-n);
                if(read==0)throw new IOException("Neural log changed during read");
                n+=read;
            }
            return bytes;
        }
        static bool Same(byte[] a,byte[] b)
        {
            if(a.Length!=b.Length)return false;
            for(int i=0;i<a.Length;i++)if(a[i]!=b[i])return false;
            return true;
        }
        void Witnesses(FileStream f)
        {
            int size=(int)Math.Min(offset,Witness);
            head=Bytes(f,0,size);
            tail=Bytes(f,offset-size,size);
        }
        void SetBoundary(FileStream f,FileInfo id,bool atEnd)
        {
            cursor=2;fromNew=false;identity=id;line.Clear();
            offset=atEnd?f.Length:0;
            Witnesses(f);
            discard=tail.Length!=0 && tail[tail.Length-1]!=10;
        }
        void Lost(int state,bool allowNew)
        { cursor=state;fromNew=allowNew;line.Clear();discard=false; }
        public void Boundary(bool allowNew)
        {
            creationFloor=DateTime.UtcNow.ToFileTimeUtc();
            try {using(var f=Open())SetBoundary(f,Identity(f),true);}
            catch(FileNotFoundException){Lost(1,allowNew);}
            catch(DirectoryNotFoundException){Lost(1,allowNew);}
            catch(IOException){Lost(0,false);}
            catch(UnauthorizedAccessException){Lost(0,false);}
        }
        public string Read(out bool confirmed,out bool reset)
        {
            confirmed=reset=false;
            try
            {
                using(var f=Open())
                {
                    var id=Identity(f);
                    if(cursor!=2)
                    {
                        if(cursor==1 && fromNew && id.NewSince(creationFloor))SetBoundary(f,id,false);
                        else {SetBoundary(f,id,true);reset=true;return "等待新日志求值";}
                    }
                    else if(!id.Same(identity) || f.Length<offset ||
                            !Same(head,Bytes(f,0,head.Length)) || !Same(tail,Bytes(f,offset-tail.Length,tail.Length)))
                    {
                        SetBoundary(f,id,true);reset=true;return "日志已更新，等待新求值";
                    }
                    long end=f.Length;
                    if(end<offset)throw new IOException("Neural log truncated during read");
                    long previousOffset=offset;
                    if(end-offset>MaxRead)
                    {
                        // Cap work without allowing a partial line at the arbitrary cut.
                        offset=end-MaxRead;line.Clear();discard=true;
                    }
                    string result=null;
                    var bytes=Bytes(f,offset,(int)(end-offset));
                    // A rename can replace a file while our original handle stays valid.
                    // Do not accept that handle's evidence as belonging to the new path.
                    using(var verify=Open())
                    {
                        var current=Identity(verify);
                        if(!current.Same(id) || verify.Length<end ||
                           !Same(head,Bytes(verify,0,head.Length)) ||
                           !Same(tail,Bytes(verify,previousOffset-tail.Length,tail.Length)))
                        {SetBoundary(verify,current,true);reset=true;return "日志已更新，等待新求值";}
                        int check=Math.Min(bytes.Length,Witness);
                        var suffix=new byte[check];
                        Array.Copy(bytes,bytes.Length-check,suffix,0,check);
                        if(!Same(suffix,Bytes(verify,end-check,check)))
                        {SetBoundary(verify,current,true);reset=true;return "日志已更新，等待新求值";}
                    }
                    foreach(byte b in bytes)
                    {
                        if(b==10)
                        {
                            if(!discard)
                            {
                                bool ok;
                                string evidence=NeuralRun.Evidence(Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r'),out ok);
                                if(ok) {confirmed=true;result=evidence;}
                                else if(!confirmed && evidence!=null)result=evidence;
                            }
                            line.Clear();discard=false;
                        }
                        else if(!discard)
                        {
                            if(line.Count==MaxLine){line.Clear();discard=true;}
                            else line.Add(b);
                        }
                    }
                    offset=end;Witnesses(f);
                    return result;
                }
            }
            catch(FileNotFoundException){Lost(1,cursor==1 && fromNew);}
            catch(DirectoryNotFoundException){Lost(1,cursor==1 && fromNew);}
            catch(IOException){Lost(0,false);}
            catch(UnauthorizedAccessException){Lost(0,false);}
            confirmed=false;reset=true;
            return "等待可读的新日志";
        }
    }

    // Only the managed, imported copy is ever touched. A per-child lease prevents
    // two sessions from racing the same configuration and log files.
    sealed class NeuralRun:IDisposable
    {
        static bool active;
        readonly string config,ini;
        readonly NeuralLog log;
        readonly Func<double> time;
        NeuralConfig observed;
        double pendingSince;
        string before,written,iniBefore,iniWritten;
        public readonly string StyleName;
        readonly Preferences selected;
        public bool SameLook(Preferences next)
        {
            return selected!=null && next!=null && selected.NeuralStyle==next.NeuralStyle &&
                selected.NeuralLoad==next.NeuralLoad &&
                (selected.NeuralStyle!=4 || System.Linq.Enumerable.SequenceEqual(selected.NeuralValues,next.NeuralValues));
        }
        public readonly int Percent;
        public bool Verified {get;private set;}
        public bool Disabled {get{return observed.Value==NeuralSetting.Off;}}
        // The real log reports intermittent counts (e.g. 1, 60, 600).
        // Renew the wait after an observed re-enable, not after every poll or read failure.
        public bool ConfirmationTimedOut {get{return !Verified && time()-pendingSince>=45;}}
        public string State="等待神经渲染实测";
        public static string Evidence(string line,out bool confirmed)
        {
            var m=Regex.Match(line,@"inline feature 18 evaluation succeeded \(count=([1-9]\d*), NR input ([1-9]\d*x[1-9]\d*).*?output ([1-9]\d*x[1-9]\d*)[^\r\n]*\)[ \t]*$");
            confirmed=m.Success;
            if(!confirmed)return line.Contains("feature 18 created")?"已建 Feature 18，等待求值":null;
            return "Feature 18 已求值 · "+m.Groups[2].Value+" · 记录 "+m.Groups[1].Value+" 帧";
        }
        public NeuralRun(int percent,Preferences p):this(percent,PrivateImport.Dlss,null,p){}
        // The explicit directory/clock are a test seam; production always uses the imported copy.
        internal NeuralRun(int percent,string directory,Func<double> now,Preferences tuning=null)
        {
            if(active)throw new IOException("请先切回标准内核，再更换独立会话");
            if(percent<50 || percent>100)throw new IOException("工作尺寸超出神经增强预算");
            Percent=percent;
            var clock=Stopwatch.StartNew();
            time=now ?? (()=>clock.Elapsed.TotalSeconds);
            ini=Path.Combine(directory,"ReShade.ini");
            config=Path.Combine(directory,"dlss5-feed.cfg");
            log=new NeuralLog(Path.Combine(directory,"ReShade.log"));
            string old=File.ReadAllText(ini);
            string safe=Regex.Replace(old,@"(?m)^PresetPath=[^\r\n]*",@"PresetPath=.\ReShadePreset.ini");
            safe=Regex.Replace(safe,@"(?m)^IntermediateCachePath=[^\r\n]*",@"IntermediateCachePath=.\cache");
            selected=tuning==null?null:tuning.Copy();
            StyleName=NeuralStyles.Names[tuning==null?0:tuning.NeuralStyle];
            iniBefore=safe;
            iniWritten=NeuralStyles.Apply(safe,tuning);
            before=File.ReadAllText(config);
            if(!Regex.IsMatch(before,@"(?m)^work_resolution=\d+ *\r?$"))throw new IOException("扩展工作比例字段缺失");
            written=Regex.Replace(before,@"(?m)^work_resolution=\d+ *","work_resolution="+Percent);
            NeuralStyles.WriteManaged(ini,old,iniWritten);
            try {NeuralStyles.WriteManaged(config,before,written);}
            catch {Restore(ini,iniBefore,iniWritten);throw;}
            observed=NeuralConfig.Read(ini);
            // This runs before Process.Start. Old complete or partial lines are excluded.
            log.Boundary(observed.Value==NeuralSetting.On);
            pendingSince=time();
            active=true;
        }
        void Invalidate(bool reenabled)
        {
            if(Verified || reenabled)pendingSince=time();
            Verified=false;
        }
        void SettingChanged(NeuralConfig current)
        {
            Invalidate(observed.Value==NeuralSetting.Off && current.Value==NeuralSetting.On);
            observed=current;
            log.Boundary(false);
            State=Disabled?"神经增强已关闭 · F6 可开启":
                observed.Value==NeuralSetting.Unknown?"神经增强配置未知 · 求值未确认":"等待本次开启的新求值";
        }
        public void Poll()
        {
            var current=NeuralConfig.Read(ini);
            // Even if the flag is still on, a changed configuration may conceal a
            // rapid off/on; old evidence cannot be promoted to the new observation.
            if(!observed.Same(current) || current.Value!=NeuralSetting.On)
            {SettingChanged(current);return;}
            bool ok,reset;
            string info=log.Read(out ok,out reset);
            if(reset)Invalidate(false);
            var after=NeuralConfig.Read(ini);
            if(!current.Same(after)){SettingChanged(after);return;}
            if(ok)
            {
                Verified=true;
                State="最近日志确认 · "+info+" · 工作比例 "+Percent+"%";
            }
            else if(!Verified)State=(info ?? "等待本次开启的新求值")+" · 工作比例 "+Percent+"%";
            // This is the latest successful log observation, not real-time proof
            // for every frame or unobserved in-memory toggles between samples.
        }
        static void Restore(string path,string original,string applied)
        {
            try
            {
                if(original==applied || !File.Exists(path))return;
                string current=File.ReadAllText(path);
                string restore=path.EndsWith(".ini")?NeuralStyles.Revert(original,applied,current):
                    current==applied?original:current;
                if(restore!=current && File.ReadAllText(path)==current)Files.Write(path,restore);
            }
            catch(IOException){System.Diagnostics.Trace.TraceWarning("Unable to restore managed feed configuration");}
            catch(UnauthorizedAccessException){System.Diagnostics.Trace.TraceWarning("Managed configuration is read-only");}
        }
        public void Dispose()
        {
            try{Restore(config,before,written);Restore(ini,iniBefore,iniWritten);}
            finally{active=false;}
        }
    }
}
