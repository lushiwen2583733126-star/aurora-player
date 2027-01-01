// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.ComponentModel;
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
using System.Windows.Threading;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace Aurora
{
    // One card of the library wall. Touch() refreshes the bindings after the film
    // changed (favourite, watched) without rebuilding the rows.
    sealed class MovieRow : INotifyPropertyChanged
    {
        bool selected;
        public event PropertyChangedEventHandler PropertyChanged;
        public Film Film { get; set; }
        // Card shape: poster 2:3 instead of still 16:9.
        public bool Poster { get; set; }
        public bool Selected
        {
            get { return selected; }
            set { if(selected==value)return; selected=value; Changed("Mark"); }
        }
        // CardButton shows its accent ring for Tag="on".
        public string Mark { get { return selected?"on":null; } }
        public string Title { get { return Film.Title(); } }
        public string Ext { get { return Film.Network!=null ? "" : Path.GetExtension(Film.Path).TrimStart('.').ToUpperInvariant(); } }
        public string Folder { get { return Film.Network!=null ? "" : Path.GetDirectoryName(Film.Path); } }
        public string Tip { get { string folder=Folder; return String.IsNullOrEmpty(folder) ? Title : Title+"\n"+folder; } }
        public string Badge { get { return Shell.Quality(Film); } }
        public Visibility BadgeShown { get { return Shown(Badge.Length>0); } }
        public Visibility HeartShown { get { return Shown(Film.Favorite); } }
        public Visibility SeenShown { get { return Shown(Film.Watched); } }
        public double Percent { get { return Film.Duration>0 ? Math.Min(100,Film.Resume()*100/Film.Duration) : 0; } }
        public Visibility ProgressShown { get { return Shown(Film.Duration>0 && Film.Resume()>0); } }
        public string History
        {
            get
            {
                double resume=Film.Resume();
                if(resume>0) return "续播 "+Files.Clock(resume);
                if(Film.Watched) return Film.Duration>0 ? "已看 · "+Files.Clock(Film.Duration) : "已看";
                return Film.Duration>0 ? Files.Clock(Film.Duration) : "未播放";
            }
        }
        public double ArtW { get { return Poster?2:16; } }
        public double ArtH { get { return Poster?3:9; } }
        public void Touch() { Changed(String.Empty); }
        void Changed(string name)
        {
            var handler=PropertyChanged;
            if(handler!=null) handler(this,new PropertyChangedEventArgs(name));
        }
        static Visibility Shown(bool yes) { return yes?Visibility.Visible:Visibility.Collapsed; }
    }

    // A row of the wall: the ListBox virtualizes rows, each row lays out its cards.
    sealed class LibraryRow
    {
        public List<MovieRow> Cards { get; set; }
        public int Columns { get; set; }
    }

    sealed partial class Shell
    {
        static readonly string[] SceneNames={"自动适配","高清动漫","老番修复","二次元 3D / 真人","原画质","柔和降噪","RTX 影视"};
        static readonly string[] SceneNotes={"按片源选择算法","还原动画线条","改善柔化画面","DLSS 5 + 超分","关闭画质增强"};
        static readonly string[] SceneIcons={"\uE945","\uE7C5","\uE81C","\uE8B2","\uE7F4"};
        static readonly string[] WallNames={"极光湖畔","落日晚霞","月色群山"};
        static readonly string[] OrderNames={"最近添加","最近播放","片名"};
        static readonly string[] FilterTabs={"Everything","Watching","Favorites","Seen","LibUnseen"};
        static readonly Task Done=Task.FromResult(0);
        readonly SemaphoreSlim thumbs=new SemaphoreSlim(1,1);
        readonly Dictionary<string,ImageSource> covers=new Dictionary<string,ImageSource>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string,ImageSource> images=new Dictionary<string,ImageSource>(StringComparer.OrdinalIgnoreCase);
        // File sizes for the detail panel, read once per path in the background.
        readonly Dictionary<string,long> sizes=new Dictionary<string,long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<Film,MovieRow> cardOf=new Dictionary<Film,MovieRow>();
        ListBox List { get { return Find<ListBox>("List"); } }
        TextBox Search { get { return Find<TextBox>("Search"); } }
        // The film in the detail panel: one of the current results, or null when there are none.
        Film Highlighted { get { return chosen; } }
        bool scanning;
        // Imported root shown in the library, or null for the whole library.
        string folderScope;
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
            OnTask("LibAdd",()=>EmptyAction(false));
            OnTask("LibEmptyAlt",()=>EmptyAction(true));
            OnTask("OpenHere",async ()=>{
                if (Player.Running && Player.Session.Detached) Display.Raise(Player.Session.Window);
                else await OpenMedia();
            });
            OnTask("Folder",ImportFolder);
            On("ClearSearch",()=>{ Search.Clear(); Search.Focus(); });
            Search.TextChanged+=(s,e)=>{
                bool filled=Search.Text.Length>0;
                Show("SearchHint",!filled); Show("ClearSearch",filled); Show("SearchKey",!filled);
                if (filled && Page!="LibraryPage") {filter=0;folderScope=null;Navigate("LibraryPage");}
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
            On("LibUnseen",()=>Filter(4));
            On("LibScope",()=>ShowLibrary(filter,null));
            On("LibShapeWide",()=>CardShape(0));
            On("LibShapePoster",()=>CardShape(1));
            On("Order",OpenOrderMenu);
            On("ToggleWatched",()=>ToggleSeen(Highlighted));
            On("Star",()=>ToggleFavorite(Highlighted));
            OnTask("PlaySelected",()=>StartFilm(Highlighted));
            OnTask("PlayStart",()=>PlayFromStart(Highlighted));
            On("Forget",()=>ForgetFilm(Highlighted));
            On("LibReveal",()=>RevealFilm(Highlighted));
            LinkWall();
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
                foreach(string root in roots) RememberFolder(root);
                ShowLibrary(0,roots.Length==1?NormalFolder(roots[0]):null);
                Report("新增 "+n+" 部影片"+(skipped>0 ? " · 跳过 "+skipped+" 个链接或不可访问目录" : ""));
            }
            finally { scanning=false; Btn("Folder").IsEnabled=true; }
        }
        static string NormalFolder(string root)
        {
            string full=Path.GetFullPath(root);
            return full.Length>3?full.TrimEnd('\\'):full;
        }
        // Imported roots are listed in the sidebar; removing one there keeps the films.
        void RememberFolder(string root)
        {
            string full=NormalFolder(root);
            if(State.Folders.Any(x=>String.Equals(x,full,StringComparison.OrdinalIgnoreCase)))return;
            State.Folders.Add(full); Dirty();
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

        // ---- Wall state ----
        int filter,order,columns=4,wallColumns,wallShape=-1;
        List<Film> results=new List<Film>();
        List<LibraryRow> wall=new List<LibraryRow>();
        Film chosen, coverFilm;
        // filter|order|query|folder of the rows on screen; the same view keeps its scroll offset.
        string wallView;
        Func<Task> emptyMain, emptyAlt;

        // Card art loads when a realized card enters the tree (PosterStyle Loaded).
        void LoadPoster(object sender,RoutedEventArgs e)
        {
            var box=(Border)sender;
            var card=box.DataContext as MovieRow;
            if(card==null || (string)box.Tag==card.Film.Path)return;
            RequestImage(card.Film,box,card.Poster);
        }
        void Filter(int value) { filter=value; RefreshList(); }
        internal static List<Film> Query(IEnumerable<Film> films,int filter,int order,string query)
        {
            return Query(films,filter,order,query,null);
        }
        // filter: 0 all, 1 resume, 2 favourite, 3 watched, 4 not yet watched.
        internal static List<Film> Query(IEnumerable<Film> films,int filter,int order,string query,string folder)
        {
            var found=films.Where(f=>(filter==0 || (filter==1?f.Resume()>0:filter==2?f.Favorite:filter==4?!f.Watched:f.Watched)) &&
                (folder==null || InFolder(folder,f)) &&
                (query.Length==0 || f.Title().IndexOf(query,StringComparison.CurrentCultureIgnoreCase)>=0));
            if(order==1)return found.OrderByDescending(f=>f.Viewed).ToList();
            if(order==2)return found.OrderBy(f=>f.Title(),StringComparer.CurrentCultureIgnoreCase).ToList();
            var items=found.ToList(); items.Reverse();return items;
        }
        // 4K / FHD / HD from the picture height; a wide frame counts by its 16:9 height (3840×1600 is 4K).
        internal static string Quality(Film f)
        {
            if(f==null || f.H<=0) return "";
            int h=Math.Max(f.H,(int)Math.Round(f.W*9/16.0));
            return h>=2000?"4K":h>=1000?"FHD":h>=700?"HD":"";
        }
        void RefreshList()
        {
            string query=Search.Text.Trim();
            string view=filter+"|"+order+"|"+query+"|"+folderScope;
            bool same=view==wallView;
            var old=results;
            int oldIndex=chosen==null?-1:old.IndexOf(chosen);
            var found=Query(State.Films,filter,order,query,folderScope);
            columns=ColumnsFor(List.ActualWidth);
            bool unchanged=same && List.ItemsSource!=null && wallShape==State.WallView && wallColumns==columns &&
                found.Count==old.Count && found.SequenceEqual(old);
            results=found; wallView=view;
            // Keep the selection; if it left the results, take the film now at its place.
            if(chosen==null || !found.Contains(chosen))
                chosen=found.Count==0 ? null : same && oldIndex>=0 ? found[Math.Min(oldIndex,found.Count-1)] : found[0];
            PaintWallBar(query);
            if(unchanged)
                foreach(var card in cardOf.Values) { card.Selected=card.Film==chosen; card.Touch(); }
            else BuildWall(same);
            Details();
            PaintTitle(); PaintSidebar();
        }
        void PaintWallBar(string query)
        {
            for(int i=0;i<FilterTabs.Length;i++) Mark(Btn(FilterTabs[i]),i==filter);
            Text("LibOrderLabel").Text=OrderNames[Math.Max(0,Math.Min(2,order))];
            Btn("Order").ToolTip="排序：" + OrderNames[Math.Max(0,Math.Min(2,order))];
            Mark(Btn("LibShapeWide"),State.WallView!=1);
            Mark(Btn("LibShapePoster"),State.WallView==1);
            Text("LibCount").Text=results.Count+" 部";
            Show("LibScope",folderScope!=null);
            Text("LibScopeName").Text=folderScope==null ? "" : "文件夹 · "+FolderLabel(folderScope);
            Btn("LibScope").ToolTip=folderScope==null ? null : folderScope+"\n点击清除文件夹筛选";
            PaintEmpty(query);
        }
        // Empty wall: what is missing and one clear way on.
        void PaintEmpty(string query)
        {
            bool empty=results.Count==0;
            Show("Empty",empty);
            emptyMain=null; emptyAlt=null;
            if(!empty) return;
            string icon="\uE8B2", title, note, main, alt=null;
            if(!State.Films.Any(f=>f.Network==null))
            {
                title="片库里还没有影片"; note="添加本地影片或导入一个文件夹，也可以把视频直接拖进窗口。";
                main="添加本地影片"; emptyMain=OpenMedia; alt="导入文件夹"; emptyAlt=ImportFolder;
            }
            else if(query.Length>0)
            {
                icon="\uE721"; title="没有找到匹配影片";
                note="没有片名包含“"+query+"”的影片"+(filter!=0 || folderScope!=null ? "，筛选条件也会缩小范围。" : "。");
                main="清空搜索"; emptyMain=()=>{ Search.Clear(); List.Focus(); return Done; };
                if(filter!=0 || folderScope!=null) { alt="在全部影片中搜索"; emptyAlt=()=>{ filter=0; folderScope=null; RefreshList(); return Done; }; }
            }
            else if(filter!=0)
            {
                icon=new[]{"\uE8B2","\uE823","\uEB51","\uE930","\uE8B2"}[filter];
                title=new[]{"","暂无续播记录","还没有收藏影片","暂无已看影片","没有未看的影片"}[filter];
                note=new[]{"","看到一半的影片会出现在这里。","在影片详情或右键菜单里收藏喜欢的影片。",
                    "看完或标为已看的影片会出现在这里。","这里的影片都已经看过了。"}[filter];
                main="查看全部影片"; emptyMain=()=>{ Filter(0); return Done; };
            }
            else
            {
                string root=folderScope;
                icon="\uE8B7"; title="这个文件夹里还没有影片"; note=root;
                main="重新扫描"; emptyMain=()=>Directory.Exists(root) ? Scan(new[]{root}) : Missing(root);
                alt="查看全部影片"; emptyAlt=()=>{ ShowLibrary(0,null); return Done; };
            }
            Text("LibEmptyIcon").Text=icon;
            Text("EmptyHint").Text=title;
            Text("LibEmptyNote").Text=note ?? "";
            Btn("LibAdd").Content=main;
            Btn("LibEmptyAlt").Content=alt;
            Show("LibEmptyAlt",alt!=null);
        }
        Task Missing(string root)
        {
            Report("文件夹当前不可用 · "+root);
            return Done;
        }
        Task EmptyAction(bool alternative)
        {
            var action=alternative ? emptyAlt : emptyMain;
            return action!=null ? action() : OpenMedia();
        }

        // ---- Wall layout ----
        // Columns follow the list width: stills aim at about 200 DIP, posters at 140.
        int ColumnsFor(double width)
        {
            if(width<=0) width=WallEstimate();
            bool poster=State.WallView==1;
            double target=poster?140:200, least=poster?108:156, slot=22;
            int n=Math.Max(1,(int)Math.Round(width/(target+slot)));
            while(n>1 && width/n-slot<least) n--;
            return n;
        }
        // Before the first layout the list has no width yet.
        double WallEstimate()
        {
            double page=Window.ActualWidth-(sideCompact?68:232)-86;
            var side=El("LibDetail");
            if(side.Visibility==Visibility.Visible) page-=side.Width+20;
            return Math.Max(300,page+22);
        }
        void Reflow()
        {
            int n=ColumnsFor(List.ActualWidth);
            if(n==columns && n==wallColumns) return;
            columns=n;
            if(List.ItemsSource!=null) BuildWall(true);
        }
        ScrollViewer WallScroller()
        {
            var list=List;
            list.ApplyTemplate();
            return list.Template==null ? null : list.Template.FindName("WallScroll",list) as ScrollViewer;
        }
        void BuildWall(bool keepOffset)
        {
            var scroll=WallScroller();
            double offset=keepOffset && scroll!=null ? scroll.VerticalOffset : 0;
            bool poster=State.WallView==1;
            cardOf.Clear();
            var rows=new List<LibraryRow>();
            LibraryRow row=null;
            foreach(var f in results)
            {
                if(row==null || row.Cards.Count==columns)
                {
                    row=new LibraryRow{ Columns=columns, Cards=new List<MovieRow>(columns) };
                    rows.Add(row);
                }
                var card=new MovieRow{ Film=f, Poster=poster, Selected=f==chosen };
                row.Cards.Add(card);
                cardOf[f]=card;
            }
            wall=rows; wallColumns=columns; wallShape=State.WallView;
            List.ItemsSource=rows;
            if(scroll!=null)
            {
                if(keepOffset) scroll.ScrollToVerticalOffset(offset);
                else scroll.ScrollToTop();
            }
            ScrollToChosen();
        }
        void ScrollToChosen()
        {
            int i=chosen==null ? -1 : results.IndexOf(chosen);
            if(i>=0 && wallColumns>0 && i/wallColumns<wall.Count) List.ScrollIntoView(wall[i/wallColumns]);
        }
        // Moves the selection ring and the detail panel to another film.
        void Choose(Film f,bool scroll)
        {
            if(f==null) return;
            if(f!=chosen)
            {
                MovieRow card;
                if(chosen!=null && cardOf.TryGetValue(chosen,out card)) card.Selected=false;
                chosen=f;
                if(cardOf.TryGetValue(f,out card)) card.Selected=true;
                Details();
            }
            if(scroll) ScrollToChosen();
        }
        static MovieRow CardAt(object source)
        {
            var element=source as FrameworkElement;
            if(element!=null) return element.DataContext as MovieRow;
            var content=source as FrameworkContentElement;
            return content==null ? null : content.DataContext as MovieRow;
        }
        // The art button of a realized card, used to place the keyboard context menu.
        FrameworkElement CardElement(Film f)
        {
            MovieRow card;
            int i=f==null ? -1 : results.IndexOf(f);
            if(i<0 || wallColumns<=0 || i/wallColumns>=wall.Count || !cardOf.TryGetValue(f,out card)) return null;
            var row=List.ItemContainerGenerator.ContainerFromItem(wall[i/wallColumns]) as DependencyObject;
            return row==null ? null : FindCard(row,card);
        }
        static FrameworkElement FindCard(DependencyObject node,MovieRow card)
        {
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)
            {
                var child=VisualTreeHelper.GetChild(node,i);
                var button=child as Button;
                if(button!=null && button.DataContext==card) return button;
                var found=FindCard(child,card);
                if(found!=null) return found;
            }
            return null;
        }
        int PageRows()
        {
            double height=0;
            int i=chosen==null ? -1 : results.IndexOf(chosen);
            if(i>=0 && wallColumns>0 && i/wallColumns<wall.Count)
            {
                var row=List.ItemContainerGenerator.ContainerFromItem(wall[i/wallColumns]) as FrameworkElement;
                if(row!=null) height=row.ActualHeight;
            }
            var scroll=WallScroller();
            if(height<=0 || scroll==null) return 2;
            return Math.Max(1,(int)(scroll.ViewportHeight/height));
        }
        // Keyboard: arrows move by card and row, Home/End, PageUp/PageDown by a screen.
        int Step(Key key,int index,int count)
        {
            int n=Math.Max(1,wallColumns);
            switch(key)
            {
                case Key.Left: return Math.Max(0,index-1);
                case Key.Right: return Math.Min(count-1,index+1);
                case Key.Up: return index-n>=0 ? index-n : index;
                case Key.Down: return index+n<count ? index+n : index/n<(count-1)/n ? count-1 : index;
                case Key.Home: return 0;
                case Key.End: return count-1;
                case Key.PageUp: return Math.Max(index%n,index-n*PageRows());
                case Key.PageDown: return Math.Min(count-1,index+n*PageRows());
                default: return -1;
            }
        }
        ContextMenu cardMenu;
        MenuItem menuPlay, menuStart, menuStar, menuSeen, menuReveal;
        Film menuFilm;
        void LinkWall()
        {
            var list=List;
            // Select on press so a double click plays the card it started on.
            list.PreviewMouseLeftButtonDown+=(s,e)=>{
                var card=CardAt(e.OriginalSource);
                if(card!=null) Choose(card.Film,false);
                if(!list.IsKeyboardFocusWithin) list.Focus();
            };
            // UI Automation invokes the card button without mouse input.
            list.AddHandler(ButtonBase.ClickEvent,new RoutedEventHandler((s,e)=>{
                var card=CardAt(e.OriginalSource);
                if(card!=null) Choose(card.Film,false);
            }));
            list.MouseDoubleClick+=async (s,e)=>{
                var card=CardAt(e.OriginalSource);
                if(card==null || e.ChangedButton!=MouseButton.Left) return;
                Choose(card.Film,false);
                await Safe(()=>StartFilm(card.Film));
            };
            list.PreviewKeyDown+=async (s,e)=>{
                if(Keyboard.Modifiers!=ModifierKeys.None) return;
                if(e.Key==Key.Enter)
                {
                    e.Handled=true;
                    await Safe(()=>StartFilm(Highlighted));
                    return;
                }
                int index=chosen==null ? -1 : results.IndexOf(chosen);
                int next=Step(e.Key,Math.Max(0,index),results.Count);
                if(next<0 || results.Count==0) return;
                e.Handled=true;
                Choose(results[next],true);
            };
            list.SizeChanged+=(s,e)=>{ if(e.WidthChanged) Reflow(); };
            // The shell calls CompactLibrary before a sidebar change is laid out; check again once the page has its real width.
            El("LibraryPage").SizeChanged+=(s,e)=>{ if(e.WidthChanged) CompactLibrary(); };
            cardMenu=new ContextMenu();
            menuPlay=MenuEntry("播放","\uE768",async ()=>await Safe(()=>StartFilm(menuFilm)));
            menuStart=MenuEntry("从头播放","\uE72C",async ()=>await Safe(()=>PlayFromStart(menuFilm)));
            cardMenu.Items.Add(new Separator());
            menuStar=MenuEntry("收藏","\uEB51",()=>ToggleFavorite(menuFilm));
            menuSeen=MenuEntry("标为已看","\uE930",()=>ToggleSeen(menuFilm));
            cardMenu.Items.Add(new Separator());
            menuReveal=MenuEntry("打开所在文件夹","\uE838",()=>RevealFilm(menuFilm));
            cardMenu.Items.Add(new Separator());
            var forget=MenuEntry("从片库移除","\uE74D",()=>ForgetFilm(menuFilm));
            forget.SetResourceReference(Control.ForegroundProperty,"Err");
            list.ContextMenu=cardMenu;
            list.ContextMenuOpening+=(s,e)=>{
                bool keyboard=e.CursorLeft<0 && e.CursorTop<0;
                var card=keyboard ? null : CardAt(e.OriginalSource);
                Film f=keyboard ? chosen : card==null ? null : card.Film;
                if(f==null) { e.Handled=true; return; }
                Choose(f,keyboard);
                FillCardMenu(f);
                if(keyboard)
                {
                    // Keyboard (menu key, Shift+F10): open under the selected card.
                    e.Handled=true;
                    var target=CardElement(f);
                    cardMenu.PlacementTarget=target ?? (UIElement)list;
                    cardMenu.Placement=target!=null ? PlacementMode.Bottom : PlacementMode.Center;
                    cardMenu.IsOpen=true;
                }
                else
                {
                    cardMenu.PlacementTarget=list;
                    cardMenu.Placement=PlacementMode.MousePoint;
                }
            };
        }
        MenuItem MenuEntry(string header,string glyph,Action action)
        {
            var item=new MenuItem{ Header=header, Icon=MenuGlyph(glyph) };
            item.Click+=(s,e)=>action();
            cardMenu.Items.Add(item);
            return item;
        }
        static TextBlock MenuGlyph(string code)
        {
            var glyph=new TextBlock{ Text=code, FontSize=13 };
            glyph.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
            return glyph;
        }
        void FillCardMenu(Film f)
        {
            menuFilm=f;
            bool resume=f.Resume()>0;
            menuPlay.Header=resume ? "继续播放  "+Files.Clock(f.Resume()) : "播放";
            menuStart.Visibility=resume ? Visibility.Visible : Visibility.Collapsed;
            menuStar.Header=f.Favorite ? "取消收藏" : "收藏";
            menuStar.Icon=MenuGlyph(f.Favorite ? "\uEB52" : "\uEB51");
            menuSeen.Header=f.Watched ? "取消已看" : "标为已看";
            menuReveal.IsEnabled=f.Network==null;
        }
        void OpenOrderMenu()
        {
            var menu=new ContextMenu{ PlacementTarget=Btn("Order"), Placement=PlacementMode.Bottom };
            for(int i=0;i<OrderNames.Length;i++)
            {
                int value=i;
                var item=new MenuItem{ Header=OrderNames[i]+(i==2?"  A–Z":""), Icon=MenuGlyph(i==order ? "\uE73E" : "") };
                item.Click+=(s,e)=>{ order=value; RefreshList(); };
                menu.Items.Add(item);
            }
            menu.IsOpen=true;
        }
        void CardShape(int shape)
        {
            if(State.WallView==shape) return;
            State.WallView=shape; Dirty();
            RefreshList();
        }

        // ---- Film actions (detail panel and card menu) ----
        void ToggleFavorite(Film f)
        {
            if(f==null) return;
            f.Favorite=!f.Favorite; Dirty(); RefreshList();
        }
        void ToggleSeen(Film f)
        {
            if(f==null) return;
            f.Watched=!f.Watched; Dirty(); RefreshList();
        }
        async Task PlayFromStart(Film f)
        {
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
        }
        void ForgetFilm(Film f)
        {
            if (f==null) return;
            if (f==Player.Current && Player.Running) { Report("正在播放这部影片，请先切换影片再移除索引"); return; }
            State.Films.Remove(f); sizes.Remove(f.Path); RefreshList(); Dirty(); Report("已从片库移除，原文件保留");
        }
        void RevealFilm(Film f)
        {
            if(f==null || f.Network!=null) return;
            string explorer=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe");
            string folder=Path.GetDirectoryName(f.Path);
            string args=File.Exists(f.Path) ? "/select,"+Run.Quote(f.Path) : Directory.Exists(folder) ? Run.Quote(folder) : null;
            if(args==null) { Report("文件当前不可用"); return; }
            try { using(Process.Start(new ProcessStartInfo(explorer,args){UseShellExecute=false})) {} }
            catch(Exception e) { Report("无法打开资源管理器 · "+Files.Brief(e)); }
        }

        // Window-size layout: the detail card narrows, then hides; toolbar labels fold into icons.
        void CompactLibrary()
        {
            double width=El("LibraryPage").ActualWidth;
            if(width<=0) width=Window.ActualWidth-(sideCompact?68:232)-86;
            if(width<=0) return;
            double side=width>=1060 ? 340 : width>=900 ? 300 : width>=620 ? 264 : 0;
            if(side>0) El("LibDetail").Width=side;
            Show("LibDetail",side>0);
            Show("LibFolderLabel",width>=940);
            Show("LibOrderLabel",width>=820);
            Show("LibCount",width>=660);
        }
        // Called before the player page opens so decoded images can be released.
        void ReleaseLibrary()
        {
            List.ItemsSource=null; wall=new List<LibraryRow>(); wallColumns=0; cardOf.Clear(); results=new List<Film>();
            var cover=Find<Border>("Cover");
            cover.Tag=null; cover.Background=null; coverFilm=null;
        }
        void SelectFilm(Film f)
        {
            filter=0;folderScope=null;Search.Clear();
            chosen=f; RefreshList(); ScrollToChosen();
            Window.Dispatcher.BeginInvoke(DispatcherPriority.Input,new Action(()=>{ if(Page=="LibraryPage") List.Focus(); }));
        }
        void Details()
        {
            var f=Highlighted;
            bool has=f!=null;
            Show("FolderPolicy",has);
            updatingFolder=true;
            try {Combo("FolderScene").SelectedIndex=State.FolderChoice(f);}
            finally {updatingFolder=false;}
            Show("DetailActions",has); Show("Forget",has); Show("LibDetailBody",has); Show("LibBadges",has); Show("ResumeNote",has);
            Text("TitleDetail").Text=has ? f.Title() : "影片详情";
            Text("Meta").Text=has ? Played(f) : results.Count==0 ? "导入影片后，在这里查看详情" : "选择一部影片查看详情";
            Text("ResumeNote").Text=!has ? "" : SceneNames[(int)State.For(f).Scene] +
                (f.Custom!=null?" · 仅本片":State.FolderChoice(f)>0?" · 本目录":" · 默认") + (f.Resume()>0 ? "    续播至 "+Files.Clock(f.Resume()) : "");
            Text("FilePath").Text=has ? f.Path : "";
            Text("LibPlayLabel").Text=has && f.Resume()>0 ? "继续播放" : "播放";
            Show("PlayStart",has && f.Resume()>0);
            var star=Btn("Star");
            bool favorite=has && f.Favorite;
            star.Content=favorite ? "\uEB52" : "\uEB51";
            star.ToolTip=favorite ? "取消收藏" : "收藏";
            System.Windows.Automation.AutomationProperties.SetName(star,favorite ? "取消收藏" : "收藏");
            Mark(star,favorite);
            var seen=Btn("ToggleWatched");
            bool watched=has && f.Watched;
            seen.ToolTip=watched ? "取消已看，保留原来的进度" : "标为已看，保留原来的进度";
            System.Windows.Automation.AutomationProperties.SetName(seen,watched ? "取消已看" : "标为已看");
            Mark(seen,watched);
            Btn("LibReveal").IsEnabled=has && f.Network==null;
            PaintBadges(f);
            PaintFacts(f);
            var box=Find<Border>("Cover");
            if(f!=coverFilm || !has || (string)box.Tag!=f.Path)
            {
                box.Tag=null; box.Background=null; coverFilm=f;
                if(has) RequestImage(f,box);
            }
        }
        static string Played(Film f)
        {
            string text=f.Viewed>0 && f.Viewed<=DateTime.MaxValue.Ticks ? "上次播放 "+Ago(new DateTime(f.Viewed,DateTimeKind.Utc)) : "尚未播放";
            return f.Watched ? text+" · 已看完" : text;
        }
        static string Ago(DateTime when)
        {
            var span=DateTime.UtcNow-when;
            if(span.TotalMinutes<1) return "刚刚";
            if(span.TotalHours<1) return (int)span.TotalMinutes+" 分钟前";
            if(span.TotalDays<1) return (int)span.TotalHours+" 小时前";
            if(span.TotalDays<30) return (int)span.TotalDays+" 天前";
            return when.ToLocalTime().ToString("yyyy-MM-dd");
        }
        void PaintBadges(Film f)
        {
            var box=Find<WrapPanel>("LibBadges");
            box.Children.Clear();
            if(f==null) return;
            string quality=Quality(f);
            if(quality.Length>0) box.Children.Add(Badge(quality,true));
            if(f.W>0 && f.H>0) box.Children.Add(Badge(f.W+" × "+f.H,false));
            if(f.Fps>0) box.Children.Add(Badge(f.Fps.ToString("0.##")+" fps",false));
            if(f.Duration>0) box.Children.Add(Badge(Files.Clock(f.Duration),false));
            string ext=f.Network!=null ? "" : Path.GetExtension(f.Path).TrimStart('.').ToUpperInvariant();
            if(ext.Length>0) box.Children.Add(Badge(ext,false));
        }
        static Border Badge(string text,bool strong)
        {
            var tag=new Border{ Margin=new Thickness(0,0,6,6) };
            if(strong) tag.SetResourceReference(FrameworkElement.StyleProperty,"BadgeFill");
            else tag.SetResourceReference(FrameworkElement.StyleProperty,"BadgeLine");
            var label=new TextBlock{ Text=text };
            label.SetResourceReference(FrameworkElement.StyleProperty,"BadgeText");
            tag.Child=label;
            return tag;
        }
        void PaintFacts(Film f)
        {
            Text("LibInfoRes").Text=f!=null && f.W>0 && f.H>0 ? f.W+" × "+f.H : "—";
            Text("LibInfoFps").Text=f!=null && f.Fps>0 ? f.Fps.ToString("0.##")+" fps" : "—";
            Text("LibInfoTime").Text=f!=null && f.Duration>0 ? Files.Clock(f.Duration) : "—";
            Text("LibInfoSize").Text="—";
            if(f!=null && f.Network==null) PaintSize(f);
        }
        async void PaintSize(Film f)
        {
            long bytes;
            if(!sizes.TryGetValue(f.Path,out bytes))
            {
                string path=f.Path;
                bytes=await Task.Run(()=>{
                    try { var info=new FileInfo(path); return info.Exists ? info.Length : -1L; }
                    catch(Exception) { return -1L; }
                });
                if(sizes.Count>=4096) sizes.Clear();
                sizes[path]=bytes;
            }
            if(closing || chosen!=f) return;
            Text("LibInfoSize").Text=bytes<0 ? "文件不可用" : Bytes(bytes);
        }
        static string Bytes(long n)
        {
            if(n>=1L<<30) return (n/(double)(1L<<30)).ToString("0.00")+" GB";
            if(n>=1L<<20) return (n/(double)(1L<<20)).ToString("0.0")+" MB";
            if(n>=1L<<10) return (n/(double)(1L<<10)).ToString("0")+" KB";
            return n+" B";
        }
    }
}
