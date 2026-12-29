using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace RamOptimizer
{
    internal static partial class Memory
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Entry
        {
            public int Size, Usage, Id;
            public IntPtr Heap;
            public int Module, Threads, Parent, Priority, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Io { public long Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Counters
        {
            public int Size, Faults;
            public long Peak, Working, PeakPaged, Paged, PeakNonPaged, NonPaged, PageFile, PeakFile, Private, PrivateWorking, Shared;
        }
        [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(int flags, int id);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref Entry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32Next(IntPtr snapshot, ref Entry entry);
        [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr process, out long birth, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, out Io counters);
        [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(IntPtr process, out Counters counters, int size);

        // The UI records only the foreground PID once per tick. Enumeration and
        // sampling happen on the worker after the user has confirmed a run.
        internal sealed partial class SmartSession
        {
            private const long MiB = 1048576;
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly Dictionary<int, double> recent = new Dictionary<int, double>();
            private readonly Dictionary<int, Outcome> history = new Dictionary<int, Outcome>();
            private readonly StringBuilder path = new StringBuilder(512);
            private static readonly string WindowsRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
            private readonly int self = GetCurrentProcessId();
            private readonly Func<IntPtr> foregroundWindow;

            internal SmartSession() : this(GetForegroundWindow) { }
            private SmartSession(Func<IntPtr> foreground) { foregroundWindow = foreground; }

            [Flags] private enum Windows { None = 0, Hidden = 1, Minimized = 2, Visible = 4 }
            private struct Reading
            {
                internal long Birth, Cpu, Bytes, Working, Size;
                internal double Time;
            }
            private sealed class Outcome
            {
                internal long Birth;
                internal double Until, Benefit;
            }
            private sealed class Candidate
            {
                internal int Id, Parent;
                internal string Name, File;
                internal Windows State;
                internal Candidate Root;
                internal Reading First, Latest;
                internal long? After;
                internal double Score;
            }

            internal void Observe()
            {
                int id;
                if (GetWindowThreadProcessId(GetForegroundWindow(), out id) != 0 && id != self)
                    recent[id] = clock.Elapsed.TotalSeconds;
                if (recent.Count > 256)
                {
                    double cutoff = clock.Elapsed.TotalSeconds - 180;
                    foreach (int pid in new List<int>(recent.Keys)) if (recent[pid] < cutoff) recent.Remove(pid);
                }
            }

            private static Dictionary<int, Candidate> Processes()
            {
                var all = new Dictionary<int, Candidate>();
                IntPtr snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
                if (snapshot == new IntPtr(-1)) return all;
                try
                {
                    var e = new Entry { Size = Marshal.SizeOf(typeof(Entry)) };
                    if (!Process32First(snapshot, ref e)) return all;
                    do
                    {
                        all[e.Id] = new Candidate { Id = e.Id, Parent = e.Parent, Name = Path.GetFileNameWithoutExtension(e.Name) };
                    } while (Process32Next(snapshot, ref e));
                    if (Marshal.GetLastWin32Error() != 18) all.Clear(); // ERROR_NO_MORE_FILES
                }
                finally { CloseHandle(snapshot); }
                return all;
            }

            private bool ReadWindows(Dictionary<int, Candidate> all)
            {
                // A focus handoff can temporarily leave Windows without a foreground
                // HWND. Rebuild the whole snapshot on the worker, never reuse an old PID.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (attempt != 0) Thread.Sleep(20 << (attempt - 1));
                    if (TryReadWindows(all)) return true;
                }
                return false;
            }

            private bool TryReadWindows(Dictionary<int, Candidate> all)
            {
                foreach (var p in all.Values) p.State = Windows.None;
                bool ok = EnumWindows(delegate(IntPtr hwnd, IntPtr arg) {
                    int pid;
                    Candidate p;
                    if (GetWindowThreadProcessId(hwnd, out pid) == 0 || !all.TryGetValue(pid, out p)) return true;
                    bool visible = IsWindowVisible(hwnd);
                    if (visible && !IsIconic(hwnd)) p.State |= Windows.Visible;
                    else if (GetWindow(hwnd, GW_OWNER) == IntPtr.Zero)
                        p.State |= visible ? Windows.Minimized : Windows.Hidden;
                    return true;
                }, IntPtr.Zero);
                int foreground;
                if (!ok || GetWindowThreadProcessId(foregroundWindow(), out foreground) == 0 || foreground == 0)
                    return false;
                Candidate active;
                if (all.TryGetValue(foreground, out active)) active.State |= Windows.Visible;
                return true;
            }

            // A background root needs an actual hidden top-level window. Windowless
            // helpers must be linked to an eligible app; never treat services as roots.
            private static Candidate RootOf(Candidate p, Dictionary<int, Candidate> all, SmartOptions settings, string excluded)
            {
                Candidate root = null;
                for (int depth = 0; depth < 32; depth++)
                {
                    if ((p.State & Windows.Visible) != 0 || !AllowedName(p.Name, excluded)) return null;
                    if ((p.State & Windows.Minimized) != 0) root = p;
                    else if ((p.State & Windows.Hidden) != 0 && (root == null || (root.State & Windows.Minimized) == 0)) root = p;
                    Candidate parent;
                    if (p.Parent == 0 || !all.TryGetValue(p.Parent, out parent) ||
                        String.Equals(parent.Name, "explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        if (root == null) return null;
                        bool minimized = (root.State & Windows.Minimized) != 0;
                        return (minimized ? settings.Minimized : settings.Idle) ? root : null;
                    }
                    p = parent;
                }
                return null;
            }

            private bool Measure(IntPtr handle, out Reading reading)
            {
                reading = new Reading();
                long exit, kernel, user;
                Counters c;
                Io io;
                if (!GetProcessTimes(handle, out reading.Birth, out exit, out kernel, out user) || exit != 0 ||
                    !GetProcessIoCounters(handle, out io)) return false;
                // Older versions of Windows may only provide the total working set.
                if (!GetProcessMemoryInfo(handle, out c, Marshal.SizeOf(typeof(Counters))) &&
                    !GetProcessMemoryInfo(handle, out c, 80)) return false;
                reading.Size = c.PrivateWorking > 0 && c.PrivateWorking <= c.Working ? c.PrivateWorking : c.Working;
                reading.Working = c.Working;
                reading.Cpu = kernel + user;
                reading.Bytes = io.ReadBytes + io.WriteBytes;
                reading.Time = clock.Elapsed.TotalSeconds;
                return true;
            }

            private bool Inspect(Candidate p, int session, SecurityIdentifier user, string excluded)
            {
                int other;
                if (p.Id == self || !ProcessIdToSessionId(p.Id, out other) || other != session) return false;
                IntPtr handle = OpenProcess(0x1000, false, p.Id);
                if (handle == IntPtr.Zero) return false;
                try
                {
                    if (!OwnedAndSafe(handle, user) || !Measure(handle, out p.First)) return false;
                    var file = ImagePath(handle, path);
                    if (file == null || file.StartsWith(WindowsRoot, StringComparison.OrdinalIgnoreCase) ||
                        !String.Equals(Path.GetFileNameWithoutExtension(file), p.Name, StringComparison.OrdinalIgnoreCase) ||
                        !AllowedName(p.Name, excluded)) return false;
                    p.File = file;
                    return true;
                }
                catch (ArgumentException) { return false; }
                catch (System.Security.SecurityException) { return false; }
                finally { CloseHandle(handle); }
            }

            internal static int Budget(int level, bool adaptive, double usage)
            {
                int limit = level == 0 ? 6 : level == 1 ? 12 : 24;
                if (!adaptive) return limit;
                return usage < 60 ? limit / 3 : usage < 75 ? limit / 2 : usage < 85 ? limit : limit * 2;
            }

            private static double MinimumIdleSeconds(SmartOptions options)
            {
                return (options.Protect ? 45 : 10) / (options.Level + 1.0);
            }

            internal static double Score(SmartOptions options, double sizeMB, double cpu, double ioMB,
                double idleSeconds, double benefit)
            {
                int level = options.Level;
                double cpuLimit = (options.Protect ? .025 : .055) * (level + 1);
                double ioLimit = (options.Protect ? .05 : .25) * (level + 1);
                if (sizeMB < (level == 0 ? 48 : level == 1 ? 24 : 12) || cpu >= cpuLimit ||
                    ioMB >= ioLimit || idleSeconds < MinimumIdleSeconds(options)) return -1;
                return 30 * Math.Min(1, sizeMB / 512) + 20 * (1 - cpu / cpuLimit) +
                    20 * Math.Min(1, idleSeconds / 180) + 15 * (1 - ioMB / ioLimit) + 15 * benefit;
            }

            private bool Rank(Candidate p, SmartOptions options, IntPtr handle, bool parentOnly = false)
            {
                Reading now;
                if (!Measure(handle, out now) || now.Birth != p.First.Birth) return false;
                double dt = now.Time - p.First.Time;
                if (dt < .25 || now.Cpu < p.First.Cpu || now.Bytes < p.First.Bytes) return false;
                double last;
                double idle = recent.TryGetValue(p.Id, out last) ? now.Time - last : 180;
                double age = (DateTime.UtcNow.ToFileTimeUtc() - now.Birth) / 10000000d;
                double benefit = .5;
                Outcome old;
                if (!parentOnly && history.TryGetValue(p.Id, out old) && old.Birth == now.Birth)
                {
                    if (now.Time < old.Until) return false;
                    if (options.Feedback) benefit = old.Benefit;
                }
                double score = Score(options, parentOnly ? 512 : now.Size / (double)MiB, (now.Cpu - p.First.Cpu) / (dt * 10000000),
                    (now.Bytes - p.First.Bytes) / (dt * MiB), Math.Min(idle, age), benefit);
                if (!parentOnly) { p.Latest = now; p.Score = score; }
                return score >= 0;
            }

            private bool Rank(Candidate p, SmartOptions options, bool parentOnly = false)
            {
                IntPtr h = OpenProcess(0x1000, false, p.Id);
                if (h == IntPtr.Zero) return false;
                try { return Rank(p, options, h, parentOnly); }
                finally { CloseHandle(h); }
            }

            private bool Trim(Candidate p, SmartOptions options, Dictionary<int, Candidate> all,
                string excluded, SecurityIdentifier user, RunReport report)
            {
                IntPtr h = OpenProcess(0x1100, false, p.Id);
                if (h == IntPtr.Zero) return false;
                try
                {
                    // Recheck both identities, activity, ancestry and foreground state at the point of use.
                    if (!OwnedAndSafe(h, user)) return false;
                    if (!ReadWindows(all)) { report.ScanFailed = true; return false; }
                    if (RootOf(p, all, options, excluded) != p.Root || !Rank(p, options, h) ||
                        (p != p.Root && !Rank(p.Root, options, true))) return false;
                    if (!EmptyWorkingSet(h)) { report.Failed++; return false; }
                    report.Background++;
                    Reading after;
                    p.After = Measure(h, out after) ? after.Working : (long?)null;
                    history[p.Id] = new Outcome { Birth = p.First.Birth, Until = clock.Elapsed.TotalSeconds + 300, Benefit = .5 };
                    return true;
                }
                finally { CloseHandle(h); }
            }

            internal static double Retained(long before, long after, long later)
            {
                return before <= after ? 0 : Math.Max(0, Math.Min(1, (before - later) / (double)(before - after)));
            }

            private void Evaluate(List<Candidate> done, RunReport report)
            {
                Thread.Sleep(1500);
                foreach (var p in done)
                {
                    if (!p.After.HasValue) continue;
                    IntPtr h = OpenProcess(0x1000, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        Reading later;
                        if (!Measure(h, out later) || later.Birth != p.First.Birth) continue;
                        var result = history[p.Id];
                        result.Benefit = Retained(p.Latest.Working, p.After.Value, later.Working);
                        if (result.Benefit < .5)
                        {
                            result.Until += 600;
                            if (p.After < p.Latest.Working) report.Rebounded++;
                        }
                    }
                    finally { CloseHandle(h); }
                }
            }

            internal void Run(SmartOptions options, string excluded, RunReport report)
            {
                Local(false, excluded, report);
                report.SmartRun = true;
                report.Level = options.Level;
                report.Background = 0;
                if (!options.IncludesApps) { report.Background = -1; return; }
                Optimize(Processes(), options, excluded, report);
            }

            private void Optimize(Dictionary<int, Candidate> all, SmartOptions options, string excluded, RunReport report)
            {
                foreach (int id in new List<int>(history.Keys))
                    if (history[id].Until + 1800 < clock.Elapsed.TotalSeconds) history.Remove(id);
                int session;
                if (all.Count == 0 || !ProcessIdToSessionId(self, out session) || !ReadWindows(all)) { report.ScanFailed = true; return; }
                using (var user = WindowsIdentity.GetCurrent())
                {
                    var sid = user.User;
                    var candidates = new List<Candidate>();
                    foreach (var p in all.Values)
                    {
                        if (p.Id == self || (p.State & Windows.Visible) != 0) continue;
                        p.Root = RootOf(p, all, options, excluded);
                        if (p.Root == null || (p.Root != p && !options.Children)) continue;
                        report.Skipped++;
                        if (Inspect(p, session, sid, excluded)) candidates.Add(p);
                    }
                    if (candidates.Count == 0) return;
                    Thread.Sleep(650);
                    var ranked = new List<Candidate>();
                    foreach (var p in candidates)
                    {
                        if (p != p.Root && (p.Root.File == null || p.First.Birth < p.Root.First.Birth ||
                            !String.Equals(Path.GetDirectoryName(p.File), Path.GetDirectoryName(p.Root.File), StringComparison.OrdinalIgnoreCase) ||
                            !Rank(p.Root, options, true))) continue;
                        if (Rank(p, options)) ranked.Add(p);
                    }
                    ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
                    var initial = Sample();
                    int limit = Budget(options.Level, options.Adaptive, initial.Percent);
                    long target = Math.Min(1024 * MiB, initial.Total / 100 * (1 << options.Level));
                    var done = new List<Candidate>();
                    foreach (var p in ranked)
                    {
                        if (!Trim(p, options, all, excluded, sid, report))
                        {
                            if (report.ScanFailed) break;
                            continue;
                        }
                        done.Add(p);
                        if (done.Count >= limit) break;
                        if (done.Count % 3 != 0) continue;
                        Thread.Sleep(100);
                        if (options.Adaptive)
                        {
                            var current = Sample();
                            if (current.Available - initial.Available >= target ||
                                done.Count >= Budget(options.Level, true, current.Percent)) break;
                        }
                    }
                    report.Skipped -= report.Background + report.Failed;
                    if (options.Feedback && done.Count > 0) Evaluate(done, report);
                }
            }
        }
    }
}
