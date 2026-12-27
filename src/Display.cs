// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Aurora
{
    // Physical client pixels, including mixed-DPI and monitors with negative origins.
    public static class Display
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Rect { public int X,Y,Right,Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
        struct Monitor
        {
            public int Size;
            public Rect Bounds, Work;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string Name;
        }
        [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
        struct Device
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Description;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string Key;
        }
        [StructLayout(LayoutKind.Sequential, Pack=4)]
        struct Luid { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential, Pack=4)]
        struct PathInfo
        {
            public Luid Source;
            public uint SourceId, SourceIndex, SourceFlags;
            public Luid Target;
            public uint TargetId, TargetIndex, Technology, Rotation, Scaling, Numerator, Denominator;
            public uint LineOrder, Available, TargetFlags, Flags;
        }
        [StructLayout(LayoutKind.Sequential, Pack=4)]
        struct Header
        {
            public int Type, Size;
            public Luid Adapter;
            public uint Id;
        }
        [StructLayout(LayoutKind.Sequential, Pack=4, CharSet=CharSet.Unicode)]
        struct SourceName
        {
            public Header Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string Name;
        }
        [StructLayout(LayoutKind.Sequential, Pack=4)]
        struct ColorInfo
        {
            public Header Header;
            public uint Flags, Encoding, Bits, Mode;
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr mon, ref Monitor info);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool EnumDisplayDevices(string name,uint index,ref Device d,uint flags);
        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags,out uint paths,out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags,ref uint n,[Out] PathInfo[] paths,ref uint m,IntPtr modes, IntPtr topology);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceName info);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ColorInfo info);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd,IntPtr insertAfter,int x,int y,int width,int height,uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd,int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd,out int id);
        public static bool Foreground(int id)
        {
            int active;
            GetWindowThreadProcessId(GetForegroundWindow(),out active);
            return id == active;
        }
        public static void Raise(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero) { ShowWindow(hwnd, 9); SetForegroundWindow(hwnd); }
        }
        public static void Cover(IntPtr hwnd, Surface d)
        {
            SetWindowPos(hwnd,IntPtr.Zero,d.X,d.Y,d.Width,d.Height,0x24);
        }
        public static Surface Current(IntPtr window, IntPtr view)
        {
            var monitor = new Monitor { Size=Marshal.SizeOf(typeof(Monitor)) };
            var info = new Surface();
            if (window == IntPtr.Zero || !GetMonitorInfo(MonitorFromWindow(window,2),ref monitor)) return info;
            info.Name = monitor.Name;
            info.X = monitor.Bounds.X; info.Y = monitor.Bounds.Y;
            info.Width = monitor.Bounds.Right - info.X;
            info.Height = monitor.Bounds.Bottom - info.Y;
            info.Dpi = (int)GetDpiForWindow(window);
            if (info.Dpi == 0) info.Dpi = 96;
            Rect client;
            if (view != IntPtr.Zero && GetClientRect(view,out client))
            {
                info.ViewW = client.Right; info.ViewH = client.Bottom;
            }
            var device = new Device { Size = Marshal.SizeOf(typeof(Device)) };
            for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
                if (device.Name == info.Name) { info.Adapter = device.Description; break; }
            ReadSignal(info);
            return info;
        }
        static void ReadSignal(Surface info)
        {
            uint n, m;
            const uint Active = 2;
            if (GetDisplayConfigBufferSizes(Active,out n,out m) != 0 || n == 0 || m == 0) return;
            var paths = new PathInfo[n];
            IntPtr modes = Marshal.AllocHGlobal(checked((int)m * 64)); // DISPLAYCONFIG_MODE_INFO
            try
            {
                if (QueryDisplayConfig(Active, ref n, paths, ref m, modes, IntPtr.Zero) != 0) return;
                for (int i=0; i<n; i++)
                {
                    var p = paths[i];
                    var s = new SourceName { Header = new Header {
                        Type=1, Size=Marshal.SizeOf(typeof(SourceName)), Adapter=p.Source, Id=p.SourceId } };
                    if (DisplayConfigGetDeviceInfo(ref s)!=0 || s.Name!=info.Name) continue;
                    if (p.Denominator != 0) info.Hz = p.Numerator / (double)p.Denominator;
                    var color = new ColorInfo { Header = new Header {
                        Type=15, Size=Marshal.SizeOf(typeof(ColorInfo)), Adapter=p.Target, Id=p.TargetId } };
                    if (DisplayConfigGetDeviceInfo(ref color)==0)
                    {
                        info.HdrKnown = true; info.Hdr = color.Mode == 2;
                    }
                    else
                    {
                        color.Header.Type=9; color.Header.Size=32;
                        if (DisplayConfigGetDeviceInfo(ref color)==0)
                        {
                            info.HdrKnown = true; info.Hdr = (color.Flags & 2) != 0 && (color.Flags & 4) == 0;
                        }
                    }
                    return;
                }
            }
            finally { Marshal.FreeHGlobal(modes); }
        }
    }

    // Two independent HWNDs let a replacement decoder reach the requested position
    // before the previous session is closed. mpv owns the child, WPF owns this host.
    sealed class VideoHost : HwndHost
    {
        [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern IntPtr CreateWindowEx(int ex,string cls,string name,int style,int x,int y,int w,int h,
            IntPtr parent,IntPtr id,IntPtr module,IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
        public IntPtr Hwnd { get; private set; }
        // mpv disables its Win32 child when embedded. Let the WPF viewport handle
        // clicks, capture and drag/drop instead of losing them in the STATIC host.
        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled)
        {
            const int WM_NCHITTEST = 0x84, HTTRANSPARENT = -1;
            if (msg == WM_NCHITTEST) { handled=true; return new IntPtr(HTTRANSPARENT); }
            return base.WndProc(hwnd,msg,wp,lp,ref handled);
        }
        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            Hwnd = CreateWindowEx(0, "STATIC", "", 0x56000004,0,0,16,16,parent.Handle,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
            if (Hwnd == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return new HandleRef(this,Hwnd);
        }
        protected override void DestroyWindowCore(HandleRef handle)
        {
            DestroyWindow(handle.Handle);
            Hwnd=IntPtr.Zero;
        }
    }
}
