// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Aurora
{
    // All pointer coordinates sent to mpv are in physical client pixels. Only
    // motion may be coalesced. Never let a button-up overtake a pending move.
    sealed partial class Shell
    {
        sealed class PointerEvent
        {
            internal Mpv Session;
            internal int X,Y;
            internal string Command,Key;
        }
        readonly LinkedList<PointerEvent> pointerEvents=new LinkedList<PointerEvent>();
        readonly DispatcherTimer idleCursor=new DispatcherTimer {Interval=TimeSpan.FromSeconds(2.3)};
        bool pointerBusy,oscFull,oscBusy;
        string heldButton;
        Mpv heldSession,oscSession;
        int pointerX,pointerY,wheelDelta;
        FrameworkElement Viewport { get {return El("Viewport");} }
        bool HasViewport { get {return !closing && !setupShown && Page=="Player" && slot>=0 &&
            Player.Running && !Player.Session.Detached;} }

        async void SyncViewport()
        {
            if(!HasViewport || oscBusy || (oscSession==Player.Session && oscFull==fullscreen))return;
            oscBusy=true;
            var m=Player.Session;
            bool full=fullscreen;
            try
            {
                await m.Command("script-message-to","observe","aurora-viewport",full?"full":"window");
                oscFull=full; oscSession=m;
                if(full && m==Player.Session) ShowPointer();
            }
            catch(Exception ex)
            {
                if(!closing && m==Player.Session && m.Alive)Report("控制条同步失败 · "+Files.Brief(ex));
            }
            finally { oscBusy=false; }
        }
        void ShowPointer()
        {
            idleCursor.Stop(); Viewport.Cursor=Cursors.Arrow;
            if(fullscreen && Window.IsActive && heldButton==null && pointerY<Viewport.ActualHeight*DpiScale().Y*.90)
                idleCursor.Start();
        }
        Vector DpiScale()
        {
            var source=PresentationSource.FromVisual(Viewport);
            if(source==null || source.CompositionTarget==null) return new Vector(1,1);
            var matrix=source.CompositionTarget.TransformToDevice;
            return new Vector(matrix.M11,matrix.M22);
        }
        internal static int MousePixel(double pos,double size,double dpi)
        {
            return Math.Max(0,Math.Min((int)Math.Round(size*dpi)-1,(int)Math.Floor(pos*dpi)));
        }
        void Locate(MouseEventArgs e)
        {
            var p=e.GetPosition(Viewport); var scale=DpiScale();
            pointerX=MousePixel(p.X,Viewport.ActualWidth,scale.X);
            pointerY=MousePixel(p.Y,Viewport.ActualHeight,scale.Y);
            ShowPointer();
        }
        async void DispatchPointer(Mpv session,string command=null,string key=null)
        {
            if(session==null || !session.Alive || closing)return;
            var last=pointerEvents.Last;
            if(command==null && last!=null && last.Value.Command==null && last.Value.Session==session)
            { last.Value.X=pointerX;last.Value.Y=pointerY;return; }
            pointerEvents.AddLast(new PointerEvent {Session=session,X=pointerX,Y=pointerY,Command=command,Key=key});
            if(pointerBusy)return;
            pointerBusy=true;
            try
            {
                while(pointerEvents.Count>0 && !closing)
                {
                    var e=pointerEvents.First.Value;
                    pointerEvents.RemoveFirst();
                    if(e.Session!=Player.Session || !e.Session.Alive)continue;
                    try { await e.Session.Pointer(e.X,e.Y,e.Command,e.Key); }
                    catch(Exception ex)
                    {
                        if(!closing && e.Session==Player.Session && e.Session.Alive)
                            Report("无法传递鼠标操作 · "+Files.Brief(ex));
                    }
                }
            }
            finally {pointerBusy=false;}
        }
        void ReleasePointer()
        {
            string button=heldButton; var target=heldSession;
            heldButton=null; heldSession=null;
            if(button!=null)DispatchPointer(target,"keyup",button);
            if(Viewport.IsMouseCaptured) Viewport.ReleaseMouseCapture();
            idleCursor.Stop(); Viewport.Cursor=Cursors.Arrow;
        }
        void LinkViewport()
        {
            var v=Viewport;
            idleCursor.Tick+=(s,e)=>{
                idleCursor.Stop();
                if(HasViewport && fullscreen && Window.IsActive && v.IsMouseOver && heldButton==null)
                    v.Cursor=Cursors.None;
            };
            Window.Deactivated+=(s,e)=>ReleasePointer();
            v.LostMouseCapture+=(s,e)=>{if(heldButton!=null)ReleasePointer();};
            v.MouseMove+=(s,e)=>{
                if(!HasViewport)return;
                Locate(e);
                if(fullscreen || heldButton!=null) DispatchPointer(Player.Session);
            };
            v.MouseLeave+=(s,e)=>{
                if(heldButton==null && HasViewport && fullscreen)
                    DispatchPointer(Player.Session,"keypress","MOUSE_LEAVE");
                if(heldButton==null) {idleCursor.Stop(); v.Cursor=Cursors.Arrow;}
            };
            v.PreviewMouseDown+=(s,e)=>{
                if(!HasViewport || heldButton!=null)return;
                string button=e.ChangedButton==MouseButton.Left?"MBTN_LEFT":
                    e.ChangedButton==MouseButton.Right?"MBTN_RIGHT":e.ChangedButton==MouseButton.Middle?"MBTN_MID":null;
                if(button==null)return;
                e.Handled=true;v.Focus();Locate(e);
                if(button=="MBTN_LEFT" && Keyboard.Modifiers==ModifierKeys.Alt)button="Alt+MBTN_LEFT";
                if(e.ClickCount==2 && button=="MBTN_LEFT")
                {
                    DispatchPointer(Player.Session,"keypress","MBTN_LEFT_DBL"); return;
                }
                if(!v.CaptureMouse())return;
                heldButton=button;heldSession=Player.Session;
                DispatchPointer(heldSession,"keydown",button);
            };
            v.PreviewMouseUp+=(s,e)=>{
                if(heldButton==null)return;
                if((e.ChangedButton==MouseButton.Left && (heldButton=="MBTN_LEFT" || heldButton=="Alt+MBTN_LEFT")) ||
                   (e.ChangedButton==MouseButton.Right && heldButton=="MBTN_RIGHT") ||
                   (e.ChangedButton==MouseButton.Middle && heldButton=="MBTN_MID"))
                {
                    e.Handled=true;Locate(e);ReleasePointer();ShowPointer();
                }
            };
            v.PreviewMouseWheel+=(s,e)=>{
                if(!HasViewport)return;
                e.Handled=true; Locate(e);
                wheelDelta+=e.Delta;
                while(Math.Abs(wheelDelta)>=120)
                {
                    int direction=Math.Sign(wheelDelta);
                    string prefix=Keyboard.Modifiers==ModifierKeys.Control?"Ctrl+":
                        Keyboard.Modifiers==ModifierKeys.Alt?"Alt+":"";
                    DispatchPointer(Player.Session,"keypress",prefix+(direction>0?"WHEEL_UP":"WHEEL_DOWN"));
                    wheelDelta-=120*direction;
                }
            };
        }
    }
}