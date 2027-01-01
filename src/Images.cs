// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Aurora
{
    sealed partial class Shell
    {
        // Decoded frame thumbnails kept in memory (cleared when the player opens).
        // About two screens of library cards.
        const int CoverLimit=60;
        static readonly string[] ArtTypes={".jpg",".png"};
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
        // The first existing <folder>\<name>.jpg|png of the given names.
        static string Art(string folder,params string[] names)
        {
            foreach(string name in names)
                foreach(string type in ArtTypes)
                {
                    string path=Path.Combine(folder,name+type);
                    if(File.Exists(path)) return path;
                }
            return null;
        }
        // Local artwork first, then a frame grabbed by mpv (exe null: no frames).
        //   poster 2:3: <name>-poster, <name>, poster, folder, cover, then fan art, then a frame.
        //   still 16:9: <name>-fanart, fanart, <name>, then a frame, then poster art.
        static string Artwork(string video,bool poster,string exe)
        {
            if(String.IsNullOrEmpty(video) || !Path.IsPathRooted(video)) return null;
            string folder=Path.GetDirectoryName(video);
            string name=Path.GetFileNameWithoutExtension(video);
            if(String.IsNullOrEmpty(folder) || String.IsNullOrEmpty(name)) return null;
            string found=poster ? Art(folder,name+"-poster",name,"poster","folder","cover",name+"-fanart","fanart")
                                : Art(folder,name+"-fanart","fanart",name);
            Exception failure=null;
            if(found==null && exe!=null)
            {
                try { found=Thumbnail(exe,video); }
                catch(Exception e) { failure=e; }
            }
            if(found==null && !poster) found=Art(folder,name+"-poster","poster","folder","cover");
            if(found==null && failure!=null) throw new IOException(failure.Message,failure);
            return found;
        }
        // Sets the frame background to the film's artwork in the still (16:9) preference.
        void RequestImage(Film film,Border frame) { RequestImage(film,frame,false); }
        // The frame's Tag is the request token. Library cards (frames named "Poster") that left
        // the visual tree before their turn are skipped: only realized rows, in or near the
        // viewport, load art.
        void RequestImage(Film film,Border frame,bool poster)
        {
            frame.Tag=film.Path;
            if(film.Network!=null) return;
            // Home builds its tiles in the Shell constructor, before the dispatcher runs. The
            // context there is null or the plain one SystemEvents installs, so the awaits in
            // LoadImage would resume on the thread pool: start from the dispatcher instead.
            if(!(SynchronizationContext.Current is DispatcherSynchronizationContext))
            {
                frame.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                    if((string)frame.Tag==film.Path) LoadImage(film,frame,poster);
                }));
                return;
            }
            LoadImage(film,frame,poster);
        }
        async void LoadImage(Film film,Border frame,bool poster)
        {
            string exe=officialValid ? Components.Player : State.Engine==Engine.Local ? State.LocalExe : null;
            if(String.IsNullOrWhiteSpace(exe) || Profile==null) exe=null;
            bool card=frame.Name=="Poster";
            try
            {
                await thumbs.WaitAsync();
                try
                {
                    if(closing || Page=="Player" || (string)frame.Tag!=film.Path || (card && !frame.IsVisible)) return;
                    string path=await Task.Run(()=>Artwork(film.Path,poster,exe));
                    if(path==null || closing || Page=="Player" || (string)frame.Tag!=film.Path)return;
                    ImageSource image;
                    bool fresh=false;
                    bool generated=Files.Within(Files.Cache,path);
                    if(!generated || !covers.TryGetValue(path,out image))
                    {
                        fresh=true;
                        image=await Task.Run(()=>Picture(path,600));
                        if(covers.Count>=CoverLimit)covers.Clear();
                        if(generated && Page!="Player")covers[path]=image;
                    }
                    if(closing || Page=="Player" || (string)frame.Tag!=film.Path) return;
                    frame.Background=Cover(image);
                    if(card && fresh && !State.ReduceMotion)
                        frame.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(180)));
                }
                finally { thumbs.Release(); }
            }
            catch (Exception e) { frame.ToolTip="封面暂不可用 · "+Files.Brief(e); }
        }
        // Shown when even the bundled wallpaper cannot be decoded.
        static readonly Brush Fallback=Color("#1B1D22");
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
                return n==0 ? Fallback : WallBrush(0,width);
            }
        }
    }
}
