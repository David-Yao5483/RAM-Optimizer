using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RamOptimizer
{
    // Use the existing WPF window as the Shell callback window, even while hidden.
    internal sealed class TrayIcon : IDisposable
    {
        private const int Callback = 0x8000 + 77;
        private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
        private const uint Message = 1, Icon = 2, Tip = 4, Info = 16, ShowTip = 128;
        private const int Select = 0x400, KeySelect = 0x401, BalloonClick = 0x405, ContextMenu = 0x7b;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct IconData
        {
            internal int Size;
            internal IntPtr Owner;
            internal uint Id, Flags, CallbackMessage;
            internal IntPtr Image;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string Tooltip;
            internal uint State, StateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Text;
            internal uint Version;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Title;
            internal uint InfoFlags;
            internal Guid Guid;
            internal IntPtr BalloonIcon;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(uint command, ref IconData data);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, uint count);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
        [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr options);
        [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);

        private readonly HwndSource source;
        private readonly Action open, exit;
        private readonly UiText ui;
        private readonly int taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        private IconData data;
        private bool visible, disposed;

        internal TrayIcon(Window window, UiText text, Action restore, Action quit)
        {
            ui = text;
            open = restore;
            exit = quit;
            data.Size = Marshal.SizeOf(typeof(IconData));
            data.Owner = new WindowInteropHelper(window).Handle;
            data.Id = 1;
            data.CallbackMessage = Callback;
            data.Tooltip = ui["AppTitle"];
            source = HwndSource.FromHwnd(data.Owner);
            source.AddHook(HandleMessage);
            ExtractIconEx(Assembly.GetExecutingAssembly().Location, 0, IntPtr.Zero, out data.Image, 1);
        }

        internal bool Show()
        {
            if (disposed || data.Image == IntPtr.Zero) return false;
            data.Flags = Message | Icon | Tip | ShowTip;
            if (!Shell_NotifyIcon(Add, ref data)) return false;
            visible = true;
            data.Version = 4;
            return Shell_NotifyIcon(SetVersion, ref data);
        }

        internal void Notify(string message)
        {
            data.Flags = Info;
            data.Title = ui["AppTitle"];
            data.Text = message;
            data.InfoFlags = 1;
            Shell_NotifyIcon(Modify, ref data);
        }

        private IntPtr HandleMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
        {
            if (disposed || !visible) return IntPtr.Zero;
            if (message == taskbarCreated && taskbarCreated != 0)
            {
                // Explorer may have restarted. Never leave the app hidden without an icon.
                if (!Show()) Queue(open);
            }
            if (message != Callback || ((lparam.ToInt64() >> 16) & 0xffff) != data.Id) return IntPtr.Zero;
            handled = true;
            int code = (int)(lparam.ToInt64() & 0xffff);
            if (code == Select || code == KeySelect || code == BalloonClick) Queue(open);
            else if (code == ContextMenu) ShowMenu((short)wparam.ToInt64(), (short)(wparam.ToInt64() >> 16));
            return IntPtr.Zero;
        }

        private void Queue(Action action)
        {
            source.Dispatcher.BeginInvoke(new Action(() => { if (!disposed) action(); }));
        }

        private void ShowMenu(int x, int y)
        {
            IntPtr menu = CreatePopupMenu();
            if (menu == IntPtr.Zero) { Queue(open); return; }
            try
            {
                AppendMenu(menu, 0, new UIntPtr(1), ui["TrayOpen"]);
                AppendMenu(menu, 0x800, UIntPtr.Zero, null);
                AppendMenu(menu, 0, new UIntPtr(2), ui["TrayExit"]);
                SetForegroundWindow(data.Owner);
                int command = TrackPopupMenuEx(menu, 0x102, x, y, data.Owner, IntPtr.Zero);
                PostMessage(data.Owner, 0, IntPtr.Zero, IntPtr.Zero);
                if (command == 1) Queue(open);
                if (command == 2) Queue(exit);
            }
            finally { DestroyMenu(menu); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (visible) Shell_NotifyIcon(Delete, ref data);
            if (!source.IsDisposed) source.RemoveHook(HandleMessage);
            if (data.Image != IntPtr.Zero) DestroyIcon(data.Image);
        }
    }
}
