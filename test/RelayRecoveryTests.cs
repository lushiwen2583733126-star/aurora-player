using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Globalization;
using System.Collections.Generic;

namespace Aurora{
 static class RelayRecoveryTests {
 static int checks;
 static void Check(bool v,string s){if(!v)throw new Exception("recovery: "+s);checks++;}
 sealed class Origin : IDisposable {
 readonly TcpListener listener=new TcpListener(IPAddress.Loopback,0);
 public readonly int Port;
 public readonly string Root;
 public readonly string Secret=Guid.NewGuid().ToString("N");
 public readonly byte[] Bytes=new byte[131072];
 public readonly string Mode;
 public int Count,AuthOk,Ranges,Bad;
 public long Start=-1;
 public Origin(string mode){
  Mode=mode;new Random(417).NextBytes(Bytes);Buffer.BlockCopy(Encoding.ASCII.GetBytes("\0\0\0\u0018ftypisom"),0,Bytes,0,12);
  listener.Start();Port=((IPEndPoint)listener.LocalEndpoint).Port;Root="http://127.0.0.1:"+Port;
  new Thread(Run){IsBackground=true}.Start();
 }
 void Run(){
  while(true)try{using(var tcp=listener.AcceptTcpClient()){tcp.ReceiveTimeout=5000;tcp.SendTimeout=5000;using(var s=tcp.GetStream())One(s);}}
  catch(ObjectDisposedException){return;}catch(SocketException){return;}catch(IOException){}
 }
 void One(Stream s){
  var r=new StreamReader(s,Encoding.ASCII,false,1024,true);string line=r.ReadLine();if(line==null)return;
  var p=line.Split(' ');var h=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
  while(!String.IsNullOrEmpty(line=r.ReadLine())){var i=line.IndexOf(':');if(i>0)h[line.Substring(0,i)]=line.Substring(i+1).Trim();}
  Func<string,string> val=k=>h.ContainsKey(k)?h[k]:"";
  int n=Interlocked.Increment(ref Count);
  if(p[1]!="/v.mp4?sig="+Secret || val("Cookie")!="demo="+Secret || val("User-Agent")!="AuditableTest/1" ||
     val("Referer")!=Root+"/watch?sig="+Secret || val("Origin")!=Root){Interlocked.Increment(ref Bad);Reply(s,403,"",null,null,0,0);return;}
  Interlocked.Increment(ref AuthOk);
  if(Mode=="startup" && n==1){Reply(s,503,"",null,null,0,0);return;}
  if(n==1 && Mode=="prefix"){Reply(s,200,"",null,Bytes,0,100,Bytes.Length);return;}
  if(n==1 && Mode!="startup"){
    Reply(s,200,"",Mode=="validator"?"\"stable\"":null,Bytes,0,24576,Bytes.Length);return;
  }
  if(Mode=="unauthenticated"){Reply(s,401,"",null,null,0,0);return;}
  if(Mode=="deny"){Reply(s,403,"",null,null,0,0);return;}
  if(Mode=="cancel"){Reply(s,503,"",null,null,0,0);return;}
  if(Mode=="expired"){Reply(s,410,"",null,null,0,0);return;}
  if(Mode=="ignore"){Reply(s,200,"",null,Bytes,0,Bytes.Length);return;}
  if(Mode=="startup" || Mode=="prefix"){Reply(s,200,"",null,Bytes,0,Bytes.Length);return;}
  if(Mode=="retry" && n<=3){Reply(s,503,"",null,null,0,0);return;}
  var q=val("Range");if(!q.StartsWith("bytes=")){Reply(s,416,"",null,null,0,0);return;}
  var pair=q.Substring(6).Split('-');int a=int.Parse(pair[0]),b=int.Parse(pair[1]);
  Interlocked.Increment(ref Ranges);Start=a;
  if(Mode=="validator" && val("If-Range")!="\"stable\""){Interlocked.Increment(ref Bad);}
  if(Mode=="range"){a++;} // wrong Content-Range
  var data=(byte[])Bytes.Clone();if(Mode=="changed")data[a]^=123;
  Reply(s,206,"Content-Range: bytes "+a+"-"+b+"/"+Bytes.Length+"\r\n",Mode=="validator"?"\"different\"":null,data,a,b-a+1,Mode=="short-length"?b-a:Mode=="long-length"?b-a+2:-1);
 }
 static void Reply(Stream s,int status,string extra,string etag,byte[] bytes,int off,int count,int declared=-1){
  var h="HTTP/1.1 "+status+" OK\r\nConnection: close\r\nContent-Type: video/mp4\r\nAccept-Ranges: bytes\r\nContent-Length: "+(declared<0?count:declared)+"\r\n"+extra+(etag==null?"":"ETag: "+etag+"\r\n")+"\r\n";
  var b=Encoding.ASCII.GetBytes(h);s.Write(b,0,b.Length);if(bytes!=null && count>0)s.Write(bytes,off,count);
 }
 public void Dispose(){listener.Stop();}
 }
 static int Test(string mode){
 using(var o=new Origin(mode)) using(var relay=new StreamRelay(o.Port)){
  string address=relay.Add(o.Root+"/v.mp4?sig="+o.Secret,o.Root+"/watch?sig="+o.Secret,"AuditableTest/1","demo="+o.Secret);
  int expected=mode=="deny"?403:mode=="expired"?410:mode=="unauthenticated"?401:502;
  byte[] result;
  using(var ms=new MemoryStream())using(var tcp=new TcpClient()){
   var u=new Uri(address);tcp.ReceiveTimeout=12000;tcp.Connect(u.Host,u.Port);
   using(var n=tcp.GetStream()){
    var q=Encoding.ASCII.GetBytes("GET "+u.AbsolutePath+" HTTP/1.1\r\nHost: "+u.Authority+"\r\nConnection: close\r\n\r\n");
    n.Write(q,0,q.Length);int c;var header=new List<byte>();
    while((c=n.ReadByte())>=0){header.Add((byte)c);int i=header.Count;if(i>=4&&header[i-4]==13&&header[i-3]==10&&header[i-2]==13&&header[i-1]==10)break;}
    var raw=Encoding.ASCII.GetString(header.ToArray());Check(raw.StartsWith("HTTP/1.1 200")&&!raw.Contains(o.Secret)&&!raw.Contains(o.Root+"/"),mode+" opaque header");
    var b=new byte[4096];try{while((c=n.Read(b,0,b.Length))>0)ms.Write(b,0,c);}catch(IOException){ }
   }result=ms.ToArray();
  }
  Check(o.Bad==0&&o.AuthOk==o.Count,mode+" auth remains within verified origin");
  if(mode=="retry" || mode=="startup" || mode=="prefix"){
    Check(result.SequenceEqual(o.Bytes),mode+" byte-identical complete object");
    Check(relay.TransferFailure==0 && relay.FaultFor(address,true)==0 && !relay.Recovering,mode+" no false terminal failure or stale recovering flag");
    if(mode=="retry"){Check(o.Ranges==1&&o.Start==24576-8192&&o.Count>=4,"correct overlap range and bounded retries");}
  }else{
    Check(result.Length==24576&&result.SequenceEqual(o.Bytes.Take(24576)),mode+" failed closed without corrupt spliced media");
    Check(relay.TransferFailure==expected && relay.FaultFor(address,true)==expected,mode+" terminal status");
    string unrelated=relay.Add(o.Root+"/other.mp4",null,null,null);
    Check(relay.FaultFor(unrelated,true)==0,mode+" no fault on unrelated media");
  }
  return checks;
 }
 }
 static void Cancel(){
  using(var o=new Origin("cancel"))using(var relay=new StreamRelay(o.Port)){
   string address=relay.Add(o.Root+"/v.mp4?sig="+o.Secret,o.Root+"/watch?sig="+o.Secret,"AuditableTest/1","demo="+o.Secret);
   var u=new Uri(address);
   using(var tcp=new TcpClient()){
    tcp.Connect(u.Host,u.Port);using(var n=tcp.GetStream()){
     var b=Encoding.ASCII.GetBytes("GET "+u.AbsolutePath+" HTTP/1.1\r\nHost: "+u.Authority+"\r\nConnection: close\r\n\r\n");n.Write(b,0,b.Length);
     Check(SpinWait.SpinUntil(()=>relay.Recovering,5000),"cancellation starts during retry");
     // Close this isolated consumer without modifying its host or network adapter.
    }
   }
   Check(SpinWait.SpinUntil(()=>!relay.Recovering,3000),"retry cancelled by closing player socket");
   int count=o.Count;Thread.Sleep(700);
   Check(o.Count==count && relay.FaultFor(address,true)==0,"no further attempts or false EOF fault after cancellation");
  }
 }
 public static int Run(){checks=0;foreach(var m in new[]{"retry","startup","prefix","unauthenticated","deny","expired","ignore","range","changed","validator","short-length","long-length"})Test(m);Cancel();return checks;}
 }
}
