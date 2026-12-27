// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace Aurora
{
    // A playback sequence and the persistent library have different lifetimes.
    // Opening one episode does not index the rest of the drive. Only explicitly
    // supplied files may span directories. Local lists never initiate a request.
    sealed class PlaySequence
    {
        readonly List<string> paths=new List<string>();
        public int Count { get {return paths.Count;} }
        public bool Explicit { get; private set; }
        public bool Repeat;
        public string this[int i] { get {return paths[i];} }
        public int Index(string path)
        {
            return paths.FindIndex(x=>String.Equals(x,path,StringComparison.OrdinalIgnoreCase));
        }
        public int Next(string path,int direction)
        {
            int current=Index(path);
            if(current<0 || (direction!=1 && direction!=-1)) return -1;
            for(int step=1;step<=Count;step++)
            {
                int i=current+step*direction;
                if(i<0 || i>=Count)
                {
                    if(!Repeat)break;
                    i=(i+Count)%Count;
                }
                if(File.Exists(paths[i]))return i;
            }
            return -1;
        }
        public void Set(IEnumerable<string> files,bool explicitList)
        {
            var fresh=files.Where(Files.Video).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            paths.Clear();paths.AddRange(fresh);Explicit=explicitList;Repeat=false;
        }
        public void Append(IEnumerable<string> files)
        {
            var known=new HashSet<string>(paths,StringComparer.OrdinalIgnoreCase);
            foreach(string path in files.Where(Files.Video).Select(Path.GetFullPath))
                if(known.Add(path)) paths.Add(path);
            Explicit=true;
        }
        public void Remove(int index,string playing)
        {
            if(index<0 || index>=Count || index==Index(playing))return;
            paths.RemoveAt(index);Explicit=true;
        }
        public void Move(int index,int destination)
        {
            if(index<0 || index>=Count || destination<0 || destination>=Count || index==destination)return;
            string item=paths[index];paths.RemoveAt(index);paths.Insert(destination,item);Explicit=true;
        }
        public void Shuffle(string playing,Random random)
        {
            int here=Index(playing);
            if(here<0)return;
            Move(here,0);
            for(int i=Count-1;i>1;i--)
            {
                int j=random.Next(1,i+1);
                string tmp=paths[i];paths[i]=paths[j];paths[j]=tmp;
            }
            Explicit=true;
        }
        public static bool IsList(string path)
        {
            return !String.IsNullOrWhiteSpace(path) && (path.EndsWith(".m3u",StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".m3u8",StringComparison.OrdinalIgnoreCase));
        }
        internal static bool LocalPath(string name)
        {
            // Reject UNC, device paths, drive-relative paths, alternate streams,
            // URI schemes and embedded control characters before probing the disk.
            if(String.IsNullOrWhiteSpace(name) || name.Any(Char.IsControl) || name.Length>32767 ||
               name.StartsWith("\\",StringComparison.Ordinal) || name.StartsWith("/",StringComparison.Ordinal))return false;
            int i=name.IndexOf(':');
            return i<0 || (i==1 && Char.IsLetter(name[0]) && name.Length>=3 &&
                (name[2]=='\\' || name[2]=='/') && name.IndexOf(':',2)<0);
        }
        // A user-selected M3U is still untrusted data. Do not probe a mapped
        // network drive or follow a reparse point in any parent directory.
        internal static bool LocalRegularFile(string file)
        {
            if(!LocalPath(file))return false;
            try
            {
                string full=Path.GetFullPath(file), root=Path.GetPathRoot(full);
                if(!LocalPath(root))return false;
                var drive=new DriveInfo(root);
                if(drive.DriveType!=DriveType.Fixed && drive.DriveType!=DriveType.Removable &&
                   drive.DriveType!=DriveType.CDRom && drive.DriveType!=DriveType.Ram)return false;
                string segment=root;
                string[] parts=full.Substring(root.Length).Split(Path.DirectorySeparatorChar);
                for(int i=0;i<parts.Length;i++)
                {
                    if(parts[i].Length==0)return false;
                    segment=Path.Combine(segment,parts[i]);
                    var attrs=File.GetAttributes(segment);
                    if((attrs&FileAttributes.ReparsePoint)!=0 ||
                       ((attrs&FileAttributes.Directory)!=0)!=(i<parts.Length-1))return false;
                }
                return parts.Length>0;
            }
            catch(IOException){return false;}
            catch(ArgumentException){return false;}
            catch(UnauthorizedAccessException){return false;}
            catch(NotSupportedException){return false;}
        }
        public static string[] ReadList(string file)
        {
            if(!IsList(file) || !LocalRegularFile(file) || new FileInfo(file).Length>2*1024*1024)
                throw new InvalidDataException("请选择 2 MiB 以内的本机 M3U / M3U8 列表");
            string dir=Path.GetDirectoryName(Path.GetFullPath(file));
            var files=new List<string>();
            foreach(string line in File.ReadLines(file,new UTF8Encoding(false,true)))
            {
                string value=line.Trim();
                if(value.StartsWith("#EXT-X-",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("这是 HLS 清单，请通过网络入口打开有权播放的链接");
                if(value.StartsWith("#") || !LocalPath(value))continue;
                try
                {
                    string path=Path.GetFullPath(Path.Combine(dir,value));
                    if(Files.Video(path) && LocalRegularFile(path))files.Add(path);
                }
                catch(ArgumentException){continue;}
                catch(NotSupportedException){continue;}
                catch(PathTooLongException){continue;}
                if(files.Count>10000)throw new InvalidDataException("播放列表超过 10000 项");
            }
            return files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        public void Save(string path)
        {
            // A new list only. No overwriting media or configuration through this command.
            using(var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var output=new StreamWriter(stream,new UTF8Encoding(false)))
            {
                output.WriteLine("#EXTM3U");
                foreach(string p in paths)if(LocalPath(p))output.WriteLine(p);
            }
        }
    }

    sealed partial class Shell
    {
        readonly PlaySequence queue=new PlaySequence();
        readonly Random orderRandom=new Random();
        string[] choiceActions;
        int choiceId;
        Film choiceFilm;
        bool localOpening;
        int folderRequest;
        async Task LoadSiblings(string path)
        {
            int request=++folderRequest;
            var list=await Task.Run(()=>Files.Nearby(path));
            if(request!=folderRequest || closing)return;
            queue.Set(list.Length==0?new[]{path}:list,false);
        }
        async Task OpenPaths(IEnumerable<string> args,bool append=false)
        {
            if(localOpening || closing)return;
            localOpening=true;
            try
            {
                var paths=args.Where(x=>!String.IsNullOrWhiteSpace(x) && !x.StartsWith("-") &&
                    x.IndexOf("://",StringComparison.Ordinal)<0 && File.Exists(x)).Select(Path.GetFullPath).ToArray();
                var media=await Task.Run(()=>paths.SelectMany(x=>PlaySequence.IsList(x)?PlaySequence.ReadList(x):
                    Files.Video(x)?new[]{x}:new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
                bool list=paths.Any(PlaySequence.IsList);
                if(media.Length==0)
                {
                    if(list || !Player.Running) { Report("没有找到可播放的本地视频");return; }
                }
                else if(append && Player.Running && Player.Current.Network==null)
                {
                    folderRequest++;queue.Append(media);Add(media);
                    await Feedback("已加入列表 · 共 "+queue.Count+" 项");return;
                }
                else
                {
                    if(media.Length==1 && !list)await LoadSiblings(media[0]);
                    else {folderRequest++;queue.Set(media,true);}
                    Add(media);
                    await StartFilm(State.Find(media[0]),true);
                }
                foreach(string file in paths)
                {
                    if(!Player.Running || (media.Length>0 && Player.Current!=State.Find(media[0])))break;
                    if(Files.Subtitle(file) || Files.Audio(file))await AddTrackFile(file,Files.Subtitle(file));
                }
            }
            finally{localOpening=false;}
        }
        async Task AppendMedia()
        {
            string[] paths=Pick("加入播放列表",Videos,true);
            if(paths.Length>0)await OpenPaths(paths,true);
        }
        void SaveQueue()
        {
            if(queue.Count==0 || Player.Current==null || Player.Current.Network!=null)return;
            var save=new SaveFileDialog {Title="导出为新的本地播放列表",FileName="Aurora 播放列表.m3u8",
                DefaultExt=".m3u8",Filter="UTF-8 播放列表|*.m3u8",AddExtension=true,OverwritePrompt=false};
            if(save.ShowDialog(Window)!=true)return;
            if(File.Exists(save.FileName) || !PlaySequence.IsList(save.FileName))
            { Report("请指定一个尚不存在的 M3U8 文件名");return; }
            queue.Save(save.FileName);
            Report("已导出 "+queue.Count+" 项");
        }
        async Task Feedback(string message)
        {
            Report(message);
            if(Player.Running && (fullscreen || Player.Session.Detached))
                await Player.Send("show-text",message,1500);
        }
        async Task PickAction(string prompt,List<string> labels,List<string> actions,int selected)
        {
            if(!Player.Running || labels.Count==0 || labels.Count!=actions.Count)return;
            choiceActions=actions.ToArray();choiceFilm=Player.Current;
            if(!Player.Session.Detached) Viewport.Focus();
            else Display.Raise(Player.Session.Window);
            await Player.Send("script-message-to","observe","aurora-choose",
                Json.Encode(new {id=++choiceId,prompt=prompt,items=labels.ToArray(),selected=selected+1}));
        }
        async Task ShowQueue(bool edit=false,int page=-1)
        {
            if(!Player.Running)return;
            var film=Player.Current;
            if(film.Network!=null) { await ShowActions();return; }
            int current=queue.Index(film.Path);
            if(current<0)
            {
                await LoadSiblings(film.Path);
                if(Player.Current!=film)return;
                current=queue.Index(film.Path);
            }
            const int pageSize=300;
            if(page<0)page=Math.Max(0,current)/pageSize;
            var labels=new List<string>();
            var actions=new List<string>();
            int selected=0;
            if(page>0){labels.Add("↑  上一页");actions.Add((edit?"edit-page:":"page:")+(page-1));}
            for(int i=page*pageSize;i<Math.Min(queue.Count,(page+1)*pageSize);i++)
            {
                if(i==current)selected=labels.Count;
                labels.Add((i==current?"▶ ":"    ")+(i+1)+"  "+Path.GetFileName(queue[i]));
                actions.Add((edit?"edit:":"play:")+i);
            }
            if((page+1)*pageSize<queue.Count){labels.Add("↓  下一页"); actions.Add((edit?"edit-page:":"page:")+(page+1));}
            labels.Add("管理列表 / 循环 / 追加…");actions.Add("manage");
            await PickAction((edit?"选择要调整的影片":queue.Explicit?"播放列表":"同目录播放")+"   "+
                (current+1)+" / "+queue.Count+(queue.Repeat?"   循环":""),labels,actions,selected);
        }
        async Task ShowActions()
        {
            if(!Player.Running)return;
            var a=new List<string>();var labels=new List<string>();
            Action<string,string> add=(x,y)=>{labels.Add(x);a.Add(y);};
            if(Player.Current.Network==null){add("播放列表   F9","playlist");add("上一集   [","playlist-prev");add("下一集   ]","playlist-next");}
            add("播放速度   S","speed-menu");add("音轨   F7 / F8","audio-menu");add("字幕   F3 / F4","sub-menu");
            add("章节","chapters");add("音量","volume-menu");
            add("加载外挂音轨","add-audio");add("加载外挂字幕","add-sub");
            add("实时画质   Tab","status");add("原帧截图   F10","screenshot");
            add("单片循环   "+(Player.Last!=null && Player.Last.Raw.Str("loop-file")=="inf"?"开":"关"),"loop-file");
            if(Player.Current.Network==null)add("管理播放列表","manage");
            add("打开本地影片   Ctrl+O","open");add("网络视频   Ctrl+L","network");
            await PickAction("播放控制",labels,a,0);
        }
        async Task ManageQueue(int index=-1)
        {
            if(!Player.Running || Player.Current.Network!=null)return;
            int playing=queue.Index(Player.Current.Path);
            if(index<0)
            {
                await PickAction("管理播放列表",new List<string>{"返回播放列表","追加影片   Ctrl+Shift+O","调整顺序 / 移除条目",
                    "自动连播   "+(State.AutoNext?"开":"关"),"列表循环   "+(queue.Repeat?"开":"关"),
                    "从当前集开始随机播放","重新读取同目录","导出新 M3U8 列表"},
                    new List<string>{"playlist","append","edit-list","autonext","repeat","shuffle","reload","save-list"},0);
                return;
            }
            if(index>=queue.Count)return;
            var names=new List<string>{"播放","移到最前","上移一项","下移一项","移到最后"};
            var actions=new List<string>{"play:"+index,"top:"+index,"up:"+index,"down:"+index,"bottom:"+index};
            if(index!=playing){names.Add("仅从本次列表移除");actions.Add("remove:"+index);}
            await PickAction(Path.GetFileName(queue[index]),names,actions,0);
        }
        async Task ChooseAction(string action)
        {
            var parts=action.Split(':');int id,n;
            if(parts.Length!=3 || !Int32.TryParse(parts[1],out id) || id!=choiceId || choiceFilm!=Player.Current ||
               !Int32.TryParse(parts[2],out n) || choiceActions==null || n<1 || n>choiceActions.Length)return;
            string value=choiceActions[n-1];choiceActions=null;
            parts=value.Split(':');
            if(parts.Length==2 && Int32.TryParse(parts[1],out n))
            {
                if(parts[0]=="page" || parts[0]=="edit-page"){await ShowQueue(parts[0]=="edit-page",n);return;}
                if(n<0 || n>=queue.Count || Player.Current.Network!=null)return;
                switch(parts[0])
                {
                    case "play":await PlayAt(n);return;
                    case "edit":await ManageQueue(n);return;
                    case "top":queue.Move(n,0);break;
                    case "up":queue.Move(n,n-1);break;
                    case "down":queue.Move(n,n+1);break;
                    case "bottom":queue.Move(n,queue.Count-1);break;
                    case "remove":queue.Remove(n,Player.Current.Path);break;
                }
                await ShowQueue();return;
            }
            await KeyAction(value);
        }
        async Task PlayAt(int n)
        {
            if(n<0 || n>=queue.Count || !File.Exists(queue[n])){await Feedback("列表中的文件不可用");return;}
            string path=queue[n];Add(new[]{path});
            await StartFilm(State.Find(path),true);
        }
        async Task NavigateQueue(int direction,bool automatic)
        {
            var f=Player.Current;
            if(f==null || f.Network!=null)return;
            if(queue.Index(f.Path)<0 || !queue.Explicit && !queue.Repeat)await LoadSiblings(f.Path);
            if(f!=Player.Current)return;
            int n=queue.Next(f.Path,direction);
            if(n>=0)
            {
                if(automatic && n==queue.Index(f.Path)) {await TogglePlay();return;}
                await PlayAt(n);return;
            }
            if(!automatic)await Feedback(direction>0?"已是列表最后一集":"已是列表第一集");
        }
    }
}