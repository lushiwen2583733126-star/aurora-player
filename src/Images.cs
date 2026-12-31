// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Aurora
{
    sealed partial class Shell
    {
        static ImageSource Picture(string path,int decode)
        {
            using (var stream=File.OpenRead(path))
            {
                var pic=new BitmapImage();
                pic.BeginInit();
                pic.CacheOption=BitmapCacheOption.OnLoad;
                pic.CreateOptions=BitmapCreateOptions.IgnoreColorProfile;
                pic.DecodePixelWidth=decode;
                pic.StreamSource=stream;
                pic.EndInit();
                pic.Freeze();
                return pic;
            }
        }
        static ImageBrush Cover(ImageSource source)
        {
            var image=new ImageBrush(source){Stretch=Stretch.UniformToFill,AlignmentX=AlignmentX.Center,AlignmentY=AlignmentY.Center};
            image.Freeze(); return image;
        }
        static string Thumbnail(string exe,string video)
        {
            var source=new FileInfo(video);
            if (!source.Exists) return null;
            string dir=Path.Combine(Files.Cache,"covers");
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,Files.Key(video+":"+source.LastWriteTimeUtc.Ticks+":"+source.Length)+".jpg");
            if (File.Exists(path)) return path;
            string work=Path.Combine(dir,Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var args=new[]{"--no-config","--load-scripts=no","--player-operation-mode=cplayer","--idle=no","--keep-open=no","--force-window=no","--no-ytdl","--no-audio","--no-sub","--no-terminal",
                    "--no-resume-playback","--no-save-position-on-quit","--frames=1","--start=12%","--vf=scale=640:-2",
                    "--vo=image","--vo-image-format=jpg","--vo-image-outdir="+work,"--",video};
                using(var proc=Process.Start(Run.Info(exe,args,Files.Config)))
                {
                    if (!proc.WaitForExit(13000)) { proc.Kill(); proc.WaitForExit(1500); return null; }
                    string output=Path.Combine(work,"00000001.jpg");
                    if(proc.ExitCode!=0 || !File.Exists(output)) return null;
                    File.Move(output,path);
                }
                return path;
            }
            finally
            {
                if (Files.Within(dir,work) && Directory.Exists(work)) Directory.Delete(work,true);
            }
        }
        async void RequestImage(Film film,Border frame)
        {
            frame.Tag=film.Path;
            string exe=officialValid ? Components.Player : State.Engine==Engine.Local ? State.LocalExe : null;
            if(String.IsNullOrWhiteSpace(exe) || Profile==null) return;
            try
            {
                await thumbs.WaitAsync();
                try
                {
                    if(closing || Page=="Player" || (string)frame.Tag!=film.Path || (!frame.IsVisible && frame.Name=="Poster")) return;
                    string path=await Task.Run(()=>{
                        string poster=Path.ChangeExtension(film.Path,".jpg");
                        if(File.Exists(poster))return poster;
                        poster=Path.ChangeExtension(film.Path,".png");
                        if(File.Exists(poster))return poster;
                        return Thumbnail(exe,film.Path);
                    });
                    if(path==null || closing || Page=="Player" || (string)frame.Tag!=film.Path)return;
                    ImageSource image;
                    bool generated=Files.Within(Files.Cache,path);
                    if(!generated || !covers.TryGetValue(path,out image))
                    {
                        image=await Task.Run(()=>Picture(path,600));
                        if(covers.Count>=20)covers.Clear();
                        if(generated && Page!="Player")covers[path]=image;
                    }
                    if(!closing && Page!="Player" && (string)frame.Tag==film.Path)frame.Background=Cover(image);
                }
                finally { thumbs.Release(); }
            }
            catch (Exception e) { frame.ToolTip="封面暂不可用 · "+Files.Brief(e); }
        }
        int WallCount { get { return State.Walls.Count+3; } }
        string WallFile(int n) { return n<3 ? Path.Combine(Files.Assets,"sky"+n+".jpg") : State.Walls[n-3]; }
        string WallName(int n) { return n<3 ? WallNames[n] : Path.GetFileNameWithoutExtension(WallFile(n)); }
        Brush WallBrush(int n, int width)
        {
            string path=WallFile(n);
            string key=path+"|"+width;
            ImageSource image;
            try
            {
                if (!images.TryGetValue(key,out image))
                {
                    image=Picture(path,width);
                    if (images.Count>=16) images.Clear();
                    images[key]=image;
                }
                return Cover(image);
            }
            catch (Exception e)
            {
                Report("暂时无法读取壁纸 · "+Files.Brief(e));
                return n==0 ? Level : WallBrush(0,width);
            }
        }
        void DrawWall()
        {
            int n=State.Wall;
            Find<Border>("Sky").Background=WallBrush(n,Math.Min(2400,Math.Max(960,(int)(Window.Width*System.Windows.Media.VisualTreeHelper.GetDpi(Window).DpiScaleX))));
            Text("WallName").Text=WallName(n)+"   "+(n+1).ToString("00")+" / "+WallCount.ToString("00");
            Text("WallName").MaxWidth=210;
            Text("WallName").TextTrimming=TextTrimming.CharacterEllipsis;
        }
        void Wallpapers()
        {
            var tray=Find<WrapPanel>("Walls");
            tray.Children.Clear();
            for(int i=0;i<WallCount;i++)
            {
                int n=i;
                var tile=new Button{ Content=new TextBlock { Text=WallName(n), FontSize=13,Foreground=Light,
                        Padding=new Thickness(9,4,9,4),Background=Color("#B0071120"),TextTrimming=TextTrimming.CharacterEllipsis },
                    Width=178,Height=83,Margin=new Thickness(0,0,10,9),Padding=new Thickness(7,34,7,0),
                    HorizontalContentAlignment=HorizontalAlignment.Left,Background=WallBrush(n,365),
                    BorderThickness=new Thickness(2),BorderBrush=n==State.Wall?Mint:Transparent,ToolTip=WallName(n) };
                tile.Click+=(s,e)=>{ State.Wall=n; lastWall=clock.Elapsed.TotalSeconds; Dirty(); Wallpapers(); };
                if(n>=3)
                {
                    var menu=new ContextMenu();
                    var remove=new MenuItem{Header="仅从壁纸列表中移除"};
                    remove.Click+=(s,e)=>{
                        State.Walls.RemoveAt(n-3);
                        if(State.Wall==n)State.Wall=0;
                        else if(State.Wall>n)State.Wall--;
                        Dirty(); Wallpapers();
                    };
                    menu.Items.Add(remove); tile.ContextMenu=menu;
                }
                tray.Children.Add(tile);
            }
            Text("WallHint").Text="当前壁纸 · "+WallName(State.Wall)+"    右键可从列表移除自选壁纸，原图保留。";
        }
        void Rotation(object sender,RoutedEventArgs e)
        {
            if(uiSync)return;
            State.Rotate=Box("Rotate").IsChecked==true;
            lastWall=clock.Elapsed.TotalSeconds;
            Dirty();
        }
        void ShiftWall(int delta)
        {
            State.Wall=(State.Wall+delta+WallCount)%WallCount;
            lastWall=clock.Elapsed.TotalSeconds;
            DrawWall(); Dirty();
        }
        void AddWallpaper()
        {
            var paths=Pick("选择一张或多张本地壁纸","图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.webp",true);
            int n=-1,failed=0;
            foreach(var path in paths)
            {
                try
                {
                    Picture(path,128);
                    int i=State.Walls.FindIndex(x=>String.Equals(x,path,StringComparison.OrdinalIgnoreCase));
                    if(i<0) { i=State.Walls.Count; State.Walls.Add(path); }
                    if(n<0)n=i+3;
                }
                catch (Exception) { failed++; }
            }
            if(n>=0) { State.Wall=n; lastWall=clock.Elapsed.TotalSeconds; Dirty(); Wallpapers(); }
            if(failed>0)Report(failed+" 张图片无法解码，已略过。可使用 JPG、PNG 或 BMP。");
        }
    }
}
