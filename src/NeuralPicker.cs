// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Aurora
{
    sealed partial class Shell
    {
        static readonly string[] LookNotes={
            "保留本机 ReShade 中的原有参数。",
            "弱化人脸结构重塑，适合风格化 3D 角色。",
            "加强皮肤、发丝与衣料细节，适合人物近景。",
            "增强光影层次与材质对比，适合实拍和写实 CG。",
            "从上一个档位微调。修改仅作用于本次选择的范围。"
        };
        static readonly string[] LoadNotes={
            "FSRCNNX 8，窗口通常为 75%，以 4K 全屏启动时通常为 50%。",
            "FSRCNNX 16，按帧率与尺寸限制负载，最高 100%。",
            "FSRCNNX 8，按 50% 工作，显卡负载更低，细节会变软。"
        };
        internal static Window MakeLook(Preferences draft,bool capture,bool global,bool playing,bool network=false)
        {
            var dlg=(Window)LoadPart("Look");
            dlg.MaxHeight=Math.Max(280,SystemParameters.WorkArea.Height-48);
            dlg.Title=capture?"Aurora · 猫抓播放":"Aurora · DLSS 5";
            ((TextBlock)dlg.FindName("LookTitle")).Text=capture?"选择播放方式":"DLSS 5 + 超分";
            ((TextBlock)dlg.FindName("LookScope")).Text=global?"全局默认":capture || network?"仅本次网络播放":"仅当前影片";
            var picker=(UniformGrid)dlg.FindName("LookStyle");
            var load=(ComboBox)dlg.FindName("LookLoad");
            var engine=(ComboBox)dlg.FindName("LookEngine");
            var controls=(Border)dlg.FindName("LookControls");
            var panel=(StackPanel)dlg.FindName("LookSliders");
            var help=(TextBlock)dlg.FindName("LookHelp");
            var ok=(Button)dlg.FindName("AcceptLook");
            ok.Content=capture || network?"开始播放":playing?"应用并切换":"保存";
            ok.Click+=(s,e)=>dlg.DialogResult=true;
            engine.Visibility=capture?Visibility.Visible:Visibility.Collapsed;
            engine.SelectionChanged+=(s,e)=>{
                controls.Visibility=engine.SelectedIndex==2?Visibility.Visible:Visibility.Collapsed;
                help.Text=engine.SelectedIndex==2?"适用于低帧率 SDR。放大时按需运行 FSRCNNX 超分，Tab 查看实际状态。":
                    engine.SelectedIndex==1?"标准播放与常规超分，适合二维动画、高帧率或 HDR。":"按当前默认画质与片源条件自动选择。";
            };
            engine.SelectedIndex=2;
            foreach(string label in NeuralStyles.Loads)load.Items.Add(label);
            int[] values=NeuralStyles.Values(draft);
            for(int i=0;i<5;i++)
            {
                int k=i;
                var row=new DockPanel{Margin=new Thickness(0,3,0,3)};
                var label=new TextBlock{Text=NeuralStyles.Labels[i],Width=88,VerticalAlignment=VerticalAlignment.Center};
                var amount=new TextBlock{Width=54,TextAlignment=TextAlignment.Right,VerticalAlignment=VerticalAlignment.Center};
                DockPanel.SetDock(amount,Dock.Right);row.Children.Add(label);row.Children.Add(amount);
                var slider=new Slider{Minimum=NeuralStyles.Min[i],Maximum=NeuralStyles.Max[i],TickFrequency=1,
                    IsSnapToTickEnabled=true,SmallChange=1,LargeChange=5,Height=25};
                AutomationProperties.SetName(slider,label.Text);
                slider.ValueChanged+=(s,e)=>{values[k]=(int)Math.Round(slider.Value);amount.Text=(values[k]/100.0).ToString("0.00");};
                row.Children.Add(slider);panel.Children.Add(row);
            }
            foreach(string label in new[]{"人物自动保护","字幕与细线保护"})
            {
                var box=new CheckBox{Content=label};
                int k=panel.Children.Count+1;
                box.Click+=(s,e)=>values[k]=box.IsChecked==true?1:0;
                panel.Children.Add(box);
            }
            Action<int> choose=style=>{
                for(int i=0;i<picker.Children.Count;i++)Mark((Button)picker.Children[i],i==style);
                ((TextBlock)dlg.FindName("LookDescription")).Text=LookNotes[style];
                panel.Visibility=style==4?Visibility.Visible:Visibility.Collapsed;
                draft.NeuralStyle=style;
                if(style!=4){values=NeuralStyles.Values(draft);return;}
                draft.NeuralValues=values;
                for(int i=0;i<5;i++)
                {
                    var row=(DockPanel)panel.Children[i];
                    ((Slider)row.Children[2]).Value=values[i];
                    ((TextBlock)row.Children[1]).Text=(values[i]/100.0).ToString("0.00");
                }
                for(int i=5;i<7;i++)((CheckBox)panel.Children[i]).IsChecked=values[i+1]==1;
            };
            load.SelectionChanged+=(s,e)=>{
                draft.NeuralLoad=load.SelectedIndex;
                ((TextBlock)dlg.FindName("LoadDescription")).Text=LoadNotes[draft.NeuralLoad];
            };
            for(int i=0;i<NeuralStyles.Names.Length;i++)
            {
                int index=i;
                var button=new Button{Content=NeuralStyles.Names[i],Padding=new Thickness(3,0,3,0),Margin=new Thickness(1,0,1,0)};
                button.SetResourceReference(FrameworkElement.StyleProperty,"Chip");
                button.Click+=(s,e)=>{if(index!=draft.NeuralStyle)choose(index);};
                picker.Children.Add(button);
            }
            choose(draft.NeuralStyle);
            load.SelectedIndex=draft.NeuralLoad;
            return dlg;
        }
        async Task EditLook(bool global)
        {
            if(Player.Busy || Checking || (!global && !Player.Running))return;
            var film=Player.Current;
            var draft=(global?State.Defaults:CurrentOptions).Copy();
            var dialog=MakeLook(draft,false,global,!global);
            dialog.Owner=Window;
            if(dialog.ShowDialog()!=true || closing)return;
            if(!global && (film!=Player.Current || !Player.Running || Player.Busy)){Report("影片已切换，请重新选择档位");return;}
            bool reuse=false;
            if(!global && Player.Engine==Engine.Neural)
            {
                var run=Player.Session.Reconstruction;
                reuse=run!=null && run.SameLook(draft);
                if(!reuse && !await Player.Open(film,State.Engine,Profile))return;
            }
            var dest=global?State.Defaults:EditOptions;
            dest.NeuralStyle=draft.NeuralStyle;dest.NeuralLoad=draft.NeuralLoad;dest.NeuralValues=draft.NeuralValues;
            if(reuse)
            {
                Dirty();UpdateOptions();Report("档位未变，继续使用当前窗口");return;
            }
            if(!global)Player.RetryNeural();
            Changed(global);
            if(!global)await SelectEngine(Engine.Neural);
            else Report("默认 DLSS 5 档位已保存，下次进入独立窗口生效");
        }
    }
}
