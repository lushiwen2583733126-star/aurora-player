// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace Aurora
{
    sealed class MovieRow
    {
        public Film Film { get; set; }
        public string Title { get { return Film.Title(); } }
        public string Ext { get { return Path.GetExtension(Film.Path).TrimStart('.').ToUpperInvariant(); } }
        public string Folder { get { return Path.GetDirectoryName(Film.Path); } }
        public string Badge { get { return Film.H>=2160?"4K":Film.H>=1080?"FHD":Film.H>=720?"HD":Ext; } }
        public string Heart { get { return Film.Favorite?"♥":""; } }
        public double Percent { get { return Film.Duration>0 ? Film.Resume()*100/Film.Duration : 0; } }
        public string History { get { return (Film.Watched?"已看  ":"")+(Film.Resume()>0 ? "续播  "+Files.Clock(Film.Resume()) : Film.Duration>0?Files.Clock(Film.Duration):Film.Watched?"":"尚未播放"); } }
    }

    sealed partial class Shell
    {
        static readonly string[] SceneNames={"自动适配","高清动漫","老番修复","真人实拍","原画质","柔和降噪","RTX 影视"};
        static readonly string[] SceneNotes={"按片源选择算法","还原动画线条","改善柔化画面","增强实拍细节","关闭画质增强"};
        static readonly string[] SceneIcons={"\uE945","\uE7C5","\uE81C","\uE8B2","\uE7F4"};
        static readonly string[] WallNames={"极光湖畔","落日晚霞","月色群山"};
        readonly SemaphoreSlim thumbs=new SemaphoreSlim(1,1);
        readonly Dictionary<string,ImageSource> covers=new Dictionary<string,ImageSource>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,ImageSource> images=new Dictionary<string,ImageSource>(StringComparer.OrdinalIgnoreCase);
        readonly Button[] modes=new Button[5];
        ListBox List { get { return Find<ListBox>("List"); } }
        TextBox Search { get { return Find<TextBox>("Search"); } }
        Film Highlighted { get { var row=List.SelectedItem as MovieRow; return row==null?null:row.Film; } }
        Film featured;
        bool scanning;
        const string Videos="视频文件|*.mp4;*.mkv;*.m4v;*.webm;*.mov;*.avi;*.ts;*.m2ts;*.mts;*.wmv;*.mpeg;*.mpg;*.flv;*.vob;*.rmvb;*.asf;*.3gp;*.mxf;*.divx;*.f4v;*.ogv;*.y4m;*.m2v;*.mpe;*.m2t;*.ogm;*.3g2;*.h264;*.h265;*.hevc;*.rm;*.m1v;*.av1;*.ivf;*.ogx;*.m3u;*.m3u8|本地播放列表|*.m3u;*.m3u8|所有文件|*.*";
        static string FolderDialog(string text)
        {
            using (var dialog=new Forms.FolderBrowserDialog { Description=text, ShowNewFolderButton=false })
                return dialog.ShowDialog()==Forms.DialogResult.OK ? dialog.SelectedPath : null;
        }
        string[] Pick(string title,string filter,bool multiple)
        {
            var dialog=new OpenFileDialog { Title=title,Filter=filter,CheckFileExists=true,Multiselect=multiple };
            return dialog.ShowDialog(Window)==true ? dialog.FileNames : new string[0];
        }

        bool updatingFolder;
        void LinkMedia()
        {
            Options("FolderScene",new[]{"跟随默认"}.Concat(SceneNames),i=>{
                var f=Highlighted;
                string key=Library.FolderKey(f);
                if(updatingFolder || String.IsNullOrEmpty(key))return;
                if(i==0)State.DirectoryScenes.Remove(key);
                else State.DirectoryScenes[key]=(Scene)(i-1);
                if(Player.Current!=null && Player.Current.Custom==null && Library.FolderKey(Player.Current)==key)
                    Player.Reconsider(true);
                Dirty();Details();
                Report(i==0?"本目录已恢复默认场景":"同目录使用"+SceneNames[i-1]+"，单片偏好优先");
            });
            OnTask("Open",OpenMedia);
            OnTask("LibAdd",OpenMedia);
            OnTask("OpenHere",async ()=>{
                if (Player.Running && Player.Session.Detached) Display.Raise(Player.Session.Window);
                else await OpenMedia();
            });
            OnTask("Folder",ImportFolder);
            OnTask("Start",async ()=>{
                if (!Ready || Checking) { Report("正在检查播放环境，请稍候"); return; }
                if (Profile==null) ShowSetup();
                else if (featured!=null) await StartFilm(featured);
                else await OpenMedia();
            });
            OnTask("Secondary",async ()=>{
                if (Profile==null && Ready) await BindLocal();
                else if (featured!=null) { Navigate("LibraryPage"); SelectFilm(featured); }
                else await ImportFolder();
            });
            On("AllMovies",()=>{filter=0;Search.Clear();Navigate("LibraryPage");});
            On("Advanced",()=>Navigate("SettingsPage"));
            On("ClearSearch",()=>{ Search.Clear(); Search.Focus(); });
            Search.TextChanged+=(s,e)=>{
                bool filled=Search.Text.Length>0;
                Show("SearchHint",!filled); Show("ClearSearch",filled);
                if (filled && Page!="LibraryPage") {filter=0;Navigate("LibraryPage");}
                else if (Page=="LibraryPage") RefreshList();
            };
            Search.KeyDown+=(s,e)=>{
                if (e.Key==Key.Enter) { Navigate("LibraryPage"); List.Focus(); e.Handled=true; }
            };
            var style=new Style(typeof(Border));
            style.Setters.Add(new EventSetter(FrameworkElement.LoadedEvent,new RoutedEventHandler(LoadPoster)));
            List.Resources.Add("PosterStyle",style);
            On("Everything",()=>Filter(0));
            On("Watching",()=>Filter(1));
            On("Favorites",()=>Filter(2));
            On("Seen",()=>Filter(3));
            On("ToggleWatched",()=>{
                var f=Highlighted;
                if(f==null)return;
                f.Watched=!f.Watched;Dirty();RefreshList();
            });
            On("Order",()=>{order=(order+1)%3;RefreshList();});
            On("BackPage",()=>DisplayPage(pageIndex-1,null));
            On("NextPage",()=>DisplayPage(pageIndex+1,null));
            On("Star",()=>{
                var f=Highlighted;
                if(f==null)return;
                f.Favorite=!f.Favorite; Dirty(); RefreshList();
            });
            List.SelectionChanged+=(s,e)=>{if(!bindingPage)Details();};
            List.MouseDoubleClick+=async (s,e)=>{
                if (ItemsControl.ContainerFromElement(List,e.OriginalSource as DependencyObject) != null)
                    await Safe(()=>StartFilm(Highlighted));
            };
            List.KeyDown+=async (s,e)=>{ if (e.Key==Key.Enter) { e.Handled=true; await Safe(()=>StartFilm(Highlighted)); } };
            OnTask("PlaySelected",()=>StartFilm(Highlighted));
            OnTask("PlayStart",async ()=>{
                Film f=Highlighted;
                if (f==null) return;
                if (Player.Running && Player.Current==f)
                {
                    Navigate("Player"); await Player.Send("seek",0,"absolute+exact"); await Player.Set("pause",false);
                }
                else
                {
                    var old=f.Position; f.Position=0;
                    await StartFilm(f);
                    if (Player.Current!=f) f.Position=old;
                }
            });
            On("Forget",()=>{
                Film f=Highlighted;
                if (f==null) return;
                if (f==Player.Current && Player.Running) { Report("正在播放这部影片，请先切换影片再移除索引"); return; }
                State.Films.Remove(f); RefreshList(); Dirty(); Report("已从片库移除，原文件保留");
            });
            On("PrevSky",()=>ShiftWall(-1)); On("NextSky",()=>ShiftWall(1));
            On("AddWallpaper",AddWallpaper);
            Box("Rotate").Checked+=Rotation;
            Box("Rotate").Unchecked+=Rotation;
            Window.PreviewDragOver+=(s,e)=>{
                e.Effects=!setupShown && e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;
                e.Handled=true;
            };
            Window.Drop+=async (s,e)=>{
                if (setupShown || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
                string[] paths=(string[])e.Data.GetData(DataFormats.FileDrop);
                await Safe(async ()=>{
                    var folders=paths.Where(Directory.Exists).ToArray();
                    var files=paths.Where(File.Exists).ToArray();
                    if (folders.Length>0) await Scan(folders);
                    if (files.Length>0)await OpenPaths(files);
                    else if(folders.Length==0)Report("请拖入本地视频、播放列表、字幕、音轨或文件夹");
                });
                e.Handled=true;
            };
            for(int i=0;i<modes.Length;i++)
            {
                int index=i;
                var btn=new Button{ Margin=new Thickness(5,0,5,0),Padding=new Thickness(15,13,10,14),
                    HorizontalContentAlignment=HorizontalAlignment.Stretch, Background=Level,BorderBrush=Color("#303239") };
                var shell=new StackPanel();
                var head=new DockPanel();
                head.Children.Add(new TextBlock { Text=SceneIcons[i], FontFamily=new FontFamily("Segoe MDL2 Assets"),
                    FontSize=16, VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(0,0,10,0)});
                head.Children.Add(new TextBlock { Text=SceneNames[i], FontSize=15, FontWeight=FontWeights.SemiBold });
                shell.Children.Add(head);
                shell.Children.Add(new TextBlock { Text=SceneNotes[i], FontSize=12, Foreground=Muted, Margin=new Thickness(0,7,0,0) });
                btn.Content=shell;
                btn.Click+=(s,e)=>{
                    State.Defaults.Scene=(Scene)index;
                    State.Defaults.ManualShader=0;
                    Changed(true); Home();
                    Report("默认画质已切换为"+SceneNames[index]+"，保留已有的单片设置");
                };
                modes[i]=btn;
                Find<UniformGrid>("Scenes").Children.Add(btn);
            }
        }
        async Task OpenMedia()
        {
            var selected=Pick("选择本地影片或播放列表",Videos,true);
            if(selected.Length>0)await OpenPaths(selected);
        }
        async Task ImportFolder()
        {
            if(scanning)return;
            string path=FolderDialog("选择本地影片目录，会一并扫描子目录");
            if(path!=null) await Scan(new[]{path});
        }
        async Task Scan(string[] roots)
        {
            if (scanning) return;
            scanning=true; Btn("Folder").IsEnabled=false;
            Report("正在扫描本地影片…");
            int skipped=0;
            try
            {
                var found=await Task.Run(()=>{
                    var stack=new Stack<string>(roots);
                    var paths=new List<string>();
                    while(stack.Count>0)
                    {
                        string path=stack.Pop();
                        try
                        {
                            if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) { skipped++; continue; }
                            paths.AddRange(Directory.EnumerateFiles(path).Where(Files.Video));
                            foreach(string sub in Directory.EnumerateDirectories(path)) stack.Push(sub);
                        }
                        catch (UnauthorizedAccessException) { skipped++; }
                        catch (IOException) { skipped++; }
                    }
                    paths.Sort(Files.NaturalOrder);
                    return paths;
                });
                if (closing) return;
                int n=Add(found);
                filter=0; Search.Clear(); Navigate("LibraryPage");
                Report("新增 "+n+" 部影片"+(skipped>0 ? " · 跳过 "+skipped+" 个链接或不可访问目录" : ""));
            }
            finally { scanning=false; Btn("Folder").IsEnabled=true; }
        }
        public int Add(IEnumerable<string> paths)
        {
            var known=new HashSet<string>(State.Films.Select(x=>x.Path),StringComparer.OrdinalIgnoreCase);
            int before=State.Films.Count;
            foreach(string item in paths)
            {
                var path=Path.GetFullPath(item);
                if(Files.Video(path) && known.Add(path)) State.Films.Add(new Film{ Path=path });
            }
            Dirty();
            return State.Films.Count-before;
        }
        int filter,order,pageIndex;
        bool bindingPage;
        const int PageSize=8;
        List<Film> results=new List<Film>();
        void LoadPoster(object sender,RoutedEventArgs e)
        {
            var box=(Border)sender;
            var row=box.DataContext as MovieRow;
            if(row==null || (string)box.Tag==row.Film.Path)return;
            box.Background=WallBrush(0,460);
            RequestImage(row.Film,box);
        }
        void Filter(int value) { filter=value; RefreshList(); }
        internal static List<Film> Query(IEnumerable<Film> films,int filter,int order,string query)
        {
            var found=films.Where(f=>(filter==0 || (filter==1?f.Resume()>0:filter==2?f.Favorite:f.Watched)) &&
                (query.Length==0 || f.Title().IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0));
            if(order==1)return found.OrderByDescending(f=>f.Viewed).ToList();
            if(order==2)return found.OrderBy(f=>f.Title(),StringComparer.CurrentCultureIgnoreCase).ToList();
            var items=found.ToList(); items.Reverse();return items;
        }
        void RefreshList()
        {
            string query=Search.Text.Trim();
            var previous=Highlighted;
            results=Query(State.Films,filter,order,query);
            var tabs=new[]{"Everything","Watching","Favorites","Seen"};
            for(int i=0;i<tabs.Length;i++){
                Btn(tabs[i]).Background=i==filter?SelectedBg:Transparent;
                Btn(tabs[i]).Foreground=i==filter?Mint:Muted;
            }
            Btn("Order").Content=new[]{"最近添加 ↓","最近播放 ↓","片名 A–Z"}[order];
            Text("LibCount").Text=results.Count+" 部";
            Text("EmptyHint").Text=query!=""?"没有找到匹配影片":filter==1?"暂无续播记录":filter==2?"还没有收藏影片":filter==3?"暂无已看影片":"片库里还没有影片";
            Show("Empty",results.Count==0);
            DisplayPage(Math.Max(0,results.IndexOf(previous))/PageSize,previous);
        }
        void DisplayPage(int index,Film selected)
        {
            int last=Math.Max(0,results.Count-1)/PageSize;
            pageIndex=Math.Max(0,Math.Min(last,index));
            var rows=results.Skip(pageIndex*PageSize).Take(PageSize).Select(f=>new MovieRow{Film=f}).ToList();
            bindingPage=true;
            try {
                List.ItemsSource=rows;
                List.SelectedItem=rows.FirstOrDefault(r=>r.Film==selected)??rows.FirstOrDefault();
            } finally {bindingPage=false;}
            Btn("BackPage").IsEnabled=pageIndex>0; Btn("NextPage").IsEnabled=pageIndex<last;
            Text("PageCount").Text=(pageIndex+1)+" / "+(last+1);
            Details();
        }
        void SelectFilm(Film f)
        {
            filter=0;Search.Clear(); RefreshList();
            DisplayPage(results.IndexOf(f)/PageSize,f);
        }
        void Details()
        {
            var f=Highlighted;
            Show("FolderPolicy",f!=null);
            updatingFolder=true;
            try {Combo("FolderScene").SelectedIndex=State.FolderChoice(f);}
            finally {updatingFolder=false;}
            Show("DetailActions",f!=null); Show("Forget",f!=null);
            Text("TitleDetail").Text=f==null?"影片详情":f.Title();
            Text("Meta").Text=f==null?"双击列表中的影片即可播放":f.Detail();
            Text("ResumeNote").Text=f==null ? "" : SceneNames[(int)State.For(f).Scene] +
                (f.Custom!=null?" · 仅本片":State.FolderChoice(f)>0?" · 本目录":" · 默认") + (f.Resume()>0 ? "    续播至 "+Files.Clock(f.Resume()) : "");
            Text("FilePath").Text=f==null?"":f.Path;
            Btn("PlaySelected").Content=f!=null && f.Resume()>0 ? "继续播放" : "播放";
            Show("PlayStart",f!=null && f.Resume()>0);
            Btn("ToggleWatched").Content=f!=null && f.Watched?"✓  已看":"标为已看";
            Btn("Star").Content=f!=null && f.Favorite?"♥  已收藏":"♡  收藏";
            var box=Find<Border>("Cover"); box.Tag=null; box.Background=WallBrush(0,650);
            if (f!=null) RequestImage(f,box);
        }
        bool HasRecent() { return State.Films.Any(f=>f.Viewed>0); }
        public void Home()
        {
            var recent=State.Films.Where(x=>x.Viewed>0).OrderByDescending(x=>x.Viewed).Take(4).ToList();
            featured=recent.FirstOrDefault();
            bool need=Profile==null && Ready;
            Text("HeroTag").Text=need?"A U R O R A    /    S E T U P":featured!=null ? "最 近 播 放" : "A U R O R A    /    P L A Y E R";
            Text("HeroTitle").Text=need ? "准备放映" : featured==null ? "极光放映室" : featured.Title();
            Text("HeroNote").Text=need ? "首次使用获取官方 mpv 内核，之后可以离线播放。" :
                featured==null ? "拖入本地影片，或按 Ctrl + L 打开网络视频" :
                (featured.Resume()>0?"上次看到 "+Files.Clock(featured.Resume())+"    ·    ":"") + featured.Detail();
            Text("StartIcon").Text=need ? "\uE896" : "\uE768";
            Text("StartLabel").Text=need?"获取播放内核":featured==null?"打开影片":Player.Running && featured==Player.Current?"返回播放":featured.Resume()>0?"继续播放":"重新播放";
            Btn("Secondary").Content=need?"已有 mpv.exe":featured==null?"导入文件夹":"影片详情";
            for (int i=0;i<modes.Length;i++)
            {
                var active=(int)State.Defaults.Scene==i;
                modes[i].Background=active?SelectedBg:Level;
                modes[i].Foreground=active?Mint:Light;
                modes[i].BorderBrush=active ? Color("#567FAE"):Color("#303239");
            }
            DrawWall();
            var tiles=Find<System.Windows.Controls.Primitives.UniformGrid>("Tiles");
            Text("ShelfName").Text=recent.Any()?"最近播放":"最近添加";
            if(!recent.Any())recent=State.Films.AsEnumerable().Reverse().Take(4).ToList();
            tiles.Children.Clear(); Show("Shelf",recent.Any());
            foreach(var item in recent) tiles.Children.Add(Tile(item));
            Compact();
        }
        Button Tile(Film film)
        {
            var btn=new Button { Margin=new Thickness(6,0,6,0),Padding=new Thickness(0),Background=Transparent,
                HorizontalContentAlignment=HorizontalAlignment.Stretch,ToolTip=film.Title() };
            var frame=new StackPanel();
            var box=new Border{ CornerRadius=new CornerRadius(9), Height=Window.ActualHeight>770 ? 106 : 88, Background=WallBrush(0,460) };
            var pane=new Grid();
            var time=new Border { Background=Color("#C0081220"),Padding=new Thickness(7,3,7,3),CornerRadius=new CornerRadius(5),
                HorizontalAlignment=HorizontalAlignment.Right, VerticalAlignment=VerticalAlignment.Bottom,Margin=new Thickness(7) };
            time.Child=new TextBlock{Text=Files.Clock(film.Resume()>0 ? film.Resume():film.Duration),FontSize=11,Foreground=Light};
            pane.Children.Add(time);
            if (film.Duration>0 && film.Resume()>0)
            {
                var line=new Grid { Height=3,VerticalAlignment=VerticalAlignment.Bottom, Margin=new Thickness(4,0,4,0) };
                line.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(film.Resume(),GridUnitType.Star)});
                line.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(Math.Max(0,film.Duration-film.Resume()),GridUnitType.Star)});
                line.Children.Add(new Border{Background=Mint}); pane.Children.Add(line);
            }
            box.Child=pane;
            frame.Children.Add(box);
            frame.Children.Add(new TextBlock{ Text=film.Title(),TextTrimming=TextTrimming.CharacterEllipsis, FontWeight=FontWeights.SemiBold,
                FontSize=14, Margin=new Thickness(2,7,2,0) });
            btn.Content=frame;
            btn.Click+=async (s,e)=>await Safe(()=>StartFilm(film));
            RequestImage(film,box);
            return btn;
        }
    }
}
