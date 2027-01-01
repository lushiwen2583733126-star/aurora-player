// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace Aurora
{
    sealed class AccentPreset
    {
        public readonly string Id, Name, Light, Dark;
        public AccentPreset(string id,string name,string light,string dark) { Id=id; Name=name; Light=light; Dark=dark; }
    }

    // Colour tokens follow MyPlayerGO tokens.css; Aurora keeps its own accent as
    // the default. Brushes are frozen and replaced as a whole dictionary, never
    // mutated, because Style setters freeze what they reference.
    static class Palette
    {
        internal const string Marker="Palette.Marker";
        internal static readonly AccentPreset[] Accents={
            new AccentPreset("aurora","极光","#2F74D0","#A2CEFF"),
            new AccentPreset("graphite","石墨","#1D1F24","#E9EAEE"),
            new AccentPreset("slate","岩灰","#5B6474","#9AA3B2"),
            new AccentPreset("sky","天青","#0A9FD8","#28B5EC"),
            new AccentPreset("blue","湛蓝","#2F6BFF","#5A8CFF"),
            new AccentPreset("indigo","靛蓝","#5B5BD6","#7B7CF0"),
            new AccentPreset("violet","堇紫","#8B5CF6","#A37CFA"),
            new AccentPreset("pink","樱粉","#E5487F","#F06A99"),
            new AccentPreset("red","绯红","#E5484D","#F16A6E"),
            new AccentPreset("orange","橘橙","#F2711C","#F78A3C"),
            new AccentPreset("amber","琥珀","#D99A06","#F5B423"),
            new AccentPreset("green","松绿","#2E9F5B","#46C47A"),
            new AccentPreset("teal","青碧","#0F9B8E","#2BBFB0")
        };
        static readonly string[] DarkTokens={
            "Bg.Window","#111214","Bg.Canvas","#18191C","Bg.Raised","#1F2024","Bg.Sunken","#141517",
            "Bg.Overlay","#E01C1D21","Bg.Player","#0C0D0F",
            "Ctl.Base","#12FFFFFF","Ctl.Hover","#1CFFFFFF","Ctl.Press","#26FFFFFF","Ctl.Veil","#12FFFFFF",
            "Seg.On","#26FFFFFF","Nav.On","#1AFFFFFF",
            "Row.Hover","#0DFFFFFF","Row.Active","#16FFFFFF",
            "Field.Bg","#0FFFFFFF","Field.Hover","#14FFFFFF","Field.Focus","#17FFFFFF",
            "Line","#14FFFFFF","Line.Strong","#24FFFFFF",
            "Ink.1","#EEEFF2","Ink.2","#A3A8B3","Ink.3","#6F7581","Ink.4","#4B505A",
            "Tip.Bg","#F5F2F3F6","Tip.Fg","#16181D",
            "Ok","#4ADE80","Ok.Soft","#1F4ADE80","Warn","#FBBF24","Warn.Soft","#1FFBBF24",
            "Err","#F87171","Err.Soft","#1FF87171","Scrim","#99000000"
        };
        static readonly string[] LightTokens={
            "Bg.Window","#ECECEE","Bg.Canvas","#F8F8F9","Bg.Raised","#FFFFFF","Bg.Sunken","#F0F0F2",
            "Bg.Overlay","#DBFAFAFB","Bg.Player","#0C0D0F",
            "Ctl.Base","#0E17191F","Ctl.Hover","#1717191F","Ctl.Press","#2117191F","Ctl.Veil","#0F000000",
            "Seg.On","#FFFFFF","Nav.On","#FFFFFF",
            "Row.Hover","#0B17191F","Row.Active","#1317191F",
            "Field.Bg","#F3F3F5","Field.Hover","#EEEEF1","Field.Focus","#FFFFFF",
            "Line","#1717191F","Line.Strong","#2617191F",
            "Ink.1","#16181D","Ink.2","#555B67","Ink.3","#8A909B","Ink.4","#B4B8C0",
            "Tip.Bg","#F0181A1F","Tip.Fg","#F5F6F8",
            "Ok","#16A34A","Ok.Soft","#1C16A34A","Warn","#C2700A","Warn.Soft","#1FC2700A",
            "Err","#DC2626","Err.Soft","#1ADC2626","Scrim","#42121317"
        };
        // The mpv OSC and console are always dark; Mpv.cs may read this when it builds colours.
        internal static string OscAccent="#A2CEFF";

        internal static string NormalizeTheme(string theme)
        {
            return theme=="light" || theme=="system" ? theme : "dark";
        }
        internal static bool IsHex(string value)
        {
            return value!=null && Regex.IsMatch(value.Trim(),"^#?[0-9a-fA-F]{6}$");
        }
        internal static string Normalize(string accent)
        {
            if(String.IsNullOrWhiteSpace(accent))return "aurora";
            string v=accent.Trim();
            if(Accents.Any(p=>p.Id==v))return v;
            if(IsHex(v))return "#"+v.TrimStart('#').ToUpperInvariant();
            return "aurora";
        }
        internal static Color Hex(string value)
        {
            return (Color)ColorConverter.ConvertFromString(value.StartsWith("#",StringComparison.Ordinal)?value:"#"+value);
        }
        internal static string Hex(Color c)
        {
            return "#"+c.R.ToString("X2")+c.G.ToString("X2")+c.B.ToString("X2");
        }
        static double Channel(byte v)
        {
            double s=v/255.0;
            return s<=0.03928 ? s/12.92 : Math.Pow((s+0.055)/1.055,2.4);
        }
        internal static double Luminance(Color c)
        {
            return 0.2126*Channel(c.R)+0.7152*Channel(c.G)+0.0722*Channel(c.B);
        }
        internal static Color Mix(Color a,Color b,double t)
        {
            Func<byte,byte,byte> m=(x,y)=>(byte)Math.Max(0,Math.Min(255,Math.Round(x+(y-x)*t)));
            return Color.FromRgb(m(a.R,b.R),m(a.G,b.G),m(a.B,b.B));
        }
        static Color Alpha(Color c,double a)
        {
            return Color.FromArgb((byte)Math.Round(255*a),c.R,c.G,c.B);
        }
        internal static Color Resolve(string accent,bool dark)
        {
            var preset=Accents.FirstOrDefault(p=>p.Id==accent);
            if(preset!=null)return Hex(dark?preset.Dark:preset.Light);
            if(IsHex(accent))
            {
                var c=Hex(accent.Trim());
                return dark && Luminance(c)<.12 ? Mix(c,Colors.White,.25) : c;
            }
            return Hex(dark?Accents[0].Dark:Accents[0].Light);
        }
        internal static IEnumerable<string> Keys
        {
            get
            {
                for(int i=0;i<DarkTokens.Length;i+=2) yield return DarkTokens[i];
                foreach(string k in new[]{"Accent","Accent.Hover","Accent.Fg","Accent.Ink","Accent.Soft","Accent.Ring"}) yield return k;
            }
        }
        internal static bool Consistent()
        {
            if(DarkTokens.Length!=LightTokens.Length)return false;
            for(int i=0;i<DarkTokens.Length;i+=2) if(DarkTokens[i]!=LightTokens[i])return false;
            return true;
        }
        internal static Dictionary<string,Color> Tokens(bool dark,string accent)
        {
            var map=new Dictionary<string,Color>(StringComparer.Ordinal);
            var list=dark?DarkTokens:LightTokens;
            for(int i=0;i+1<list.Length;i+=2) map[list[i]]=Hex(list[i+1]);
            var a=Resolve(accent,dark);
            double lum=Luminance(a);
            bool graphite=accent=="graphite";
            map["Accent"]=a;
            map["Accent.Hover"]=graphite && dark ? Hex("#D8D9DE") : dark ? Mix(a,Colors.White,lum>.5?0:.1) : Mix(a,lum>.4?Colors.Black:Colors.White,.1);
            map["Accent.Fg"]=lum>.5 ? Hex("#111318") : Colors.White;
            map["Accent.Ink"]=graphite ? map["Ink.1"] : dark ? Mix(a,Colors.White,.18) : lum>.45 ? Mix(a,Colors.Black,.32) : Mix(a,Colors.Black,.06);
            map["Accent.Soft"]=Alpha(a,graphite ? (dark?.09:.06) : (dark?.16:.10));
            map["Accent.Ring"]=Alpha(a,graphite?.3:.42);
            return map;
        }
        internal static ResourceDictionary Brushes(bool dark,string accent)
        {
            var dictionary=new ResourceDictionary();
            foreach(var pair in Tokens(dark,accent))
            {
                var brush=new SolidColorBrush(pair.Value);
                brush.Freeze();
                dictionary[pair.Key]=brush;
            }
            dictionary[Marker]=dark;
            return dictionary;
        }
        internal static ResourceDictionary LoadTheme(bool reduced)
        {
            string text;
            using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Aurora.Theme.xaml"))
            using(var reader=new StreamReader(stream,Files.Utf8))
                text=reader.ReadToEnd();
            if(reduced)
            {
                text=Regex.Replace(text,"Duration=\"[^\"]*\"","Duration=\"0:0:0\"");
                text=text.Replace("PopupAnimation=\"Fade\"","PopupAnimation=\"None\"");
            }
            return (ResourceDictionary)XamlReader.Parse(text);
        }
        // Application.Resources.MergedDictionaries is [palette, theme]; each is
        // swapped in one assignment so the tree is invalidated once.
        internal static void Install(Application app,bool dark,string accent,bool reduced)
        {
            var merged=app.Resources.MergedDictionaries;
            merged.Clear();
            merged.Add(Brushes(dark,accent));
            merged.Add(LoadTheme(reduced));
            OscAccent=Hex(Resolve(accent,true));
        }
        internal static bool SystemLight()
        {
            try
            {
                using(var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object value=key==null?null:key.GetValue("AppsUseLightTheme");
                    return value is int && (int)value!=0;
                }
            }
            catch(Exception) { return false; }
        }
        internal static int Bgr(Color c) { return c.R | (c.G<<8) | (c.B<<16); }
        // Replace (or remove with null) the palette a subtree resolves first.
        internal static void Scope(FrameworkElement element,ResourceDictionary palette)
        {
            var merged=element.Resources.MergedDictionaries;
            for(int i=merged.Count-1;i>=0;i--) if(merged[i].Contains(Marker)) merged.RemoveAt(i);
            if(palette!=null) merged.Insert(0,palette);
        }
    }

    sealed partial class Shell
    {
        bool darkTheme=true;
        ResourceDictionary darkScope;
        bool EffectiveDark()
        {
            return State.Theme=="light" ? false : State.Theme=="system" ? !Palette.SystemLight() : true;
        }
        void InstallTheme()
        {
            darkTheme=EffectiveDark();
            Palette.Install(Application.Current,darkTheme,State.Accent,State.ReduceMotion);
            darkScope=Palette.Brushes(true,State.Accent);
            SystemEvents.UserPreferenceChanged+=PreferenceChanged;
        }
        void PreferenceChanged(object sender,UserPreferenceChangedEventArgs e)
        {
            if(e.Category!=UserPreferenceCategory.General && e.Category!=UserPreferenceCategory.Color)return;
            Window.Dispatcher.BeginInvoke(new Action(()=>{
                if(!closing && State.Theme=="system" && darkTheme!=EffectiveDark()) ApplyTheme();
            }));
        }
        // Re-resolve the whole palette after Theme or Accent changed.
        internal void ApplyTheme()
        {
            darkTheme=EffectiveDark();
            Application.Current.Resources.MergedDictionaries[0]=Palette.Brushes(darkTheme,State.Accent);
            darkScope=Palette.Brushes(true,State.Accent);
            Palette.OscAccent=Palette.Hex(Palette.Resolve(State.Accent,true));
            Palette.Scope(El("Player"),darkScope);
            Palette.Scope(El("Status"),Page=="Player"?darkScope:null);
            UpdateCaption();
            PaintThemeToggle();
        }
        internal void SetTheme(string theme)
        {
            State.Theme=Palette.NormalizeTheme(theme); ApplyTheme(); Dirty();
        }
        internal void SetAccent(string accent)
        {
            State.Accent=Palette.Normalize(accent); ApplyTheme(); Dirty();
        }
        internal void SetMotion(bool reduced)
        {
            if(State.ReduceMotion==reduced)return;
            State.ReduceMotion=reduced; Dirty();
            // Defer so the clicked control finishes its own input before the styles are re-applied.
            Window.Dispatcher.BeginInvoke(new Action(()=>{
                if(!closing) Application.Current.Resources.MergedDictionaries[1]=Palette.LoadTheme(State.ReduceMotion);
            }));
        }
        void PaintThemeToggle()
        {
            var toggle=Btn("ThemeToggle");
            toggle.Content=darkTheme?"\uE706":"\uE708";
            toggle.ToolTip=darkTheme?"切换为浅色":"切换为深色";
        }
        void UpdateCaption()
        {
            if(hwnd==IntPtr.Zero)return;
            bool player=Page=="Player";
            bool dark=darkTheme || player;
            var map=Palette.Tokens(dark,State.Accent);
            int on=dark?1:0;
            int caption=Palette.Bgr(player?map["Bg.Player"]:map["Bg.Window"]);
            int text=Palette.Bgr(map["Ink.2"]);
            DwmSetWindowAttribute(hwnd,20,ref on,4);
            DwmSetWindowAttribute(hwnd,35,ref caption,4);
            DwmSetWindowAttribute(hwnd,36,ref text,4);
        }
        // A short fade and rise for page changes; skipped when motion is reduced.
        void Reveal(FrameworkElement element)
        {
            if(State.ReduceMotion || element==null)return;
            var ease=new CubicEase{EasingMode=EasingMode.EaseOut};
            var fade=new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(180)){EasingFunction=ease};
            var shift=new TranslateTransform(0,8);
            element.RenderTransform=shift;
            element.BeginAnimation(UIElement.OpacityProperty,fade);
            shift.BeginAnimation(TranslateTransform.YProperty,new DoubleAnimation(8,0,TimeSpan.FromMilliseconds(240)){EasingFunction=ease});
        }
    }
}
