// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Aurora
{
    // stdin -> authenticated per-install pipe -> dispatcher. No URI is a process argument.
    sealed class CaptureInbox : IDisposable
    {
        static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        static readonly string Name="Aurora-Capture-"+Files.Key(Files.Base.ToUpperInvariant()+"|"+
            WindowsIdentity.GetCurrent().User.Value+"|"+Process.GetCurrentProcess().SessionId);
        const int Maximum=65536;
        readonly Action<string> receive;
        internal const string LocalPrefix="aurora-files-v1:";
        internal static string PackFiles(string[] args)
        {
            var files=args.Where(x=>PlaySequence.LocalPath(x) && (Files.Video(x) || Files.Audio(x) ||
                Files.Subtitle(x) || PlaySequence.IsList(x)) && File.Exists(x)).Select(Path.GetFullPath).ToArray();
            if(files.Length==0)return null;
            var payload=LocalPrefix+Json.Encode(files);
            return Utf8.GetByteCount(payload)<=Maximum?payload:null;
        }
        internal static string[] UnpackFiles(string text)
        {
            if(!text.StartsWith(LocalPrefix,StringComparison.Ordinal))throw new InvalidDataException();
            string[] files=Json.Decode<string[]>(text.Substring(LocalPrefix.Length));
            if(files==null || files.Length==0 || files.Any(f=>!PlaySequence.LocalPath(f) || !Path.IsPathRooted(f) ||
                !(Files.Video(f) || Files.Audio(f) || Files.Subtitle(f) || PlaySequence.IsList(f))))throw new InvalidDataException();
            return files;
        }
        volatile bool closed;
        NamedPipeServerStream current;
        [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int id);
        [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out int id);
        static bool SameInstall(int id)
        {
            using(var peer=Process.GetProcessById(id))
            using(var self=Process.GetCurrentProcess())
                return peer.SessionId==self.SessionId && Files.Same(peer.MainModule.FileName,self.MainModule.FileName);
        }
        internal static string ReadLine(Stream input,bool trustedPipe=false)
        {
            using(var timeout=new Timer(_=>input.Dispose(),null,8000,Timeout.Infinite))
            using(var buf=new MemoryStream())
            {
                var part=new byte[2048];
                while(buf.Length<=Maximum)
                {
                    int n=input.Read(part,0,part.Length);
                    if(n==0) break;
                    int end=Array.IndexOf(part,(byte)10,0,n);
                    buf.Write(part,0,end<0 ? n : end);
                    if(end>=0) break;
                }
                if(buf.Length==0 || buf.Length>Maximum) throw new InvalidDataException();
                string text=Utf8.GetString(buf.ToArray()).TrimStart('\uFEFF').TrimEnd('\r');
                if(trustedPipe && text.StartsWith(LocalPrefix,StringComparison.Ordinal))UnpackFiles(text);
                else CatStream.Parse(text); // --cat-stdin can never request local file access.
                return text;
            }
        }
        public static string Stdin()
        {
            using(var input=Console.OpenStandardInput()) return ReadLine(input);
        }
        public static bool Forward(string text)
        {
            try
            {
                using(var pipe=new NamedPipeClientStream(".",Name,PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(3000);
                    int id;
                    if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out id) || !SameInstall(id))return false;
                    using(var timeout=new Timer(_=>pipe.Dispose(),null,4500,Timeout.Infinite))
                    {
                        byte[] data=Utf8.GetBytes(text+"\n");
                        pipe.Write(data,0,data.Length); pipe.Flush();
                        return pipe.ReadByte()==1;
                    }
                }
            }
            catch(Exception e) { Trace.TraceWarning("Capture forward failed: "+e.GetType().Name); return false; }
        }
        public CaptureInbox(Action<string> callback)
        {
            receive=callback;
            new Thread(Listen){IsBackground=true,Name="Aurora inbox"}.Start();
        }
        void Listen()
        {
            var policy=new PipeSecurity();
            policy.SetAccessRuleProtection(true,false);
            policy.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,PipeAccessRights.FullControl,AccessControlType.Allow));
            policy.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                PipeAccessRights.FullControl,AccessControlType.Deny));
            while(!closed)
            {
                try
                {
                    using(var pipe=new NamedPipeServerStream(Name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,4096,4096,policy))
                    {
                        current=pipe;
                        if(closed)return;
                        pipe.WaitForConnection();
                        int id;
                        if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out id) || !SameInstall(id)) continue;
                        string text=ReadLine(pipe,true);
                        receive(text);
                        pipe.WriteByte(1); pipe.Flush();
                    }
                }
                catch(Exception e)
                {
                    if(closed) return;
                    Trace.TraceWarning("Capture rejected: "+e.GetType().Name);
                    Thread.Sleep(180);
                }
                finally { current=null; }
            }
        }
        public void Dispose()
        {
            closed=true;var server=current;
            if(server!=null)server.Dispose();
        }
    }
}
