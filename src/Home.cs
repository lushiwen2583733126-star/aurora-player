// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Aurora
{
    // Home page: a wallpaper hero featuring the recently played films (dots switch
    // between up to five), one-row shelves for 继续观看 / 最近添加 / 收藏 and the
    // default quality cards. Home() runs on navigation, engine checks, monitor and
    // scene changes, so a shelf is rebuilt only when the films it shows change.
    sealed partial class Shell
    {
        readonly Button[] modes=new Button[5];
        readonly TextBlock[] homeModeIcons=new TextBlock[5];
        readonly Border[] homeModeChips=new Border[5];
        Film featured;
        List<Film> homeRecent=new List<Film>();
        long homeStamp;
        string homeWall;
        int homeColumns=4;
        // Per shelf (0 继续观看, 1 最近添加, 2 收藏): what it shows and the covers it asked for.
        readonly string[] homeShelfKeys=new string[3];
        readonly List<Border>[] homeCovers={ new List<Border>(),new List<Border>(),new List<Border>() };
        // Cards are at least HomeCardMin wide with HomeCardGap between them. HomeInset is the
        // page's side margins plus the scroll bar, which always keeps its column.
        const double HomeCardMin=220, HomeCardGap=16, HomeInset=26+16+10;
        const int HomeMaxColumns=8;
        // Fixed colours painted on thumbnails.
        static readonly Brush HomeShadeBrush=HomeShade();
        static readonly Brush HomeCornerFill=Color("#A6101114"), HomeHeart=Color("#FFFF5C7A"),
            HomeRailInk=Color("#47FFFFFF"), HomeCaptionInk=Color("#D9FFFFFF");

        void LinkHome()
        {
            OnTask("Start",async ()=>{
                if (!Ready || Checking) { Report("正在检查播放环境，请稍候"); return; }
                if (Profile==null) ShowSetup();
                else if (featured!=null) await StartFilm(featured);
                else await OpenMedia();
            });
            OnTask("Secondary",async ()=>{
                if (Profile==null && Ready) await BindLocal();
                else if (featured!=null) { ShowLibrary(0,null); SelectFilm(featured); }
                else await ImportFolder();
            });
            On("HomeResumeAll",()=>ShowLibrary(1,null));
            On("AllMovies",()=>ShowLibrary(0,null));
            On("HomeFavoritesAll",()=>ShowLibrary(2,null));
            On("Advanced",()=>Navigate("SettingsPage"));
            On("PrevSky",()=>ShiftWall(-1)); On("NextSky",()=>ShiftWall(1));
            // The page gets its real size only after Navigate ran Home(); lay it out again then.
            Find<ScrollViewer>("HomeScroll").SizeChanged+=(s,e)=>CompactHome();
            var scenes=Find<UniformGrid>("Scenes");
            for(int i=0;i<modes.Length;i++)
            {
                int index=i;
                var btn=new Button{ Margin=new Thickness(HomeCardGap/2,0,HomeCardGap/2,0) };
                btn.SetResourceReference(FrameworkElement.StyleProperty,"CardButton");
                btn.SetResourceReference(Control.BackgroundProperty,"Bg.Raised");
                AutomationProperties.SetName(btn,SceneNames[i]);
                var frame=new Border{ CornerRadius=new CornerRadius(12), BorderThickness=new Thickness(1), Padding=new Thickness(14,13,12,14) };
                frame.SetResourceReference(Border.BorderBrushProperty,"Line");
                var head=new DockPanel();
                var chip=new Border{ Width=28, Height=28, CornerRadius=new CornerRadius(8), Margin=new Thickness(0,0,10,0) };
                var icon=new TextBlock{ Text=SceneIcons[i], FontSize=14 };
                icon.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
                chip.Child=icon;
                head.Children.Add(chip);
                if(i==(int)Scene.Film)btn.ToolTip="二次元 3D 建模与真人视频 · 低帧率 SDR 可选 DLSS 5 + 超分";
                var heading=new TextBlock{ Text=SceneNames[i], FontSize=14, FontWeight=FontWeights.SemiBold,
                    VerticalAlignment=VerticalAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis };
                head.Children.Add(heading);
                if(i==(int)Scene.Film)head.SizeChanged+=(s,e)=>chip.Visibility=e.NewSize.Width<147?Visibility.Collapsed:Visibility.Visible;
                var note=new TextBlock{ Text=SceneNotes[i], Margin=new Thickness(1,10,0,0) };
                note.SetResourceReference(FrameworkElement.StyleProperty,"Caption");
                var stack=new StackPanel();
                stack.Children.Add(head);
                stack.Children.Add(note);
                frame.Child=stack;
                btn.Content=frame;
                btn.Click+=(s,e)=>{
                    State.Defaults.Scene=(Scene)index;
                    Player.RetryNeural();
                    State.Defaults.ManualShader=0;
                    Changed(true); Home();
                    Report("默认画质已切换为"+SceneNames[index]+"，保留已有的单片设置");
                };
                modes[i]=btn; homeModeIcons[i]=icon; homeModeChips[i]=chip;
                scenes.Children.Add(btn);
            }
        }

        public void Home()
        {
            var recent=State.Films.Where(x=>x.Viewed>0).OrderByDescending(x=>x.Viewed).Take(5).ToList();
            long stamp=recent.Count>0 ? recent[0].Viewed : 0;
            // A film played since, or a changed set, starts the switcher at the newest again.
            if (stamp!=homeStamp || !recent.SequenceEqual(homeRecent))
            {
                homeStamp=stamp; homeRecent=recent;
                featured=recent.FirstOrDefault();
                HomeDots();
            }
            HomeHero();
            for (int i=0;i<modes.Length;i++)
            {
                bool on=(int)State.Defaults.Scene==i;
                Mark(modes[i],on);
                homeModeIcons[i].SetResourceReference(TextBlock.ForegroundProperty,on?"Accent.Ink":"Ink.2");
                homeModeChips[i].SetResourceReference(Border.BackgroundProperty,on?"Accent.Soft":"Ctl.Base");
            }
            DrawWall();
            CompactHome();
            HomeShelves();
        }

        // Hero text and buttons for the featured film, or for the setup and empty states.
        void HomeHero()
        {
            bool need=Profile==null && Ready;
            var f=featured;
            Text("HeroTag").Text=need?"A U R O R A    /    S E T U P":f!=null ? "最 近 播 放" : "A U R O R A    /    P L A Y E R";
            Text("HeroTitle").Text=need ? "准备放映" : f==null ? "极光放映室" : f.Title();
            Text("HeroNote").Text=need ? "首次使用获取官方 mpv 内核，之后可以离线播放。" :
                f==null ? "拖入本地影片，或按 Ctrl + L 打开网络视频" :
                (f.Resume()>0?"上次看到 "+Files.Clock(f.Resume())+"   ·   ":"") + f.Detail();
            Text("StartIcon").Text=need ? "\uE896" : "\uF5B0";
            Text("StartLabel").Text=need?"获取播放内核":f==null?"打开影片":Player.Running && f==Player.Current?"返回播放":f.Resume()>0?"继续播放":"重新播放";
            // Secondary: bind a local mpv.exe, import a folder, or show the film in the library.
            string label=need ? "已有 mpv.exe" : f==null ? "导入文件夹" : null;
            var second=Btn("Secondary");
            Text("HomeSecondaryIcon").Text=need ? "\uE8B7" : f==null ? "\uE8F4" : "\uE946";
            Text("HomeSecondaryLabel").Text=label ?? "";
            Show("HomeSecondaryLabel",label!=null);
            second.Padding=label!=null ? new Thickness(16,0,19,0) : new Thickness(0);
            second.ToolTip=need ? "选择本机已有的 mpv.exe 作为播放内核" : f==null ? "导入文件夹，会一并扫描子目录" : "在片库中查看影片详情";
            AutomationProperties.SetName(second,label ?? "影片详情");
            var dots=Find<StackPanel>("HomeDots");
            for (int i=0;i<dots.Children.Count;i++)
            {
                var dot=(Button)dots.Children[i];
                bool on=homeRecent[i]==f;
                Mark(dot,on);
                HomeDotWidth(dot,on?34:14);
            }
            // The setup hero shows no film, so there is nothing to switch.
            Show("HomeDots",dots.Children.Count>0 && !need);
        }
        // One dot per recent film; none when there is nothing to switch between.
        void HomeDots()
        {
            var dots=Find<StackPanel>("HomeDots");
            dots.Children.Clear();
            if (homeRecent.Count>=2)
                for (int i=0;i<homeRecent.Count;i++)
                {
                    var film=homeRecent[i];
                    var dot=new Button{ ToolTip=film.Title() };
                    dot.SetResourceReference(FrameworkElement.StyleProperty,"HomeDot");
                    AutomationProperties.SetAutomationId(dot,"HomeDot"+(i+1));
                    AutomationProperties.SetName(dot,film.Title());
                    dot.Click+=(s,e)=>HomeFeature(film);
                    dots.Children.Add(dot);
                }
        }
        void HomeFeature(Film film)
        {
            if (film==featured) return;
            featured=film;
            HomeHero();
            Reveal(El("HomeHeroCopy"));
        }
        void HomeDotWidth(Button dot,double width)
        {
            double from=dot.ActualWidth;
            dot.Width=width;
            if (State.ReduceMotion || !dot.IsLoaded || from<=0 || Math.Abs(from-width)<.5)
            {
                dot.BeginAnimation(FrameworkElement.WidthProperty,null);
                return;
            }
            dot.BeginAnimation(FrameworkElement.WidthProperty,new DoubleAnimation(from,width,TimeSpan.FromMilliseconds(200)){
                EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut}, FillBehavior=FillBehavior.Stop });
        }

        // Shelves show one row each, as many cards as fit (at most 3 × 8 cover requests).
        void HomeShelves()
        {
            var local=State.Films.Where(f=>f.Network==null).ToList();
            var newest=Enumerable.Reverse(local).ToList();
            HomeShelf(0,El("HomeResume"),Find<UniformGrid>("HomeResumeTiles"),Text("HomeResumeCount"),
                local.Where(f=>f.Resume()>0).OrderByDescending(f=>f.Viewed).ToList(),true);
            HomeShelf(1,El("Shelf"),Find<UniformGrid>("Tiles"),Text("HomeRecentCount"),newest,false);
            HomeShelf(2,El("HomeFavorites"),Find<UniformGrid>("HomeFavoritesTiles"),Text("HomeFavoritesCount"),
                newest.Where(f=>f.Favorite).ToList(),false);
        }
        void HomeShelf(int slot,FrameworkElement shelf,UniformGrid tiles,TextBlock count,List<Film> films,bool wide)
        {
            shelf.Visibility=films.Count>0 ? Visibility.Visible : Visibility.Collapsed;
            count.Text=films.Count.ToString();
            var shown=films.Take(homeColumns).ToList();
            string key=HomeShelfKey(shown);
            if (key==homeShelfKeys[slot]) return;
            HomeClearShelf(slot,tiles);
            homeShelfKeys[slot]=key;
            tiles.Columns=homeColumns;
            foreach (var film in shown) tiles.Children.Add(HomeCard(film,wide,homeCovers[slot]));
        }
        // Everything a card shows, plus whether covers can be made yet (they need a kernel).
        string HomeShelfKey(List<Film> shown)
        {
            var key=new StringBuilder();
            key.Append(homeColumns).Append(Profile!=null?'+':'-').Append(officialValid?'+':'-');
            foreach (var f in shown)
                key.Append('\n').Append(f.Path).Append('|').Append(f.Resume()).Append('|').Append(f.Duration).Append('|')
                   .Append(f.Favorite?'f':'-').Append(f.Watched?'w':'-').Append(f.H);
            return key.ToString();
        }
        void HomeClearShelf(int slot,UniformGrid tiles)
        {
            // A cleared Tag makes RequestImage drop covers that are still on their way.
            foreach (var cover in homeCovers[slot]) cover.Tag=null;
            homeCovers[slot].Clear();
            tiles.Children.Clear();
            homeShelfKeys[slot]=null;
        }
        // A 16:9 card. Wide cards (继续观看) carry title, time left and progress on the
        // picture; the others put title and state under it.
        Button HomeCard(Film film,bool wide,List<Border> requested)
        {
            var btn=new Button{ Margin=new Thickness(HomeCardGap/2,0,HomeCardGap/2,0), ToolTip=film.Title() };
            btn.SetResourceReference(FrameworkElement.StyleProperty,"CardButton");
            AutomationProperties.SetName(btn,film.Title());
            var art=new Grid();
            // The Viewbox gives the picture its 16:9 height at whatever width the column has.
            art.Children.Add(new Viewbox{ Child=new Border{ Width=16, Height=9 } });
            var blank=new Border{ CornerRadius=new CornerRadius(12) };
            blank.SetResourceReference(Border.BackgroundProperty,"Bg.Sunken");
            var glyph=new TextBlock{ Text="\uE8B2", FontSize=22 };
            glyph.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
            glyph.SetResourceReference(TextBlock.ForegroundProperty,"Ink.4");
            blank.Child=glyph;
            art.Children.Add(blank);
            var cover=new Border{ CornerRadius=new CornerRadius(12) };
            art.Children.Add(cover);
            requested.Add(cover);
            if (wide) art.Children.Add(new Border{ CornerRadius=new CornerRadius(12), Background=HomeShadeBrush });
            string badge=film.H>=2160 ? "4K" : film.H>=1080 ? "FHD" : film.H>=720 ? "HD" : null;
            if (badge!=null)
            {
                var tag=new Border{ Margin=new Thickness(10,10,0,0), HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment=VerticalAlignment.Top };
                tag.SetResourceReference(FrameworkElement.StyleProperty,"BadgeImage");
                var text=new TextBlock{ Text=badge };
                text.SetResourceReference(FrameworkElement.StyleProperty,"BadgeText");
                tag.Child=text;
                art.Children.Add(tag);
            }
            if (film.Favorite || film.Watched)
            {
                var marks=new StackPanel{ Orientation=Orientation.Horizontal, HorizontalAlignment=HorizontalAlignment.Right,
                    VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(0,8,8,0) };
                if (film.Favorite) marks.Children.Add(HomeCorner("\uEB52",HomeHeart,"已收藏"));
                if (film.Watched) marks.Children.Add(HomeCorner("\uE73E",Brushes.White,"已看"));
                art.Children.Add(marks);
            }
            double resume=film.Resume();
            if (wide)
            {
                var caption=new StackPanel{ VerticalAlignment=VerticalAlignment.Bottom, Margin=new Thickness(12,0,12,11) };
                var line=new DockPanel();
                double left=film.Duration>0 ? film.Duration-resume : 0;
                var time=new TextBlock{ Text=left>0 ? "剩余 "+Files.Clock(left) : "看到 "+Files.Clock(resume), FontSize=12,
                    Foreground=HomeCaptionInk, Margin=new Thickness(10,0,0,1), VerticalAlignment=VerticalAlignment.Bottom };
                DockPanel.SetDock(time,Dock.Right);
                line.Children.Add(time);
                line.Children.Add(new TextBlock{ Text=film.Title(), FontSize=14, FontWeight=FontWeights.SemiBold, Foreground=Brushes.White,
                    TextTrimming=TextTrimming.CharacterEllipsis, VerticalAlignment=VerticalAlignment.Bottom });
                caption.Children.Add(line);
                if (film.Duration>0) caption.Children.Add(HomeRail(resume/film.Duration,new Thickness(0,8,0,0)));
                art.Children.Add(caption);
                btn.Content=art;
            }
            else
            {
                if (resume>0 && film.Duration>0) art.Children.Add(HomeRail(resume/film.Duration,new Thickness(10,0,10,9)));
                var card=new StackPanel();
                card.Children.Add(art);
                card.Children.Add(new TextBlock{ Text=film.Title(), FontSize=14, FontWeight=FontWeights.SemiBold,
                    TextTrimming=TextTrimming.CharacterEllipsis, Margin=new Thickness(2,10,2,0) });
                var note=new TextBlock{ Text=HomeCardNote(film), Margin=new Thickness(2,3,2,2) };
                note.SetResourceReference(FrameworkElement.StyleProperty,"Caption");
                card.Children.Add(note);
                btn.Content=card;
            }
            btn.Click+=async (s,e)=>await Safe(()=>StartFilm(film));
            HomeCardMenu(btn,film);
            RequestImage(film,cover);
            return btn;
        }
        static string HomeCardNote(Film f)
        {
            string length=f.Duration>0 ? Files.Clock(f.Duration) : "";
            if (f.Resume()>0) return "续播 "+Files.Clock(f.Resume())+(length.Length>0 ? "  /  "+length : "");
            if (f.Watched) return length.Length>0 ? "已看  ·  "+length : "已看";
            return length.Length>0 ? length : "尚未播放";
        }
        // Thin progress rail: translucent track, accent fill.
        static FrameworkElement HomeRail(double part,Thickness margin)
        {
            part=Math.Max(.02,Math.Min(1,part));
            var rail=new Grid{ Height=3, Margin=margin, VerticalAlignment=VerticalAlignment.Bottom };
            rail.ColumnDefinitions.Add(new ColumnDefinition{ Width=new GridLength(part,GridUnitType.Star) });
            rail.ColumnDefinitions.Add(new ColumnDefinition{ Width=new GridLength(1-part,GridUnitType.Star) });
            var track=new Border{ CornerRadius=new CornerRadius(1.5), Background=HomeRailInk };
            Grid.SetColumnSpan(track,2);
            rail.Children.Add(track);
            var done=new Border{ CornerRadius=new CornerRadius(1.5) };
            done.SetResourceReference(Border.BackgroundProperty,"Accent");
            rail.Children.Add(done);
            return rail;
        }
        // Small round mark in the picture's top-right corner (favourite, watched).
        static Border HomeCorner(string glyph,Brush ink,string tip)
        {
            var text=new TextBlock{ Text=glyph, FontSize=11, Foreground=ink, HorizontalAlignment=HorizontalAlignment.Center };
            text.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
            return new Border{ Width=24, Height=24, CornerRadius=new CornerRadius(12), Background=HomeCornerFill,
                Margin=new Thickness(4,0,0,0), ToolTip=tip, Child=text };
        }
        static Brush HomeShade()
        {
            var brush=new LinearGradientBrush{ StartPoint=new Point(0,0), EndPoint=new Point(0,1) };
            brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x38,0,0,0),0));
            brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0,0,0,0),.3));
            brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0,0,0,0),.42));
            brush.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xC0,0,0,0),1));
            brush.Freeze();
            return brush;
        }
        void HomeCardMenu(Button card,Film film)
        {
            var menu=new ContextMenu();
            var play=HomeMenuItem("播放","\uF5B0");
            play.Click+=async (s,e)=>await Safe(()=>StartFilm(film));
            var restart=HomeMenuItem("从头播放","\uE892");
            restart.Click+=async (s,e)=>await Safe(()=>HomePlayFromStart(film));
            var reveal=HomeMenuItem("在片库中显示","\uE8B2");
            reveal.Click+=(s,e)=>{ ShowLibrary(0,null); SelectFilm(film); };
            var love=HomeMenuItem("收藏","\uEB51");
            love.Click+=(s,e)=>{
                film.Favorite=!film.Favorite; Dirty(); Home();
                Report((film.Favorite?"已收藏 · ":"已取消收藏 · ")+film.Title());
            };
            var seen=HomeMenuItem("标为已看","\uE930");
            seen.Click+=(s,e)=>{
                film.Watched=!film.Watched; Dirty(); Home();
                Report((film.Watched?"已标为已看 · ":"已取消已看 · ")+film.Title());
            };
            menu.Items.Add(play); menu.Items.Add(restart); menu.Items.Add(reveal);
            menu.Items.Add(new Separator());
            menu.Items.Add(love); menu.Items.Add(seen);
            card.ContextMenu=menu;
            // The entries follow the film's state each time the menu opens.
            card.ContextMenuOpening+=(s,e)=>{
                restart.Visibility=film.Resume()>0 || (Player.Running && Player.Current==film) ? Visibility.Visible : Visibility.Collapsed;
                love.Header=film.Favorite ? "取消收藏" : "收藏";
                ((TextBlock)love.Icon).Text=film.Favorite ? "\uEB52" : "\uEB51";
                seen.Header=film.Watched ? "取消已看" : "标为已看";
            };
        }
        static MenuItem HomeMenuItem(string header,string glyph)
        {
            var icon=new TextBlock{ Text=glyph, FontSize=14 };
            icon.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
            return new MenuItem{ Header=header, Icon=icon };
        }
        // The library's 从头播放 (PlayStart in Media.cs): seek the playing film to 0, or open
        // it at 0 and keep the saved position if it did not open.
        async Task HomePlayFromStart(Film f)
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

        void DrawWall()
        {
            int n=State.Wall;
            int width=Math.Min(2400,Math.Max(960,(int)(Window.Width*VisualTreeHelper.GetDpi(Window).DpiScaleX)));
            string key=WallFile(n)+"|"+width;
            var sky=Find<Border>("Sky");
            // Home() runs often; decode and assign the wallpaper only when it changed.
            if (key!=homeWall || !(sky.Background is ImageBrush))
            {
                sky.Background=WallBrush(n,width);
                homeWall=key;
            }
            Text("WallName").Text=WallName(n)+"   "+(n+1)+" / "+WallCount;
        }
        void ShiftWall(int delta)
        {
            State.Wall=(State.Wall+delta+WallCount)%WallCount;
            lastWall=clock.Elapsed.TotalSeconds;
            DrawWall(); Dirty();
        }
        // Window-size layout: hero height (half the visible page, 300-520), title size and
        // the number of cards per shelf.
        void CompactHome()
        {
            var scroll=Find<ScrollViewer>("HomeScroll");
            double width=scroll.ActualWidth>0 ? scroll.ActualWidth-HomeInset : Math.Max(560,HomeExtent(Window.ActualWidth,Window.Width)-340);
            double height=scroll.ActualHeight>0 ? scroll.ActualHeight : Math.Max(400,HomeExtent(Window.ActualHeight,Window.Height)-190);
            double hero=Math.Round(Math.Max(300,Math.Min(520,height*.5)));
            Find<Border>("Sky").Height=hero;
            bool narrow=width<800;
            var title=Text("HeroTitle");
            title.FontSize=narrow ? 34 : width>=1400 && hero>=420 ? 46 : 40;
            title.MaxWidth=Math.Max(320,width*.62);
            Text("HeroNote").MaxWidth=Math.Min(600,Math.Max(300,width*.56));
            El("HeroContent").Margin=narrow ? new Thickness(28,0,28,22) : new Thickness(36,0,36,26);
            int columns=Math.Max(1,Math.Min(HomeMaxColumns,(int)((width+HomeCardGap)/(HomeCardMin+HomeCardGap))));
            if (columns!=homeColumns)
            {
                homeColumns=columns;
                if (Page=="Home") HomeShelves();
            }
        }
        static double HomeExtent(double actual,double set) { return actual>0 ? actual : Double.IsNaN(set) ? 1190 : set; }
        // Called before the player page opens so decoded images can be released.
        void ReleaseHome()
        {
            Find<Border>("Sky").SetResourceReference(Border.BackgroundProperty,"Bg.Sunken");
            homeWall=null;
            HomeClearShelf(0,Find<UniformGrid>("HomeResumeTiles"));
            HomeClearShelf(1,Find<UniformGrid>("Tiles"));
            HomeClearShelf(2,Find<UniformGrid>("HomeFavoritesTiles"));
        }
    }
}
