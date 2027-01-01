// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace Aurora
{
    // Left navigation: pages, library shortcuts with counts, imported folders and a
    // short engine status. Library filters live in Media.cs (filter, folderScope).
    sealed partial class Shell
    {
        bool sideDirty=true, sidePlaying, sideCompact, sideShaped;
        string folderSignature, sideSignalKey;
        void LinkSidebar()
        {
            On("SideResume",()=>ShowLibrary(1,null));
            On("SideFavorites",()=>ShowLibrary(2,null));
            On("SideSeen",()=>ShowLibrary(3,null));
            OnTask("SideAddFolder",ImportFolder);
            OnTask("ImportTop",ImportFolder);
            On("ThemeToggle",()=>SetTheme(darkTheme?"light":"dark"));
            On("PlayerBack",()=>Navigate(returnPage==null || returnPage=="Player" ? "Home" : returnPage));
        }
        // Opens the library with a filter (0 all, 1 resume, 2 favourites, 3 watched, 4 unwatched)
        // and an optional imported folder.
        void ShowLibrary(int which,string folder)
        {
            filter=which; folderScope=folder;
            if(Search.Text.Length>0) Search.Clear();
            Navigate("LibraryPage");
        }
        static string FolderLabel(string root)
        {
            string name=System.IO.Path.GetFileName(root.TrimEnd('\\'));
            return String.IsNullOrEmpty(name)?root:name;
        }
        static bool InFolder(string root,Film film)
        {
            if(film==null || film.Network!=null || String.IsNullOrEmpty(film.Path))return false;
            string prefix=root.EndsWith("\\",StringComparison.Ordinal)?root:root+"\\";
            return film.Path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase);
        }
        void PaintSidebar()
        {
            if(closing)return;
            sideDirty=false; sidePlaying=Player.Running;
            bool library=Page=="LibraryPage" && folderScope==null;
            Mark(Btn("ToHome"),Page=="Home");
            Mark(Btn("ToLibrary"),library && filter==0);
            Mark(Btn("ToPlayer"),Page=="Player");
            Mark(Btn("ToSettings"),Page=="SettingsPage");
            Mark(Btn("SideResume"),library && filter==1);
            Mark(Btn("SideFavorites"),library && filter==2);
            Mark(Btn("SideSeen"),library && filter==3);
            int all=0,resume=0,favorite=0,seen=0;
            foreach(var f in State.Films)
            {
                if(f.Network!=null)continue;
                all++;
                if(f.Resume()>0)resume++;
                if(f.Favorite)favorite++;
                if(f.Watched)seen++;
            }
            Count("SideCountAll",all); Count("SideCountResume",resume);
            Count("SideCountFavorites",favorite); Count("SideCountSeen",seen);
            Show("SidePlaying",sidePlaying && !sideCompact);
            PaintFolders();
            PaintSideStatus();
        }
        void Count(string name,int n)
        {
            var text=Text(name);
            text.Text=n>0?n.ToString():"";
            text.Visibility=!sideCompact && n>0?Visibility.Visible:Visibility.Collapsed;
        }
        void PaintFolders()
        {
            var counts=State.Folders.Select(root=>State.Films.Count(f=>InFolder(root,f))).ToArray();
            string signature=String.Join("|",State.Folders)+"#"+String.Join(",",counts)+"#"+(Page=="LibraryPage"?folderScope:null)+"#"+sideCompact;
            Show("SideFoldersEmpty",State.Folders.Count==0 && !sideCompact);
            if(signature==folderSignature)return;
            folderSignature=signature;
            var list=Find<StackPanel>("SideFolders");
            list.Children.Clear();
            for(int i=0;i<State.Folders.Count;i++) list.Children.Add(FolderButton(State.Folders[i],counts[i]));
        }
        Button FolderButton(string root,int count)
        {
            var btn=new Button{ToolTip=root,HorizontalContentAlignment=sideCompact?HorizontalAlignment.Center:HorizontalAlignment.Stretch};
            btn.SetResourceReference(FrameworkElement.StyleProperty,"Nav");
            var dock=new DockPanel();
            var icon=new TextBlock{Text="\uE8B7",Tag="icon",Width=20,FontSize=15,Margin=new Thickness(0,0,sideCompact?0:12,0)};
            icon.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
            dock.Children.Add(icon);
            var number=new TextBlock{Text=count>0?count.ToString():"",Tag="count",Margin=new Thickness(8,0,2,0),
                Visibility=sideCompact||count==0?Visibility.Collapsed:Visibility.Visible};
            number.SetResourceReference(FrameworkElement.StyleProperty,"Caption");
            DockPanel.SetDock(number,Dock.Right);
            dock.Children.Add(number);
            dock.Children.Add(new TextBlock{Text=FolderLabel(root),Tag="label",VerticalAlignment=VerticalAlignment.Center,
                TextTrimming=TextTrimming.CharacterEllipsis,Visibility=sideCompact?Visibility.Collapsed:Visibility.Visible});
            btn.Content=dock;
            Mark(btn,Page=="LibraryPage" && String.Equals(folderScope,root,StringComparison.OrdinalIgnoreCase));
            btn.Click+=(s,e)=>ShowLibrary(0,root);
            var menu=new ContextMenu();
            var open=new MenuItem{Header="在资源管理器中打开"};
            open.Click+=(s,e)=>{
                if(!Directory.Exists(root)){Report("文件夹当前不可用");return;}
                Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"explorer.exe"),Run.Quote(root)){UseShellExecute=false});
            };
            var rescan=new MenuItem{Header="重新扫描新增影片"};
            rescan.Click+=async (s,e)=>{
                if(!Directory.Exists(root)){Report("文件夹当前不可用");return;}
                await Safe(()=>Scan(new[]{root}));
            };
            var remove=new MenuItem{Header="从侧栏移除（保留片库记录）"};
            remove.Click+=(s,e)=>{
                State.Folders.RemoveAll(x=>String.Equals(x,root,StringComparison.OrdinalIgnoreCase));
                if(String.Equals(folderScope,root,StringComparison.OrdinalIgnoreCase)) folderScope=null;
                Dirty(); PaintSidebar();
                if(Page=="LibraryPage") RefreshList();
            };
            menu.Items.Add(open); menu.Items.Add(rescan); menu.Items.Add(new Separator()); menu.Items.Add(remove);
            btn.ContextMenu=menu;
            return btn;
        }
        void PaintSideStatus()
        {
            string text, key;
            if(Checking){ text="正在检测播放环境"; key="Ink.4"; }
            else if(Profile==null){ text=Ready?"需要获取播放内核":"正在检查播放环境"; key=Ready?"Warn":"Ink.4"; }
            else { text=(Player.Running?"正在播放  ·  ":"已就绪  ·  ")+Profile.Version; key=Player.Running?"Ok":"Accent"; }
            SetText(Text("SideStatus"),text);
            SetTip(Text("SideStatus"),text);
            if(sideSignalKey!=key)
            {
                sideSignalKey=key;
                Find<Ellipse>("SideSignal").SetResourceReference(Shape.FillProperty,key);
            }
        }
        // Narrow windows keep only the icons.
        void SideCompact(bool on)
        {
            if(sideCompact==on && sideShaped)return;
            sideCompact=on; sideShaped=true;
            El("Sidebar").Width=on?68:232;
            Collapse(El("Sidebar"),on);
            folderSignature=null;
            PaintSidebar();
        }
        static void Collapse(DependencyObject node,bool hide)
        {
            foreach(object child in LogicalTreeHelper.GetChildren(node))
            {
                var element=child as FrameworkElement;
                if(element==null)continue;
                var tag=element.Tag as string;
                if(tag=="label" || tag=="section") element.Visibility=hide?Visibility.Collapsed:Visibility.Visible;
                else if(tag=="count" && hide) element.Visibility=Visibility.Collapsed;
                else if(tag=="icon") element.Margin=new Thickness(0,0,hide?0:12,0);
                var row=element as Button;
                if(row!=null && row.Content is DockPanel)
                    row.HorizontalContentAlignment=hide?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
                Collapse(element,hide);
            }
        }
    }
}
