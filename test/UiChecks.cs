// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Aurora
{
    // Loads the theme and every XAML part the way the app does, then checks that
    // each element the code looks up exists once, with the type the code expects,
    // and that every resource key used by XAML or code is defined.
    static class UiChecks
    {
        static int checks;
        static void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException("UiChecks: "+label);
            checks++;
        }
        // Every x:Name of the 0.5.1 window. Names may move or be hidden, never removed.
        static readonly string[] Baseline=(
            "Root Header SearchArea SearchHint Search ClearSearch Network NetworkLabel Open ToHome ToLibrary ToPlayer ToSettings "+
            "Pages Home Sky HeroContent HeroTag HeroTitle HeroNote Start StartIcon StartLabel Secondary WallName PrevSky NextSky "+
            "Shelf ShelfName AllMovies Tiles Quick Advanced Scenes LibraryPage Folder Order Everything Watching Favorites Seen "+
            "LibCount List BackPage PageCount NextPage Empty EmptyHint LibAdd Cover TitleDetail Meta ResumeNote DetailActions "+
            "PlaySelected Star ToggleWatched PlayStart FolderPolicy FolderScene FilePath Forget Player PlayerBar Panel Playlist "+
            "Engine SleepMode NowTitle Viewport PlayerEmpty WaitingTitle WaitingDetail OpenHere Drawer ClosePanel Actual Details "+
            "Custom Scope MorePreset Aim Cap Manual AutoNeural QualityFirst AllowVsr AllowHdr RtxHint Motion MotionHint Retry "+
            "Audio Subtitle SubDelay SubMinus SubPlus AudioDelay AudioMinus AudioPlus AttachSub AttachAudio Controls Time Seek "+
            "Duration Play Previous Back Forward Next Mute Volume VolText Speed Preset QuickMotion Full Live Fps SettingsPage "+
            "ScreenStatus DefaultScene DefaultAim DefaultCap DefaultManual PolicyNote DefaultNeural DefaultQualityFirst "+
            "DefaultVsr DefaultHdr AutoNext ChapterSkip BufferMode DefaultHint DefaultMotion DefaultMotionHint Check "+
            "KernelStatus DeviceStatus Manage Bind AddMotion Import ImportShaders SwitchCore LocalHint AddWallpaper Rotate "+
            "Walls WallHint Guide License Status Badge Signal Notice ProbeSlot NetworkPane CloseStream StreamInput AudioInput "+
            "ResumeAlias ResolveStream BindResolver ResolverHint StreamVariants NetworkNote StartStream StreamEngine Setup "+
            "CancelSetup SetupTitle SetupUrl Progress SetupNote GetMpv ImportZip LocalMpv").Split(new[]{' '},StringSplitOptions.RemoveEmptyEntries);
        // Names reached through arrays or loops rather than a literal helper call.
        static readonly string[] Indirect={"Sidebar","Sheet","Overlays","PageTitle","SearchKey","Player","Status"};
        static readonly Dictionary<string,Type> Helpers=new Dictionary<string,Type>{
            {"Btn",typeof(Button)},{"On",typeof(Button)},{"OnTask",typeof(Button)},
            {"Text",typeof(TextBlock)},{"Combo",typeof(ComboBox)},{"Options",typeof(ComboBox)},{"Track",typeof(ComboBox)},
            {"Box",typeof(CheckBox)},{"ToggleOption",typeof(CheckBox)},
            {"El",typeof(FrameworkElement)},{"Show",typeof(FrameworkElement)}
        };
        // Keys that code adds at run time.
        static readonly string[] CodeKeys={"PosterStyle",Palette.Marker};
        public static int Run()
        {
            checks=0;
            Exception failure=null;
            var thread=new Thread(()=>{
                try { Inspect(); }
                catch(Exception e) { failure=e; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start(); thread.Join();
            if(failure!=null)throw new InvalidOperationException(failure.Message,failure);
            return checks;
        }
        static string Source()
        {
            foreach(var dir in new[]{Path.Combine(Environment.CurrentDirectory,"src"),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,@"..\..\src"))})
                if(File.Exists(Path.Combine(dir,"Main.xaml")))return dir;
            throw new DirectoryNotFoundException("UiChecks: src directory with Main.xaml");
        }
        static void Inspect()
        {
            var app=Application.Current ?? new Application();
            Check(Palette.Consistent(),"dark and light palettes define the same keys");
            foreach(bool dark in new[]{true,false})
                foreach(var preset in Palette.Accents)
                {
                    var map=Palette.Tokens(dark,preset.Id);
                    Check(Palette.Keys.All(map.ContainsKey),"palette complete for "+preset.Id);
                }
            Check(Palette.Normalize("#a2ceff")=="#A2CEFF" && Palette.Normalize("teal")=="teal" &&
                Palette.Normalize("nope")=="aurora" && Palette.Normalize(null)=="aurora","accent normalization");
            Check(Palette.NormalizeTheme("system")=="system" && Palette.NormalizeTheme("light")=="light" &&
                Palette.NormalizeTheme(null)=="dark","theme normalization");
            Check(Palette.Tokens(true,"aurora")["Accent.Fg"]==Palette.Hex("#111318") &&
                Palette.Tokens(false,"aurora")["Accent.Fg"]==System.Windows.Media.Colors.White,"accent text follows luminance");
            Check(Palette.LoadTheme(true).Count>0,"reduced-motion theme parses");
            Palette.Install(app,true,"aurora",false);

            var roots=new List<FrameworkElement>();
            var window=Shell.LoadUi(roots);
            var scopes=new List<FrameworkElement>{window};
            scopes.AddRange(roots);
            var sample=new Preferences { NeuralStyle=1 };
            var look=Shell.MakeLook(sample,true,false,false);
            scopes.Add(look);
            var styles=(System.Windows.Controls.Primitives.UniformGrid)look.FindName("LookStyle");
            ((Button)styles.Children[4]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(sample.NeuralValues[0]==55 && sample.NeuralValues[2]==0,"custom starts from face preset");
            ((ComboBox)look.FindName("LookLoad")).SelectedIndex=2;
            Check(sample.NeuralLoad==2,"load choice applied");
            ((ComboBox)look.FindName("LookEngine")).SelectedIndex=1;
            Check(((Border)look.FindName("LookControls")).Visibility==Visibility.Collapsed,"lite hides DLSS choices");
            Check(roots.Count==Shell.PageParts.Length+1,"all parts loaded");
            var owner=new Dictionary<string,int>(StringComparer.Ordinal);
            for(int i=0;i<scopes.Count;i++)
            {
                var scope=NameScope.GetNameScope(scopes[i]) as IEnumerable<KeyValuePair<string,object>>;
                Check(scope!=null,"name scope for part "+i);
                foreach(var pair in scope)
                {
                    Check(!owner.ContainsKey(pair.Key),"duplicate name across parts: "+pair.Key);
                    owner[pair.Key]=i;
                }
            }
            Func<string,object> find=name=>{
                foreach(var s in scopes){ var x=s.FindName(name); if(x!=null)return x; }
                return null;
            };
            foreach(string name in Baseline.Concat(Indirect)) Check(find(name)!=null,"name kept: "+name);

            var types=typeof(FrameworkElement).Assembly.GetTypes().Concat(typeof(UIElement).Assembly.GetTypes())
                .Where(t=>t.IsPublic && typeof(DependencyObject).IsAssignableFrom(t))
                .GroupBy(t=>t.Name).ToDictionary(g=>g.Key,g=>g.First());
            var call=new Regex(@"(?<![\w.])(Btn|Text|Combo|Box|El|Show|On|OnTask|ToggleOption|Options|Track)\(""([A-Za-z_]\w*)""");
            var generic=new Regex(@"Find<([\w.]+)>\(""([A-Za-z_]\w*)""\)");
            var reference=new Regex(@"SetResourceReference\([^,]+,\s*""([\w.]+)""\)");
            var keys=new HashSet<string>(Palette.Keys.Concat(CodeKeys),StringComparer.Ordinal);
            foreach(var key in app.Resources.MergedDictionaries[1].Keys.OfType<string>()) keys.Add(key);
            var used=new List<KeyValuePair<string,string>>();
            int seen=0;
            string src=Source();
            foreach(string file in Directory.GetFiles(src,"*.cs"))
            {
                string code=File.ReadAllText(file);
                string label=Path.GetFileName(file);
                foreach(Match m in call.Matches(code))
                {
                    var item=find(m.Groups[2].Value);
                    Check(item!=null,"missing "+m.Groups[2].Value+" used in "+label);
                    Check(Helpers[m.Groups[1].Value].IsInstanceOfType(item),m.Groups[2].Value+" must be a "+Helpers[m.Groups[1].Value].Name+" ("+label+")");
                    seen++;
                }
                foreach(Match m in generic.Matches(code))
                {
                    string typeName=m.Groups[1].Value;
                    typeName=typeName.Substring(typeName.LastIndexOf('.')+1);
                    Type type;
                    Check(types.TryGetValue(typeName,out type),"known type "+typeName+" ("+label+")");
                    var item=find(m.Groups[2].Value);
                    Check(item!=null && type.IsInstanceOfType(item),m.Groups[2].Value+" must be a "+typeName+" ("+label+")");
                    seen++;
                }
                foreach(Match m in reference.Matches(code)) used.Add(new KeyValuePair<string,string>(m.Groups[1].Value,label));
            }
            Check(seen>300,"source scan found the lookups ("+seen+")");
            var xamlKey=new Regex(@"x:Key=""([\w.]+)""");
            var xamlUse=new Regex(@"\{(?:Dynamic|Static)Resource ([\w.]+)\}");
            var xamls=Directory.GetFiles(src,"*.xaml").Concat(Directory.GetFiles(Path.Combine(src,"ui"),"*.xaml")).ToArray();
            Check(xamls.Length==Shell.PageParts.Length+4,"xaml parts on disk match the loader");
            foreach(string file in xamls)
            {
                string text=File.ReadAllText(file);
                foreach(Match m in xamlKey.Matches(text)) keys.Add(m.Groups[1].Value);
                foreach(Match m in xamlUse.Matches(text)) used.Add(new KeyValuePair<string,string>(m.Groups[1].Value,Path.GetFileName(file)));
            }
            foreach(var pair in used) Check(keys.Contains(pair.Key),"undefined resource "+pair.Key+" in "+pair.Value);
        }
    }
}
