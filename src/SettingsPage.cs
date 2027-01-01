// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Aurora
{
    // Settings page parts that are not quality policy: the section list, appearance,
    // wallpapers and the file drop hint. Quality options and engine management stay in Settings.cs.
    sealed partial class Shell
    {
        // Section panels are "Set"+name, their list buttons "SetNav"+name.
        static readonly string[] SettingSections={"Look","Play","Quality","Engine","Wall","About"};
        const double WallMin=196, WallGap=12;
        static readonly Brush WallShade=Shade();
        readonly List<Button> swatches=new List<Button>();
        readonly DispatcherTimer dropLeave=new DispatcherTimer();
        Button customSwatch;
        int settingSection;
        string hexShown="";
        bool appearanceQueued;

        void LinkSettingsPage()
        {
            On("AddWallpaper",AddWallpaper);
            Box("Rotate").Checked+=Rotation;
            Box("Rotate").Unchecked+=Rotation;
            for(int i=0;i<SettingSections.Length;i++)
            {
                int n=i;
                string nav="SetNav"+SettingSections[i];
                Btn(nav).Click+=(s,e)=>ShowSection(n);
            }
            Find<WrapPanel>("Walls").SizeChanged+=(s,e)=>{ if(e.WidthChanged) SizeWalls(); };
            // Narrow windows give the cards the room of a slimmer section list.
            var page=Find<Grid>("SettingsPage");
            page.SizeChanged+=(s,e)=>{ if(e.WidthChanged) page.ColumnDefinitions[0].Width=new GridLength(e.NewSize.Width<800 ? 164 : 200); };
            // The page opens with the section used last; the top-bar theme button may have changed the look meanwhile.
            El("SettingsPage").IsVisibleChanged+=(s,e)=>{ if(El("SettingsPage").IsVisible) PaintAppearance(); };
            LinkAppearance();
            LinkDrop();
            PaintSections();
        }

        // ---- Section list ----
        static string SectionPanel(int n) { return "Set"+SettingSections[n]; }
        void ShowSection(int n)
        {
            if(n==settingSection)return;
            settingSection=n;
            PaintSections();
            Find<ScrollViewer>("SetScroll").ScrollToTop();
            Reveal(Find<FrameworkElement>(SectionPanel(n)));
        }
        void PaintSections()
        {
            for(int i=0;i<SettingSections.Length;i++)
            {
                string nav="SetNav"+SettingSections[i], panel=SectionPanel(i);
                Mark(Btn(nav),i==settingSection);
                Show(panel,i==settingSection);
            }
        }

        // ---- Appearance: theme, accent, motion ----
        void LinkAppearance()
        {
            On("SetThemeDark",()=>PickTheme("dark"));
            On("SetThemeLight",()=>PickTheme("light"));
            On("SetThemeSystem",()=>PickTheme("system"));
            On("SetMotionFull",()=>PickMotion(false));
            On("SetMotionReduced",()=>PickMotion(true));
            var tray=Find<WrapPanel>("SetSwatches");
            foreach(var preset in Palette.Accents)
            {
                string id=preset.Id;
                var swatch=Swatch(false,"SetSwatch_"+id,preset.Name);
                swatch.Click+=(s,e)=>PickAccent(id);
                swatches.Add(swatch);
                tray.Children.Add(swatch);
            }
            customSwatch=Swatch(true,"SetSwatch_custom","自定义颜色 · 在下方输入 HEX");
            customSwatch.Click+=(s,e)=>{ var field=Find<TextBox>("SetHex"); field.Focus(); field.SelectAll(); };
            tray.Children.Add(customSwatch);
            var hex=Find<TextBox>("SetHex");
            hex.KeyDown+=(s,e)=>{
                if(e.Key==Key.Enter) { e.Handled=true; ApplyHex(); }
                else if(e.Key==Key.Escape) { e.Handled=true; hex.Text=hexShown; hex.SelectAll(); }
            };
            // A window switch (no new focus) keeps a half-typed value for when the user returns.
            hex.LostKeyboardFocus+=(s,e)=>{ if(e.NewFocus!=null) ApplyHex(); };
            // Tag is {DynamicResource Accent}: it changes whenever the palette is replaced,
            // whether by this page, the top-bar button or a Windows theme change.
            DependencyPropertyDescriptor.FromProperty(FrameworkElement.TagProperty,typeof(FrameworkElement))
                .AddValueChanged(El("SetPaletteProbe"),(s,e)=>QueueAppearance());
            PaintAppearance();
        }
        Button Swatch(bool custom,string id,string tip)
        {
            var swatch=new Button{ ToolTip=tip };
            if(custom) swatch.SetResourceReference(FrameworkElement.StyleProperty,"SetSwatchCustom");
            else swatch.SetResourceReference(FrameworkElement.StyleProperty,"SetSwatch");
            AutomationProperties.SetAutomationId(swatch,id);
            AutomationProperties.SetName(swatch,tip);
            return swatch;
        }
        void PickTheme(string theme) { SetTheme(theme); PaintAppearance(); }
        void PickMotion(bool reduced) { SetMotion(reduced); PaintAppearance(); }
        void PickAccent(string accent) { SetAccent(accent); PaintAppearance(); }
        void ApplyHex()
        {
            var field=Find<TextBox>("SetHex");
            string value=field.Text.Trim();
            if(String.Equals(value.TrimStart('#'),hexShown.TrimStart('#'),StringComparison.OrdinalIgnoreCase)) { field.Text=hexShown; return; }
            if(!Palette.IsHex(value))
            {
                field.Text=hexShown;
                Report("请输入 6 位十六进制颜色，例如 #7C5CFF");
                return;
            }
            PickAccent("#"+value.TrimStart('#'));
            field.Text=hexShown;
            field.CaretIndex=field.Text.Length;
        }
        void QueueAppearance()
        {
            if(appearanceQueued || closing)return;
            appearanceQueued=true;
            Window.Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
                appearanceQueued=false;
                if(!closing) PaintAppearance();
            }));
        }
        // Seg states, swatch colours for the theme in use (presets have a light and a dark tone),
        // the selected swatch and the HEX field.
        void PaintAppearance()
        {
            string theme=Palette.NormalizeTheme(State.Theme);
            Mark(Btn("SetThemeDark"),theme=="dark");
            Mark(Btn("SetThemeLight"),theme=="light");
            Mark(Btn("SetThemeSystem"),theme=="system");
            Mark(Btn("SetMotionFull"),!State.ReduceMotion);
            Mark(Btn("SetMotionReduced"),State.ReduceMotion);
            string accent=Palette.Normalize(State.Accent);
            AccentPreset current=null;
            for(int i=0;i<swatches.Count;i++)
            {
                var preset=Palette.Accents[i];
                swatches[i].Background=Color(Palette.Hex(Palette.Resolve(preset.Id,darkTheme)));
                Mark(swatches[i],preset.Id==accent);
                if(preset.Id==accent) current=preset;
            }
            if(current==null) customSwatch.Background=Color(Palette.Hex(Palette.Resolve(accent,darkTheme)));
            else customSwatch.ClearValue(Control.BackgroundProperty);
            Mark(customSwatch,current==null);
            string hex=current==null ? accent : Palette.Hex(Palette.Resolve(accent,darkTheme));
            var field=Find<TextBox>("SetHex");
            // Keep what the user is typing; otherwise show the colour in use.
            if(!field.IsKeyboardFocusWithin || String.Equals(field.Text.Trim(),hexShown,StringComparison.OrdinalIgnoreCase)) field.Text=hex;
            hexShown=hex;
            Text("SetAccentNow").Text="当前："+(current==null ? accent : current.Name);
        }

        // ---- Wallpapers ----
        static Brush Shade()
        {
            var brush=new LinearGradientBrush(System.Windows.Media.Color.FromArgb(0,0,0,0),System.Windows.Media.Color.FromArgb(170,0,0,0),90);
            brush.Freeze();
            return brush;
        }
        void Wallpapers()
        {
            var tray=Find<WrapPanel>("Walls");
            tray.Children.Clear();
            for(int i=0;i<WallCount;i++)
            {
                int n=i;
                bool selected=n==State.Wall;
                var face=new Grid();
                face.Children.Add(new Border{ Background=WallShade, CornerRadius=new CornerRadius(0,0,12,12), Height=46,
                    VerticalAlignment=VerticalAlignment.Bottom });
                face.Children.Add(new TextBlock{ Text=WallName(n), FontSize=13, FontWeight=FontWeights.SemiBold, Foreground=Brushes.White,
                    TextTrimming=TextTrimming.CharacterEllipsis, Margin=new Thickness(12,0,12,9), VerticalAlignment=VerticalAlignment.Bottom });
                if(selected)
                {
                    var check=new TextBlock{ Text="\uE73E", FontSize=11 };
                    check.SetResourceReference(FrameworkElement.StyleProperty,"Glyph");
                    check.SetResourceReference(TextBlock.ForegroundProperty,"Accent.Fg");
                    var badge=new Border{ Width=22, Height=22, CornerRadius=new CornerRadius(11), Margin=new Thickness(8),
                        HorizontalAlignment=HorizontalAlignment.Right, VerticalAlignment=VerticalAlignment.Top, Child=check };
                    badge.SetResourceReference(Border.BackgroundProperty,"Accent");
                    face.Children.Add(badge);
                }
                var tile=new Button{ Content=face, Margin=new Thickness(0,0,WallGap,WallGap), Background=WallBrush(n,560),
                    ToolTip=n<3 ? WallName(n) : WallFile(n) };
                tile.SetResourceReference(FrameworkElement.StyleProperty,"CardButton");
                AutomationProperties.SetAutomationId(tile,"SetWallTile"+n);
                AutomationProperties.SetName(tile,WallName(n));
                Mark(tile,selected);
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
            SizeWalls();
            Text("WallHint").Text="当前壁纸 · "+WallName(State.Wall)+"    右键可从列表移除自选壁纸，原图保留。";
        }
        // 16:9 tiles that fill the card: as many columns as fit at WallMin or wider.
        void SizeWalls()
        {
            var tray=Find<WrapPanel>("Walls");
            double room=tray.ActualWidth;
            if(room<WallMin)return;
            int columns=Math.Max(1,(int)(room/(WallMin+WallGap)));
            double slot=Math.Floor(room/columns);
            tray.ItemWidth=slot;
            tray.ItemHeight=Math.Round((slot-WallGap)*9/16)+WallGap;
        }
        void Rotation(object sender,RoutedEventArgs e)
        {
            if(uiSync)return;
            State.Rotate=Box("Rotate").IsChecked==true;
            lastWall=clock.Elapsed.TotalSeconds;
            Dirty();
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
        // Called before the player page opens so decoded images can be released.
        void ReleaseSettings()
        {
            Find<WrapPanel>("Walls").Children.Clear();
        }

        // ---- Drop hint ----
        // Only a hint: Media.cs still receives and handles the drop. The Preview events are
        // used because Media.cs marks PreviewDragOver handled, which stops the bubbling DragOver,
        // and because they reach the window before any child can handle them. DragLeave also
        // fires when the pointer moves between children, so hiding waits for a short silence.
        void LinkDrop()
        {
            dropLeave.Interval=TimeSpan.FromMilliseconds(120);
            dropLeave.Tick+=(s,e)=>{ dropLeave.Stop(); ShowDrop(false); };
            Window.AddHandler(UIElement.PreviewDragEnterEvent,new DragEventHandler(DragHint),true);
            Window.AddHandler(UIElement.PreviewDragOverEvent,new DragEventHandler(DragHint),true);
            Window.AddHandler(UIElement.PreviewDragLeaveEvent,new DragEventHandler((s,e)=>{ dropLeave.Stop(); dropLeave.Start(); }),true);
            Window.AddHandler(UIElement.PreviewDropEvent,new DragEventHandler((s,e)=>{ dropLeave.Stop(); ShowDrop(false); }),true);
        }
        void DragHint(object sender,DragEventArgs e)
        {
            dropLeave.Stop();
            ShowDrop(!closing && !setupShown && !(slot>=0 && Page=="Player") && e.Data.GetDataPresent(DataFormats.FileDrop));
        }
        void ShowDrop(bool on)
        {
            var layer=El("DlgDrop");
            if(on==(layer.Visibility==Visibility.Visible))return;
            layer.Visibility=on ? Visibility.Visible : Visibility.Collapsed;
            if(!on || State.ReduceMotion)return;
            var ease=new CubicEase{ EasingMode=EasingMode.EaseOut };
            layer.BeginAnimation(UIElement.OpacityProperty,new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(140)));
            var scale=Find<Grid>("DlgDropPanel").RenderTransform as ScaleTransform;
            if(scale==null)return;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,new DoubleAnimation(.96,1,TimeSpan.FromMilliseconds(200)){ EasingFunction=ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,new DoubleAnimation(.96,1,TimeSpan.FromMilliseconds(200)){ EasingFunction=ease });
        }
    }
}
