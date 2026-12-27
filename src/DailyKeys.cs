// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Linq;
using System.Windows.Input;
using System.Threading.Tasks;

namespace Aurora
{
    sealed partial class Shell
    {
        string speedHold;
        // Translate physical keys here. mpv owns commands and the lifetime of the
        // temporary speed, so both host windows use the same implementation.
        internal static string DailyKey(Key key,ModifierKeys mods)
        {
            if(mods==ModifierKeys.None)
            {
                if(key>=Key.D0 && key<=Key.D9)return ((int)key-(int)Key.D0).ToString();
                if(key==Key.OemMinus)return "-";
                if(key==Key.OemPlus)return "=";
                if(key==Key.Back)return "BS";
                if(key==Key.S)return "s";
                if(key==Key.B)return "b";
                if(key==Key.OemPipe || key==Key.OemBackslash)return "\\";
            }
            if(mods==ModifierKeys.Shift)
            {
                if(key==Key.Up || key==Key.Down)return "Shift+"+key.ToString().ToUpperInvariant();
                if(key>=Key.F1 && key<=Key.F4)return "Shift+"+key;
                if(key==Key.A || key==Key.B || key==Key.F || key==Key.R || key==Key.T)return key.ToString();
            }
            if(mods==ModifierKeys.Control)
            {
                if(key==Key.Up || key==Key.Down || key==Key.Left || key==Key.Right)return "Ctrl+"+key.ToString().ToUpperInvariant();
                if(key>=Key.D1 && key<=Key.D7)return "Ctrl+"+((int)key-(int)Key.D0);
                if(key==Key.OemTilde)return "Ctrl+"+(char)96;
            }
            if(mods==(ModifierKeys.Control|ModifierKeys.Alt))
            {
                if(key==Key.V)return "Ctrl+Alt+v";
                if(key>=Key.D1 && key<=Key.D4)return "Ctrl+Alt+"+((int)key-(int)Key.D0);
            }
            if(mods==ModifierKeys.Alt)
            {
                if(key==Key.OemComma)return "Alt+,";
                if(key==Key.OemPeriod)return "Alt+.";
                if(key==Key.D0)return "Alt+0";
            }
            return null;
        }
        internal static bool RepeatKey(string key)
        {
            return key.Length==1 && ("0123456789-=".IndexOf(key[0])>=0) ||
                key.EndsWith("+UP",StringComparison.Ordinal) || key.EndsWith("+DOWN",StringComparison.Ordinal) ||
                key=="Shift+F1" || key=="Shift+F2";
        }
        internal static string MenuKey(Key key)
        {
            switch(key)
            {
                case Key.Return:return "ENTER";
                case Key.Escape:case Key.F9:return "ESC";
                case Key.Back:return "BS";
                case Key.Up:return "UP";
                case Key.Down:return "DOWN";
                case Key.Left:return "LEFT";
                case Key.Right:return "RIGHT";
                case Key.Home:return "HOME";
                case Key.End:return "END";
                case Key.PageUp:return "PGUP";
                case Key.PageDown:return "PGDWN";
                case Key.Space:return "SPACE";
                case Key.Tab:return "TAB";
                case Key.OemPeriod:return ".";
                case Key.OemMinus:return "-";
            }
            if(key>=Key.A && key<=Key.Z)return key.ToString().ToLowerInvariant();
            if(key>=Key.D0 && key<=Key.D9)return ((int)key-(int)Key.D0).ToString();
            return null;
        }
        async Task EndSpeedHold()
        {
            var key=speedHold;speedHold=null;
            if(key!=null && !closing && Player.Running)
            {
                await Player.Send("keyup",key);
                await Player.Send("script-message-to","daily","aurora-release");
            }
        }
        void LinkDailyKeys()
        {
            Window.PreviewKeyUp+=async (sender,e)=>{
                if(speedHold==null || !(e.Key==Key.Left || e.Key==Key.Right ||
                    e.Key==Key.LeftCtrl || e.Key==Key.RightCtrl))return;
                e.Handled=true;await Safe(EndSpeedHold);
            };
            Window.Deactivated+=async (sender,e)=>await Safe(EndSpeedHold);
        }
    }
}
