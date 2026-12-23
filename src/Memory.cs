using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RamOptimizer
{
    internal struct Snapshot
    {
        public long Total, Available, Commit, Limit;
        public long Used { get { return Total - Available; } }
        public double Percent { get { return Total > 0 ? 100.0 * Used / Total : 0; } }
        public static string Size(long bytes) { return (bytes / 1073741824.0).ToString("0.0"); }
        public static string Delta(long bytes)
        {
            double mb = Math.Abs(bytes / 1048576.0);
            if (mb < 0.5) return "0 MB";
            return (bytes > 0 ? "+" : "−") + (mb >= 1024 ? (mb / 1024).ToString("0.00") + " GB" : mb.ToString("0") + " MB");
        }
    }

    [Flags]
    internal enum ActionSet
    {
        None = 0, Working = 1, Modified = 2, Standby = 4, Low = 8,
        FileCache = 16, Combine = 32, Registry = 64, Volumes = 128,
        Deep = Working | Modified | Standby, All = 255
    }

    internal sealed class Pressure
    {
        private long? since;
        private long next;
        private bool armed = true;
        public void Reset(long now)
        {
            since = null;
            next = now + 300;
            armed = false;
        }
        public bool Ready(long now, double percent, int threshold, bool enabled)
        {
            if (!enabled) { since = null; return false; }
            if (percent <= threshold - 5) armed = true;
            if (!armed || now < next || percent < threshold) { since = null; return false; }
            if (!since.HasValue) since = now;
            return now - since.Value >= 15;
        }
    }

    internal static class Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Perf
        {
            public int Size;
            public long Commit, Limit, Peak, Total, Available, Cache, Kernel, Paged, NonPaged, Page;
            public uint Handles, Processes, Threads;
        }
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetPerformanceInfo(out Perf result, int size);
        public static Snapshot Sample()
        {
            Perf p;
            if (!GetPerformanceInfo(out p, Marshal.SizeOf(typeof(Perf)))) throw new Win32Exception();
            return new Snapshot { Total = p.Total * p.Page, Available = p.Available * p.Page,
                Commit = p.Commit * p.Page, Limit = p.Limit * p.Page };
        }

        [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool IsProcessCritical(IntPtr process, out bool critical);
        [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int id);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        private delegate bool WindowVisitor(IntPtr hwnd, IntPtr arg);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr arg);

        private static readonly HashSet<string> Protected = new HashSet<string>(
            ("system idle svchost dwm csrss winlogon wininit smss services lsass explorer sihost taskhostw " +
             "applicationframehost searchhost shellexperiencehost startmenuexperiencehost textinputhost " +
             "runtimebroker taskmgr securityhealthsystray java javaw minecraft minecraftlauncher " +
             "minecraft.windows steam steamwebhelper gamebar gamebarftserver gamebarpresencewriter ramoptimizer").Split(' '),
             StringComparer.OrdinalIgnoreCase);

        internal static bool AllowedName(string name, string excluded)
        {
            if (String.IsNullOrWhiteSpace(name) || Protected.Contains(name)) return false;
            foreach (string item in excluded.Split(new char[] { ',', '，', ';', '；', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string value = item.Trim();
                if (value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) value = value.Substring(0, value.Length - 4);
                if (String.Equals(name, value, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        // A minimized secondary window must not qualify an otherwise visible app.
        private static bool MinimizedOnly(int id)
        {
            bool minimized = false, other = false;
            EnumWindows(delegate(IntPtr hwnd, IntPtr arg) {
                int pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == id && IsWindowVisible(hwnd))
                {
                    if (IsIconic(hwnd)) minimized = true;
                    else other = true;
                }
                return true;
            }, IntPtr.Zero);
            int foreground;
            GetWindowThreadProcessId(GetForegroundWindow(), out foreground);
            return minimized && !other && foreground != id;
        }

        private static bool Eligible(IntPtr handle, int id, SecurityIdentifier user)
        {
            bool critical;
            IntPtr token;
            if (!IsProcessCritical(handle, out critical) || critical || !OpenProcessToken(handle, 8, out token)) return false;
            try
            {
                using (var owner = new WindowsIdentity(token))
                    return user.Equals(owner.User) && MinimizedOnly(id);
            }
            finally { CloseHandle(token); }
        }

        public static string Local(bool background, string excluded)
        {
            int count = 0, failed = 0;
            if (background)
            {
                using (var current = Process.GetCurrentProcess())
                using (var user = WindowsIdentity.GetCurrent())
                {
                    foreach (var p in Process.GetProcesses())
                    using (p)
                    {
                        try
                        {
                            if (p.Id == current.Id || p.SessionId != current.SessionId ||
                                p.MainWindowHandle == IntPtr.Zero || !IsIconic(p.MainWindowHandle)) continue;
                            IntPtr handle = OpenProcess(0x1100, false, p.Id); // QUERY_LIMITED_INFORMATION | SET_QUOTA
                            if (handle == IntPtr.Zero) continue;
                            try
                            {
                                if (!AllowedName(p.ProcessName, excluded) || !Eligible(handle, p.Id, user.User)) continue;
                                if (EmptyWorkingSet(handle)) count++; else failed++;
                            }
                            finally { CloseHandle(handle); }
                        }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception) { }
                        catch (ArgumentException) { }
                    }
                }
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized);
            bool self = EmptyWorkingSet(GetCurrentProcess());
            return (self ? "已整理本程序" : "本程序工作集裁剪失败") +
                (background ? " · 已整理 " + count + " 个最小化应用" : "") +
                (failed > 0 ? " · 失败 " + failed + " 个" : "");
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct Privilege { public int Count; public long Luid; public int Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct CombineInfo { public IntPtr Event; public UIntPtr Pages; }
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disable, ref Privilege state, int size, IntPtr prev, IntPtr len);
        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int ListCommand(int kind, ref int command, int length);
        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int CombinePages(int kind, ref CombineInfo info, int length);
        [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
        private static extern int Reconcile(int kind, IntPtr data, int length);
        [DllImport("kernel32.dll")] private static extern bool SetSystemFileCacheSize(IntPtr min, IntPtr max, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(string path, uint access, int share, IntPtr sa, int creation, int flags, IntPtr template);
        [DllImport("kernel32.dll")] private static extern bool FlushFileBuffers(SafeFileHandle file);

        private static bool Enable(string name)
        {
            Privilege state = new Privilege { Count = 1, Attributes = 2 };
            using (var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustPrivileges))
                return LookupPrivilegeValue(null, name, out state.Luid) &&
                    AdjustTokenPrivileges(identity.Token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero) &&
                    Marshal.GetLastWin32Error() == 0;
        }

        private static bool FlushFixedVolumes()
        {
            int total = 0, done = 0;
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.Name.Length != 3) continue;
                total++;
                using (var file = CreateFile(@"\\.\" + drive.Name.Substring(0, 2), 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                    if (!file.IsInvalid && FlushFileBuffers(file)) done++;
            }
            return total > 0 && total == done;
        }

        internal static bool Valid(ActionSet actions)
        {
            return actions != 0 && (actions & ~ActionSet.All) == 0 &&
                (actions & (ActionSet.Low | ActionSet.Standby)) != (ActionSet.Low | ActionSet.Standby);
        }
        internal static readonly ActionSet[] Steps = { ActionSet.Working, ActionSet.Modified, ActionSet.Standby,
            ActionSet.Low, ActionSet.FileCache, ActionSet.Combine, ActionSet.Registry, ActionSet.Volumes };
        internal static readonly string[] Names = { "全系统工作集", "写回已修改页", "全部待机页",
            "低优先级待机页", "系统文件缓存", "合并相同内存页", "刷新注册表缓存", "写回固定磁盘缓存" };

        private static bool Apply(ActionSet step)
        {
            switch (step)
            {
                case ActionSet.FileCache:
                    return Enable("SeIncreaseQuotaPrivilege") && SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0);
                case ActionSet.Combine:
                    var info = new CombineInfo();
                    return Enable("SeProfileSingleProcessPrivilege") && CombinePages(130, ref info, Marshal.SizeOf(info)) == 0;
                case ActionSet.Registry: return Reconcile(155, IntPtr.Zero, 0) == 0;
                case ActionSet.Volumes: return FlushFixedVolumes();
                default:
                    int command = Array.IndexOf(Steps, step) + 2;
                    return command >= 2 && command <= 5 && Enable("SeProfileSingleProcessPrivilege") &&
                        ListCommand(80, ref command, sizeof(int)) == 0;
            }
        }

        // Short-lived elevated worker accepts only a fixed, validated set of operations.
        internal const int Completed = 0x5200;
        internal static int Worker(ActionSet actions)
        {
            if (!Valid(actions)) return 1;
            using (var identity = WindowsIdentity.GetCurrent())
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 2;
            int result = Completed;
            foreach (var step in Steps)
            {
                if ((actions & step) == 0) continue;
                try { if (Apply(step)) result |= (int)step; }
                catch (Exception) { /* Report this step as failed in the exit mask. */ }
            }
            return result;
        }

        public static string SystemActions(ActionSet selected)
        {
            if (!Valid(selected)) throw new ArgumentException("请至少选择一个有效的整理项目。");
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--system " + (int)selected)
                { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
            using (var worker = Process.Start(start))
            {
                worker.WaitForExit();
                int result = worker.ExitCode;
                if ((result & ~255) != Completed) throw new InvalidOperationException("未能完成系统操作，请检查管理员权限。");
                List<string> failed = new List<string>(), completed = new List<string>();
                for (int i = 0; i < Steps.Length; i++)
                    if ((selected & Steps[i]) != 0) ((result & (int)Steps[i]) != 0 ? completed : failed).Add(Names[i]);
                return (completed.Count == 0 ? "" : "完成：" + String.Join("、", completed)) +
                    (failed.Count == 0 ? "" : (completed.Count > 0 ? "\n" : "") + "失败或不支持：" + String.Join("、", failed));
            }
        }
    }
}
