using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Input;
using System.Globalization;
using System.Linq;

namespace RamOptimizer
{
    internal static partial class Memory
    {
        internal sealed partial class SmartSession
        {
            internal static bool TestFamilies()
            {
                var root = new Candidate { Id = 11, Name = "demo", State = Windows.Minimized };
                var child = new Candidate { Id = 12, Parent = 11, Name = "renderer" };
                var all = new System.Collections.Generic.Dictionary<int, Candidate> { { 11, root }, { 12, child } };
                var options = new SmartOptions();
                if (RootOf(child, all, options, "") != root || RootOf(child, all, options, "demo.exe") != null ||
                    RootOf(child, all, options, "renderer") != null) return false;
                root.State |= Windows.Visible;
                if (RootOf(child, all, options, "") != null) return false;
                root.State = Windows.Hidden;
                if (RootOf(child, all, options, "") != root) return false;
                options.Idle = false;
                return RootOf(child, all, options, "") == null;
            }

            // Only the process created by this test may appear in the candidate set.
            private static RunReport Probe(SmartSession session, Candidate item, SmartOptions options, string excluded)
            {
                var onlyFixture = new System.Collections.Generic.Dictionary<int, Candidate> { { item.Id, item } };
                var report = new RunReport { Background = 0 };
                session.Optimize(onlyFixture, options, excluded, report);
                return report;
            }

            private static void Expect(string stage, RunReport report, int trimmed, int skipped, bool scanFailed = false)
            {
                if (report.ScanFailed != scanFailed || report.Background != trimmed ||
                    report.Skipped != skipped || report.Failed != 0)
                    throw new Exception(String.Format("{0}: scanFailed={1}, trimmed={2}, skipped={3}, failed={4}",
                        stage, report.ScanFailed, report.Background, report.Skipped, report.Failed));
            }

            private void Prepare(System.Diagnostics.Process fixture, SmartOptions options)
            {
                // A live allocation is not necessarily resident. Touch it before the
                // sample window and verify the age and memory preconditions directly.
                Checks.FixtureCommand(fixture, "touch");
                var wait = System.Diagnostics.Stopwatch.StartNew();
                Reading sample;
                while (true)
                {
                    if (fixture.HasExited || !Measure(fixture.Handle, out sample))
                        throw new Exception("Fixture exited or could not be measured");
                    double age = (DateTime.UtcNow.ToFileTimeUtc() - sample.Birth) / 10000000d;
                    if (sample.Size >= 32 * MiB && age >= MinimumIdleSeconds(options) + .1) return;
                    if (wait.ElapsedMilliseconds >= 10000)
                        throw new Exception(String.Format("Fixture not ready: age {0:F2}s, resident {1:F2} MiB", age, sample.Size / (double)MiB));
                    if (sample.Size < 32 * MiB) Checks.FixtureCommand(fixture, "touch");
                    System.Threading.Thread.Sleep(100);
                }
            }

            internal static void CheckFixture(System.Diagnostics.Process fixture, IntPtr hwnd, bool stress)
            {
                int pid;
                Candidate item;
                if (GetWindowThreadProcessId(hwnd, out pid) == 0 || pid != fixture.Id || IsWindowVisible(hwnd) ||
                    !Processes().TryGetValue(pid, out item)) throw new Exception("Fixture window or process missing");
                var options = new SmartOptions { Level = 2, Protect = false, Minimized = false };
                var session = new SmartSession();
                if (stress)
                {
                    Checks.FixtureCommand(fixture, "evict");
                    int calls = 0;
                    // Fail the first two lookups in each scan, then use the real desktop.
                    session = new SmartSession(() => ++calls % 3 == 0 ? GetForegroundWindow() : IntPtr.Zero);
                }
                session.Prepare(fixture, options);
                Expect("exclusion", Probe(session, item, options, item.Name), 0, 0);
                if (stress)
                {
                    Expect("no foreground", Probe(new SmartSession(() => IntPtr.Zero), item, options, ""), 0, 0, true);
                    var lost = new SmartSession(() => item.First.Birth == 0 ? GetForegroundWindow() : IntPtr.Zero);
                    Expect("focus lost before trim", Probe(lost, item, options, ""), 0, 1, true);
                    item.First = new Reading();
                    int attempts = 0;
                    var active = new SmartSession(() => item.First.Birth == 0 ? GetForegroundWindow() :
                        (++attempts < 3 ? IntPtr.Zero : hwnd));
                    Expect("fixture became foreground", Probe(active, item, options, ""), 0, 1);
                    if (attempts != 3 || item.After.HasValue || (item.State & Windows.Visible) == 0)
                        throw new Exception("Foreground transition was not rechecked");
                }

                var report = Probe(session, item, options, "");
                Console.WriteLine("Fixture state {0}, score {1:F1}, working set {2:F2} -> {3} MiB",
                    item.State, item.Score, item.Latest.Working / (double)MiB,
                    item.After.HasValue ? (item.After.Value / (double)MiB).ToString("F2") : "unavailable");
                Expect("idle trim", report, 1, 0);
                if (!item.After.HasValue || item.After >= item.Latest.Working || fixture.HasExited)
                    throw new Exception("Trim succeeded but working-set reduction could not be verified");

                // Restore residency so the size filter cannot masquerade as a cooldown.
                session.Prepare(fixture, options);
                Candidate repeat;
                if (!Processes().TryGetValue(pid, out repeat)) throw new Exception("Fixture missing at cooldown check");
                Expect("cooldown", Probe(session, repeat, options, ""), 0, 1);
                Outcome outcome;
                if (!session.history.TryGetValue(pid, out outcome) || outcome.Birth != repeat.First.Birth ||
                    outcome.Until <= session.clock.Elapsed.TotalSeconds || repeat.First.Size < 32 * MiB ||
                    session.Rank(repeat, options)) throw new Exception("Cooldown could not be verified");
                outcome.Until = 0;
                if (!session.Rank(repeat, options)) throw new Exception("Fixture still ineligible after cooldown expired");
            }
        }
    }

    internal static class Checks
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int WindowStyle(IntPtr window, int index);

        [StructLayout(LayoutKind.Sequential)]
        private struct Counters
        {
            internal uint Size, PageFaults;
            internal long PeakWorking, Working, PeakPaged, Paged, PeakNonPaged, NonPaged, PageFile, PeakPageFile, Private;
        }
        [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(IntPtr process, out Counters data, int size);
        private static void Measure(string label)
        {
            Counters info;
            if (!GetProcessMemoryInfo(new IntPtr(-1), out info, Marshal.SizeOf(typeof(Counters))))
                throw new InvalidOperationException("Failed to sample process");
            Console.WriteLine("{0}: private {1:F2} MiB, working {2:F2} MiB, managed {3:F2} MiB",
                label, info.Private / 1048576d, info.Working / 1048576d, GC.GetTotalMemory(false) / 1048576d);
        }

        // Run in its own process, without screenshot rendering, forced collections or working-set trims.
        private static int Profile()
        {
            AppDomain.MonitoringIsEnabled = true;
            new Application();
            var prefs = new Preferences(null) { Language = "en-US" };
            var page = new Dashboard(prefs);
            page.Window.ShowActivated = false;
            page.Start();
            page.Window.Show();
            Pump(1800);
            Measure("Idle");
            var sample = new Snapshot { Total = 16L << 30, Available = 6L << 30 };
            page.Draw(sample);
            long start = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
            for (int n = 0; n < 1000; n++)
            {
                sample.Available += 4096;
                page.Draw(sample);
            }
            Console.WriteLine("Allocated bytes over 1,000 draws (approximate): {0}",
                AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - start);
            var modes = page.Get<UniformGrid>("Modes");
            var gaps = new System.Collections.Generic.List<double>(128);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            double previous = -1;
            EventHandler frame = (s, e) => {
                double now = timer.Elapsed.TotalMilliseconds;
                if (previous >= 0) gaps.Add(now - previous);
                previous = now;
            };
            for (int i = 1; i <= 3; i++)
            {
                previous = -1;
                CompositionTarget.Rendering += frame;
                ((RadioButton)modes.Children[i % 3]).IsChecked = true;
                Pump(280);
                CompositionTarget.Rendering -= frame;
                Click(page.Get<Button>("Settings"));
                Pump(300);
                var picker = page.Get<StackPanel>("DialogBody").Children.OfType<ContentControl>().Single(c => c.Content is UniformGrid);
                previous = -1;
                CompositionTarget.Rendering += frame;
                ((RadioButton)((UniformGrid)picker.Content).Children[2]).IsChecked = true;
                Pump(280);
                CompositionTarget.Rendering -= frame;
                Click(page.Get<Button>("Dismiss"));
                Pump(230);
            }
            gaps.Sort();
            if (gaps.Count > 0)
                Console.WriteLine("Rendering gaps over six 280 ms intervals: n={0}, median {1:F1} ms, p95 {2:F1} ms, max {3:F1} ms",
                    gaps.Count, gaps[gaps.Count / 2], gaps[(int)(.95 * gaps.Count)], gaps.Last());
            Pump(800);
            Measure("After switching");
            page.Exit();
            return 0;
        }

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var stop = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            stop.Tick += (s, e) => frame.Continue = false;
            stop.Start();
            Dispatcher.PushFrame(frame);
            stop.Stop();
        }

        private static void CheckSegmentState(ContentControl host, int marked)
        {
            var selection = (Border)host.Template.FindName("Selection", host);
            var focus = (Border)host.Template.FindName("FocusRing", host);
            Check(VisualTreeHelper.GetParent(focus) == selection &&
                Math.Abs(focus.TranslatePoint(new Point(), selection).X) < .1 &&
                Math.Abs(focus.ActualWidth - selection.ActualWidth) < .1, "focus follows the selection");
            var buttons = ((UniformGrid)host.Content).Children;
            var check = host.FindResource("CheckMark");
            bool unified = true, correctMark = true;
            for (int i = 0; i < buttons.Count; i++)
            {
                var item = (RadioButton)buttons[i];
                unified &= item.FocusVisualStyle == null && item.Template.FindName("state", item) == null &&
                    !item.Template.Triggers.OfType<Trigger>().Any(t => t.Property == UIElement.IsMouseOverProperty ||
                        t.Property == UIElement.IsKeyboardFocusedProperty || t.Property == ButtonBase.IsPressedProperty);
                correctMark &= (item.Tag == check) == (i == marked);
            }
            Check(unified && correctMark, "no separate state layer or premature check mark");
        }

        private static void CheckHover(Dashboard page, Control control, string part)
        {
            var cue = (UIElement)control.Template.FindName(part, control);
            var center = control.TranslatePoint(new Point(control.ActualWidth / (part == "FocusRing" ? 6 : 2), control.ActualHeight / 2), page.Window);
            page.Cues.PointAt(center);
            bool lit = part == "FocusRing" ? ((SolidColorBrush)((Border)cue).Background).Color.A > 0 :
                part == "outline" ? ((Border)cue).BorderBrush == control.FindResource("OnSurface") : cue.Opacity > 0;
            Check(InputCue.GetKind(control) == Cue.Pointer && lit,
                control.GetType().Name + " pointer feedback");
            page.Cues.PointAt(part == "FocusRing" ? control.TranslatePoint(new Point(control.ActualWidth / 2, 20), page.Window)
                : new Point(-10, -10));
            bool plain = part == "FocusRing" ? ((Border)cue).BorderThickness.Left == 0 &&
                ((SolidColorBrush)((Border)cue).Background).Color.A == 0 :
                part == "outline" ? ((Border)cue).BorderBrush == control.FindResource("Outline") : cue.Opacity == 0;
            Check(InputCue.GetKind(control) == Cue.None && plain, "pointer exit clears feedback synchronously");
        }

        private static void ReverseSwitch(CheckBox box)
        {
            var thumb = (TranslateTransform)((Grid)box.Template.FindName("thumb", box)).RenderTransform;
            var track = (Border)box.Template.FindName("onTrack", box);
            var face = (UIElement)box.Template.FindName("onThumb", box);
            bool initial = box.IsChecked == true;
            for (int n = 0; n < 6; n++)
            {
                double from = thumb.X;
                box.IsChecked = !box.IsChecked;
                if (SystemParameters.ClientAreaAnimation && Math.Abs(thumb.X - from) > .2)
                    throw new Exception(String.Format("switch jumped while reversing at {0}: {1} to {2}", n, from, thumb.X));
                Pump(45);
                if (Math.Abs(track.Opacity - thumb.X / 20) > .015 || Math.Abs(face.Opacity - track.Opacity) > .015)
                    throw new Exception("switch position and fill split during reversal");
            }
            Pump(250);
            Check(thumb.X == (initial ? 20 : 0) && track.Opacity == (initial ? 1 : 0),
                "rapid switch reversals settle together");
        }

        private static void CheckThreshold(Dashboard page)
        {
            var slider = page.Get<StackPanel>("DialogBody").Children.OfType<Dashboard.ThresholdSlider>().Single();
            var handle = (Grid)slider.Template.FindName("Handle", slider);
            var motion = (TranslateTransform)handle.RenderTransform;
            var sweep = (Canvas)slider.Template.FindName("Sweep", slider);
            var rail = (Grid)slider.Template.FindName("Rail", slider);
            double span = rail.ActualWidth - handle.Width;
            Check(motion == sweep.RenderTransform && rail.Clip.IsFrozen && span > 0, "one handle and track transform with fixed mask");
            CheckHover(page, slider, "halo");
            CheckHover(page, page.Get<StackPanel>("DialogBody").Children.OfType<TextBox>().Single(), "outline");
            slider.Press(0);
            Pump(65);
            if (SystemParameters.ClientAreaAnimation) Check(motion.X > 0 && motion.X < span * 5 / 7, "threshold click glides");
            slider.Drag(-50);
            Check(motion.X == 0 && slider.Value == 60, "drag clamps at lower bound");
            slider.Drag(span + 60);
            Check(motion.X == span && slider.Value == 95, "drag clamps at upper bound");
            for (int i = 0; i < 150; i++)
            {
                double x = span * i / 300;
                slider.Drag(x + 6);
                if (Math.Abs(motion.X - x) > .01 || slider.Value % 5 != 0)
                    throw new Exception("drag fell behind pointer or produced invalid tick");
            }
            slider.EndDrag();
            Pump(260);
            Check(slider.Value == 75 && Math.Abs(motion.X - span * 3 / 7) < .01, "threshold snaps on release");
            slider.Value = 95;
            Pump(55);
            double from = motion.X;
            slider.Value = 60;
            if (SystemParameters.ClientAreaAnimation) Check(Math.Abs(motion.X - from) < .1, "threshold reversal is continuous");
            Pump(270);
            Check(motion.X == 0, "threshold settles after reversal");
        }

        private static void CheckMotion(Dashboard page)
        {
            var window = page.Window;
            int style = WindowStyle(new WindowInteropHelper(window).Handle, -16);
            const int caption = 0xC00000, systemMenu = 0x80000, minimize = 0x20000, maximize = 0x10000, resize = 0x40000;
            Console.WriteLine("Native style 0x{0:X8}, client animation {1}", style, SystemParameters.ClientAreaAnimation);
            Check((style & (caption | systemMenu | minimize | maximize | resize)) == (caption | systemMenu | minimize)
                && window.ShowInTaskbar, "native caption and minimize, no resizing or maximizing");
            Pump(350);
            var picker = page.Get<ContentControl>("ModePicker");
            var selection = (Border)picker.Template.FindName("Selection", picker);
            var track = (TranslateTransform)selection.RenderTransform;
            double step = selection.ActualWidth;
            var buttons = page.Get<UniformGrid>("Modes").Children;
            var toggle = page.Get<CheckBox>("Auto");
            var thumb = (TranslateTransform)((Grid)toggle.Template.FindName("thumb", toggle)).RenderTransform;
            var card = page.Get<Border>("DialogCard");
            var overlay = page.Get<Grid>("Overlay");
            int slideFrames = 0, switchFrames = 0, entryFrames = 0, exitFrames = 0;
            int splitFrames = 0;
            var focus = (Border)picker.Template.FindName("FocusRing", picker);
            CheckHover(page, picker, "FocusRing");
            CheckHover(page, toggle, "halo");
            CheckHover(page, page.Get<Button>("Options"), "layer");
            ReverseSwitch(toggle);
            bool exiting = false;
            EventHandler sample = (s, e) => {
                if (track.X > 0 && track.X < 2 * step)
                {
                    slideFrames++;
                    if (Math.Abs(focus.TranslatePoint(new Point(), selection).X) > .1) splitFrames++;
                }
                if (thumb.X > 0 && thumb.X < 20) switchFrames++;
                if (card.Opacity > 0 && card.Opacity < 1) { if (exiting) exitFrames++; else entryFrames++; }
            };
            CompositionTarget.Rendering += sample;
            CheckSegmentState(picker, 0);
            ((RadioButton)buttons[2]).IsChecked = true;
            toggle.IsChecked = true;
            Pump(350);
            Check(Math.Abs(track.X - 2 * step) < .01 && thumb.X == 20, "mode and switch endpoints");
            CheckSegmentState(picker, 2);
            ((RadioButton)buttons[0]).IsChecked = true;
            toggle.IsChecked = false;
            Pump(70);
            double middle = track.X;
            if (SystemParameters.ClientAreaAnimation) CheckSegmentState(picker, -1);
            ((RadioButton)buttons[1]).IsChecked = true;
            if (SystemParameters.ClientAreaAnimation)
                Check(Math.Abs(track.X - middle) < 1, "no jump on retarget");
            Pump(340);
            Check(Math.Abs(track.X - step) < .01 && thumb.X == 0, "repeated switching");
            CheckSegmentState(picker, 1);
            Check(splitFrames == 0, "focus and slider share the same position throughout motion");
            Click(page.Get<Button>("Options"));
            Pump(310);
            Check(card.Opacity == 1 && card.CacheMode == null && overlay.Visibility == Visibility.Visible,
                "dialog entered and transition cache released");
            var option = (CheckBox)page.Get<StackPanel>("DialogBody").Children[0];
            CheckHover(page, option, "halo");
            ReverseSwitch(option);
            Check(((TranslateTransform)((Grid)option.Template.FindName("thumb", option)).RenderTransform).X == 20,
                "preselected dialog switch");
            exiting = true;
            Click(page.Get<Button>("Dismiss"));
            Pump(250);
            CompositionTarget.Rendering -= sample;
            Console.WriteLine("Intermediate render samples: mode {0}, switch {1}, in {2}, out {3}", slideFrames, switchFrames, entryFrames, exitFrames);
            if (SystemParameters.ClientAreaAnimation)
                Check(slideFrames > 1 && switchFrames > 1 && entryFrames > 1 && exitFrames > 1, "intermediate animation frames");
            Check(card.Opacity == 0 && overlay.Visibility == Visibility.Collapsed, "dialog exit");
            var settings = page.Get<Button>("Settings");
            page.Cues.PointAt(settings.TranslatePoint(new Point(20, 20), window));
            Click(settings);
            Pump(320);
            Check(InputCue.GetKind(settings) == Cue.None, "opening a dialog clears the invoking button");
            CheckThreshold(page);
            var language = page.Get<StackPanel>("DialogBody").Children.OfType<ContentControl>()
                .Single(c => c.Content is UniformGrid);
            var choices = (UniformGrid)language.Content;
            var fill = (Border)language.Template.FindName("Selection", language);
            var position = (TranslateTransform)fill.RenderTransform;
            CheckHover(page, language, "FocusRing");
            CheckSegmentState(language, 0);
            choices.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),
                Environment.TickCount, Key.End) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Pump(90);
            if (SystemParameters.ClientAreaAnimation)
            {
                Check(position.X > 0 && position.X < 2 * fill.ActualWidth, "language selector slides on keyboard input");
                CheckSegmentState(language, -1);
            }
            Pump(260);
            CheckSegmentState(language, 2);
            Check(((RadioButton)choices.Children[2]).IsChecked == true && choices.Children.OfType<RadioButton>()
                .Count(c => c.IsChecked == true) == 1 && Math.Abs(position.X - 2 * fill.ActualWidth) < .01 &&
                Math.Abs(track.X - step) < .01, "language changes independently from mode");
            ((RadioButton)choices.Children[0]).IsChecked = true;
            Pump(80);
            middle = position.X;
            ((RadioButton)choices.Children[1]).IsChecked = true;
            if (SystemParameters.ClientAreaAnimation)
                Check(Math.Abs(position.X - middle) < 1, "language retarget starts at current position");
            Pump(340);
            CheckSegmentState(language, 1);
            var close = page.Get<Button>("Dismiss");
            page.Cues.PointAt(close.TranslatePoint(new Point(20, 20), window));
            Click(page.Get<Button>("Dismiss"));
            page.Cues.PointAt(new Point(-10, -10));
            Pump(250);
            Check(InputCue.GetKind(settings) == Cue.None && InputCue.GetKind(close) == Cue.None &&
                ((Border)settings.Template.FindName("layer", settings)).Opacity == 0, "no stale focus after dialog return");
            Click(page.Get<Button>("Settings"));
            Pump(60);
            Click(page.Get<Button>("Dismiss"));
            Pump(280);
            Check(overlay.Visibility == Visibility.Collapsed && card.CacheMode == null && page.Get<Grid>("Home").IsEnabled,
                "interrupted dialog entry and cache release");
            ((RadioButton)buttons[0]).IsChecked = true;
            Click(page.Get<Button>("Go"));
            Pump(330);
            var smartBody = page.Get<StackPanel>("DialogBody");
            var level = (ContentControl)smartBody.Children[1];
            CheckSegmentState(level, 1);
            ((RadioButton)((UniformGrid)level.Content).Children[2]).IsChecked = true;
            Pump(70);
            ((RadioButton)((UniformGrid)level.Content).Children[0]).IsChecked = true;
            Pump(330);
            CheckSegmentState(level, 0);
            ReverseSwitch(smartBody.Children.OfType<CheckBox>().Last());
            Click(page.Get<Button>("Cancel"));
            Pump(260);
            Click(page.Get<Button>("Options"));
            Pump(330);
            CheckSegmentState((ContentControl)smartBody.Children[1], 1);
            Click(page.Get<Button>("Dismiss"));
            Pump(250);
            Click(page.Get<Button>("Minimize"));
            Pump(500);
            Check(window.WindowState == WindowState.Minimized, "title bar system minimize");
            using (var self = System.Diagnostics.Process.GetCurrentProcess())
                Check(!Memory.MinimizedCandidates().Contains(self.Id), "skip own minimized window");
            SystemCommands.RestoreWindow(window);
            Pump(500);
            Check(window.WindowState == WindowState.Normal, "system restore");
            SystemCommands.MinimizeWindow(window);
            Pump(500);
            Check(window.WindowState == WindowState.Minimized, "shell minimize command");
            SystemCommands.RestoreWindow(window);
            Pump(500);
            Check(window.WindowState == WindowState.Normal, "second restore");
        }
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);

        private sealed class Alerts : INotifications
        {
            internal bool Enabled = true, Ask;
            internal int Count;
            internal Action<string> Reply;
            internal string Title;
            public bool Show(UiText ui, string title, string message, bool ask, Action<string> reply)
            {
                Count++;
                Ask = ask;
                Title = title;
                Reply = Enabled ? reply : null;
                return Enabled;
            }
            public void Clear() { Reply = null; }
            public void Dispose() { Clear(); }
        }

        private const string TestAppId = "RAMOptimizer.NotificationCheck";

        private static void SendToastAction()
        {
            var history = Windows.UI.Notifications.ToastNotificationManager.History.GetHistory(TestAppId);
            var item = history.Single(t => t.Tag == "auto");
            var image = (Windows.Data.Xml.Dom.XmlElement)item.Content.GetElementsByTagName("image").Single();
            string path = new Uri(image.GetAttribute("src")).LocalPath;
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\" + TestAppId))
                Check(image.GetAttribute("placement") == "appLogoOverride" &&
                    path == (string)key.GetValue("IconUri") &&
                    File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(@"build\notification.png")),
                    "Windows uses the embedded logo for both the app identity and toast image");
            var actions = item.Content.GetElementsByTagName("action");
            Check(actions.Count == 2, "Windows stored both actions");
            var activator = (INotificationActivationCallback)Activator.CreateInstance(
                Type.GetTypeFromCLSID(typeof(NotificationActivator).GUID, true));
            string yes = ((Windows.Data.Xml.Dom.XmlElement)actions[1]).GetAttribute("arguments");
            activator.Activate(TestAppId, "yes:expired", IntPtr.Zero, 0);
            activator.Activate("other", yes, IntPtr.Zero, 0);
            activator.Activate(TestAppId, yes, IntPtr.Zero, 0);
            activator.Activate(TestAppId, yes, IntPtr.Zero, 0);
        }

        private static void CheckNativeToast()
        {
            var ui = new UiText("en-US");
            using (var alerts = new Notifications(TestAppId, Path.GetFullPath("build/test-data")))
            {
                string received = "";
                Check(alerts.Show(ui, "Memory Assistant test", "Testing notification buttons.", true,
                    action => received += action), "Windows accepted the notification");
                Pump(900);
                var start = new System.Diagnostics.ProcessStartInfo(typeof(Checks).Assembly.Location, "--toast-action") {
                    UseShellExecute = false, CreateNoWindow = true
                };
                using (var client = System.Diagnostics.Process.Start(start))
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (!client.HasExited && watch.ElapsedMilliseconds < 8000) Pump(50);
                    Check(client.HasExited && client.ExitCode == 0, "external COM callback");
                }
                Pump(400);
                Check(received == "yes", "COM activation delivered once");
                Check(!Windows.UI.Notifications.ToastNotificationManager.History.GetHistory(TestAppId).Any(t => t.Tag == "auto"),
                    "resolved notification removed");
            }
        }

        private static void WaitForHistory(Preferences prefs, int count, bool automatic = true)
        {
            var time = System.Diagnostics.Stopwatch.StartNew();
            while (prefs.Records.Count < count && time.ElapsedMilliseconds < 6000) Pump(60);
            Check(prefs.Records.Count == count && prefs.Records[0].Contains(automatic ? "\"Mode\":3" : "\"Mode\":0") &&
                prefs.Records[0].Contains("\"SmartRun\":true") && prefs.Records[0].Contains("\"Background\":-1"),
                automatic ? "self-only automatic history entry" : "self-only manual history entry");
        }

        private static void CheckAutomatic()
        {
            foreach (string language in new[] { "zh-CN", "en-US" })
            {
                var ui = new UiText(language);
                var xml = new System.Xml.XmlDocument();
                const string logo = "file:///C:/A%20B/Memory%20%26%20Tools/notification.png";
                xml.LoadXml(Notifications.Template(ui, ui["AskSmart"], ui.Format("AskDetails", 85), true, "token", logo));
                const string image = "/toast/visual/binding/image[@placement='appLogoOverride']/@src";
                Check(xml.SelectSingleNode(image).Value == logo, language + " reminder uses app logo");
                var buttons = xml.SelectNodes("/toast/actions/action");
                Check(buttons.Count == 2 && buttons[0].Attributes["content"].Value == (language == "zh-CN" ? "否" : "Cancel") &&
                    buttons[1].Attributes["content"].Value == (language == "zh-CN" ? "是" : "Yes") &&
                    buttons[0].Attributes["arguments"].Value == "cancel:token" &&
                    buttons[1].Attributes["arguments"].Value == "yes:token", language + " native notification actions");
                xml.LoadXml(Notifications.Template(ui, ui["SmartDone"], "A & B", false, "token", logo));
                Check(xml.SelectSingleNode("/toast/actions") == null &&
                    xml.SelectSingleNode(image).Value == logo &&
                    xml.SelectSingleNode("/toast/visual/binding/text[2]").InnerText == "A & B",
                    language + " completion uses app logo without actions");
                var deep = new RunReport { Mode = 2, Requested = 7, Succeeded = 7 };
                Check(!deep.Incomplete && deep.NotificationTitle(ui) == ui["DeepDone"], language + " deep completion");
                deep.Succeeded = 1;
                Check(deep.Incomplete && deep.NotificationTitle(ui) == ui["PartialResult"], "partial system cleanup");
                deep.Succeeded = 0;
                Check(deep.NotificationTitle(ui) == ui["Failure"], "failed system cleanup");
                deep.Error = 1223;
                Check(deep.NotificationTitle(ui) == ui["Canceled"], "declined elevation");
                var gaming = new RunReport { Mode = 1, Self = true };
                Check(gaming.NotificationTitle(ui) == ui["GamingDone"], language + " gaming completion");
                gaming.Requested = (int)ActionSet.Low;
                Check(gaming.NotificationTitle(ui) == ui["PartialResult"], "skipped gaming system action");
            }
            var prefs = new Preferences(null) { Auto = true, Mode = 2, Language = "en-US" };
            prefs.Smart.Idle = prefs.Smart.Minimized = false;
            var alerts = new Alerts();
            var page = new Dashboard(prefs, alerts);
            var overlay = page.Get<Grid>("Overlay");
            Action<int> trigger = start => {
                page.CheckPressure(start, 70);
                page.CheckPressure(start + 1, 96);
                page.CheckPressure(start + 16, 96);
            };
            trigger(0);
            Check(alerts.Count == 1 && alerts.Ask && alerts.Title == "Optimize Memory Assistant only?" &&
                overlay.Visibility == Visibility.Collapsed, "background notification asks before optimizing");
            var cancel = alerts.Reply;
            cancel("cancel");
            cancel("yes");
            Check(prefs.Records.Count == 0 && page.Get<Button>("Go").IsEnabled, "cancel prevents late confirmation");
            trigger(400);
            var yes = alerts.Reply;
            yes("yes");
            yes("yes");
            WaitForHistory(prefs, 1);
            Check(alerts.Count == 3 && !alerts.Ask && alerts.Title == "Smart optimization complete" &&
                prefs.Mode == 2 && overlay.Visibility == Visibility.Collapsed,
                "banner confirmation sends exactly one completion without a second prompt or mode switch");
            Click(page.Get<Button>("Settings"));
            var silent = page.Get<StackPanel>("DialogBody").Children.OfType<CheckBox>().Last();
            Check(silent.IsEnabled && silent.IsChecked == false, "silent option available with monitoring on");
            silent.IsChecked = true;
            Click(page.Get<Button>("Dismiss"));
            Check(!prefs.SilentAuto, "dismissing settings discards silent consent");
            Click(page.Get<Button>("Settings"));
            page.Get<StackPanel>("DialogBody").Children.OfType<CheckBox>().Last().IsChecked = true;
            Render(page, "settings-silent-en");
            Check(page.Get<ScrollViewer>("Scroller").ScrollableHeight == 0, "silent settings fit without scrolling");
            Click(page.Get<Button>("Confirm"));
            Check(prefs.SilentAuto && page.Get<TextBlock>("AutoHint").Text.StartsWith("Optimize"), "silent setting applied");
            trigger(800);
            WaitForHistory(prefs, 2);
            Check(!alerts.Ask && alerts.Count == 4 && alerts.Title == "Smart optimization complete" &&
                overlay.Visibility == Visibility.Collapsed, "silent completion only, no modal");
            var auto = page.Get<CheckBox>("Auto");
            auto.IsChecked = false;
            Click(auto);
            trigger(1200);
            Check(!prefs.Auto && !prefs.SilentAuto && alerts.Count == 4, "turning off monitoring clears silent consent");
            page.EndSession();
        }

        private static void CheckTray()
        {
            var prefs = new Preferences(null) { Language = "zh-CN", Threshold = 95 };
            prefs.Smart.Minimized = prefs.Smart.Idle = false;
            var alerts = new Alerts();
            var page = new Dashboard(prefs, alerts);
            var window = page.Window;
            window.ShowActivated = false;
            page.Start();
            window.Show();
            Pump(300);
            var hwnd = new WindowInteropHelper(window).Handle;
            var close = page.Get<Button>("Quit");
            var overlay = page.Get<Grid>("Overlay");
            var cancel = page.Get<Button>("Cancel");
            var no = page.Get<Button>("NotNow");
            var yes = page.Get<Button>("Confirm");
            bool closed = false;
            window.Closed += (s, e) => closed = true;
            try
            {
                Click(close);
                Pump(330);
                Check(window.IsVisible && !page.InTray && !prefs.Auto && no.IsVisible &&
                    page.Get<TextBlock>("DialogTitle").Text == "要开启自动优化吗？", "close waits for a choice");
                Click(cancel);
                Pump(260);
                Check(window.IsVisible && !prefs.Auto && overlay.Visibility == Visibility.Collapsed, "cancel keeps window open");
                window.Close();
                Pump(310);
                Check(no.IsVisible && !closed, "native close uses the same prompt");
                Click(no);
                Pump(370);
                Check(!window.IsVisible && page.InTray && !prefs.Auto && !closed, "tray without automatic optimization");
                // Simulate Shell version 4 selection.
                SendMessage(hwnd, 0x8000 + 77, IntPtr.Zero, new IntPtr(0x10000 | 0x400));
                Pump(250);
                Check(window.IsVisible && !page.InTray && !prefs.Auto, "tray selection restores the existing window");
                Click(close);
                Pump(310);
                Click(yes);
                Pump(380);
                Check(page.InTray && !window.IsVisible && prefs.Auto && page.Get<CheckBox>("Auto").IsChecked == true,
                    "enable monitoring and minimize to tray");
                page.CheckPressure(50, 99);
                page.CheckPressure(65, 99);
                Check(page.InTray && alerts.Ask && overlay.Visibility == Visibility.Collapsed && prefs.Records.Count == 0,
                    "tray threshold requires confirmation without running");
                alerts.Reply("open");
                Pump(280);
                Check(window.IsVisible && !page.InTray && page.Get<TextBlock>("DialogTitle").Text == "智能模式" &&
                    !no.IsVisible, "notification opens pending review");
                Click(cancel);
                Pump(270);
                Click(close);
                Pump(220);
                Check(!window.IsVisible && page.InTray && prefs.Records.Count == 0, "enabled monitoring skips prompt");
                page.CheckPressure(400, 80);
                page.CheckPressure(401, 99);
                page.CheckPressure(416, 99);
                Check(alerts.Ask && alerts.Count == 2, "tray reminder ready for confirmation");
                alerts.Reply("yes");
                WaitForHistory(prefs, 1);
                Check(!alerts.Ask && alerts.Count == 3 && alerts.Title == "智能优化已完成" &&
                    page.InTray && !window.IsVisible, "confirming in tray sends a result without restoring the window");
                prefs.SilentAuto = true;
                page.CheckPressure(800, 80);
                page.CheckPressure(801, 99);
                page.CheckPressure(816, 99);
                WaitForHistory(prefs, 2);
                Check(!alerts.Ask && alerts.Count == 4 && alerts.Title == "智能优化已完成" && page.InTray && !window.IsVisible,
                    "silent optimization stays in tray and sends a localized result");
                page.Exit();
                Check(!page.InTray && closed, "explicit exit removes tray icon");
            }
            finally { if (!closed) page.Exit(); }

            var other = new Dashboard(new Preferences(null) { CloseToTray = false });
            other.Window.ShowActivated = false;
            other.Window.Show();
            bool exited = false;
            other.Window.Closed += (s, e) => exited = true;
            Click(other.Get<Button>("Quit"));
            Check(exited && !other.InTray, "disabled tray preference closes the application");
        }

        private static void CheckWindowNotifications()
        {
            var prefs = new Preferences(null) { Auto = true, Language = "en-US" };
            prefs.Smart.Idle = prefs.Smart.Minimized = false;
            var alerts = new Alerts();
            var page = new Dashboard(prefs, alerts);
            var window = page.Window;
            window.ShowActivated = false;
            window.Show();
            try
            {
                Pump(220);
                page.CheckPressure(0, 96);
                page.CheckPressure(15, 96);
                Check(!window.IsActive && window.IsVisible && alerts.Count == 1 && alerts.Ask,
                    "inactive window shows a reminder without taking focus");
                alerts.Reply("cancel");
                window.WindowState = WindowState.Minimized;
                Pump(350);
                page.CheckPressure(400, 70);
                page.CheckPressure(401, 96);
                page.CheckPressure(416, 96);
                Check(window.WindowState == WindowState.Minimized && alerts.Count == 2 && alerts.Ask,
                    "minimized reminder leaves the window minimized");
                alerts.Reply("cancel");
                prefs.SilentAuto = true;
                page.CheckPressure(800, 70);
                page.CheckPressure(801, 96);
                page.CheckPressure(816, 96);
                WaitForHistory(prefs, 1);
                Check(window.WindowState == WindowState.Minimized && alerts.Count == 3 && !alerts.Ask,
                    "minimized silent run reports completion");
                alerts.Reply("open");
                Pump(480);
                Check(window.IsActive && window.WindowState == WindowState.Normal, "opening the result restores the window");
                page.CheckPressure(1200, 70);
                page.CheckPressure(1201, 96);
                page.CheckPressure(1216, 96);
                WaitForHistory(prefs, 2);
                Check(alerts.Count == 3 && page.Get<Grid>("Overlay").Visibility == Visibility.Collapsed,
                    "active silent run opens no notification or dialog");
                prefs.SilentAuto = false;
                page.CheckPressure(1600, 70);
                page.CheckPressure(1601, 96);
                page.CheckPressure(1616, 96);
                Check(alerts.Count == 3 && page.Get<Grid>("Overlay").Visibility == Visibility.Visible,
                    "active window asks in the app only");
                Click(page.Get<Button>("Cancel"));
                Pump(260);
                var auto = page.Get<CheckBox>("Auto");
                auto.IsChecked = false;
                Click(auto);
                Click(page.Get<Button>("Go"));
                Pump(260);
                Click(page.Get<Button>("Confirm"));
                Pump(230);
                Check(!prefs.Auto && !page.Get<Button>("Go").IsEnabled && window.IsActive,
                    "manual optimization starts in foreground with monitoring off");
                window.WindowState = WindowState.Minimized;
                WaitForHistory(prefs, 3, false);
                Check(window.WindowState == WindowState.Minimized && !alerts.Ask && alerts.Count == 4 &&
                    alerts.Title == "Smart optimization complete", "minimize during manual run sends one completion");
                alerts.Reply("open");
                Pump(450);
                Check(window.IsActive && page.Get<Grid>("Overlay").Visibility == Visibility.Visible,
                    "manual notification opens the existing result");
                Click(page.Get<Button>("Dismiss"));
                Pump(260);
                Click(page.Get<Button>("Go"));
                Pump(260);
                Click(page.Get<Button>("Confirm"));
                WaitForHistory(prefs, 4, false);
                Check(alerts.Count == 4 && page.Get<Grid>("Overlay").Visibility == Visibility.Visible,
                    "foreground manual result has no duplicate notification");
            }
            finally { page.Exit(); }
        }

        private static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("FAILED: " + description);
            Console.WriteLine("OK " + description);
        }

        private static void Click(ButtonBase button)
        {
            if (!button.IsEnabled) throw new Exception("Disabled button");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        private static void VerifyPill(Button button)
        {
            foreach (string name in new [] { "fill", "layer" })
            {
                var border = (Border)button.Template.FindName(name, button);
                Check(border.ActualHeight > 0 && border.CornerRadius == new CornerRadius(border.ActualHeight / 2.0),
                    button.Name + " " + name + " ends in semicircles");
            }
        }

        private static void LanguageTests(Dashboard page, Preferences settings)
        {
            var body = page.Get<StackPanel>("DialogBody");
            var confirm = page.Get<Button>("Confirm");
            var openSettings = page.Get<Button>("Settings");
            var languagePicker = new Func<ContentControl>(() => body.Children.OfType<ContentControl>().Single(c => c.Content is UniformGrid));
            var picker = new Func<int, RadioButton>(n =>
                (RadioButton)((UniformGrid)languagePicker().Content).Children[n]);
            var zh = CultureInfo.GetCultureInfo("zh-TW");
            Check(new UiText("system", zh)["AppTitle"] == "内存助手" &&
                new UiText("system", CultureInfo.GetCultureInfo("en-GB"))["AppTitle"] == "Memory Assistant" &&
                new UiText("system", CultureInfo.GetCultureInfo("de-DE"))["AppTitle"] == "Memory Assistant" &&
                new UiText("en-US", zh)["AppTitle"] == "Memory Assistant", "system display language, fallback and override");
            Click(openSettings);
            picker(2).IsChecked = true;
            Click(page.Get<Button>("Dismiss"));
            Check(settings.Language == "zh-CN", "cancel language change");
            Click(openSettings);
            picker(2).IsChecked = true;
            Click(confirm);
            Render(page, "english");
            Check(page.Window.Title == "Memory Assistant" && openSettings.ToolTip.ToString() == "Settings" &&
                page.Get<TextBlock>("GoText").Text == "Optimize now" && settings.Language == "en-US", "live English UI");
            Click(page.Get<Button>("Quit"));
            Render(page, "tray-en");
            Check(page.Get<Button>("NotNow").Content.ToString() == "Not now" && confirm.Content.ToString() == "Turn on",
                "tray prompt follows the language choice");
            Click(page.Get<Button>("Dismiss"));
            page.Draw(new Snapshot { Total = 16L << 30, Available = 3L << 30, Commit = 17L << 30, Limit = 24L << 30 });
            Render(page, "high-en");
            Check(page.Get<TextBlock>("Status").Text == "High" && page.Get<Border>("StatusChip").Child == page.Get<TextBlock>("Status")
                && page.Get<Button>("Go").Content == page.Get<TextBlock>("GoText"), "text-only status and primary action");
            Click(openSettings);
            Render(page, "settings-en");
            var host = languagePicker();
            CheckSegmentState(host, 2);
            CheckSegmentState(page.Get<ContentControl>("ModePicker"), 0);
            var selection = (Border)host.Template.FindName("Selection", host);
            Check(host.Template == page.Get<ContentControl>("ModePicker").Template &&
                picker(2).Style == ((RadioButton)page.Get<UniformGrid>("Modes").Children[2]).Style &&
                selection.ActualHeight == 40 && selection.ActualWidth > 0 &&
                Math.Abs(((TranslateTransform)selection.RenderTransform).X - 2 * selection.ActualWidth) < .01,
                "mode and language share a 40 DIP selector positioned on English");
            Check(page.Get<ScrollViewer>("Scroller").ScrollableHeight == 0, "English settings fit without scrolling");
            Check(!body.Children.OfType<CheckBox>().Last().IsEnabled, "silent switch disabled until automatic optimization is on");
            body.Children.OfType<CheckBox>().First().IsChecked = false;
            VerifyPill(confirm);
            Click(confirm);
            Check(!settings.CloseToTray, "tray preference saved in general settings");
            Click(page.Get<Button>("Go"));
            Render(page, "smart-en");
            Check(body.Children.OfType<CheckBox>().Count() == 6 && page.Get<ScrollViewer>("Scroller").ScrollableHeight == 0 &&
                page.Get<Button>("Cancel").Visibility == Visibility.Visible && confirm.Content.ToString() == "Optimize now",
                "English review and cancel actions");
            Click(page.Get<Button>("Cancel"));
            var buttons = page.Get<UniformGrid>("Modes").Children;
            ((RadioButton)buttons[2]).IsChecked = true;
            Render(page, "deep-home-en");
            Click(page.Get<Button>("Options"));
            Render(page, "deep-en");
            Check(body.Children.OfType<CheckBox>().Count() == 8 &&
                body.Children.OfType<CheckBox>().All(b => b.Content.ToString().All(c => c < 128)), "English system options");
            Click(page.Get<Button>("Dismiss"));
            ((RadioButton)buttons[1]).IsChecked = true;
            Click(page.Get<Button>("Options"));
            Render(page, "game-en");
            Click(page.Get<Button>("Dismiss"));
            ((RadioButton)buttons[0]).IsChecked = true;
            Click(openSettings);
            picker(1).IsChecked = true;
            body.Children.OfType<CheckBox>().First().IsChecked = true;
            Click(confirm);
            Check(settings.Language == "zh-CN" && page.Window.Title == "内存助手", "switch back to Chinese");
        }

        private static void Render(Dashboard page, string name)
        {
            var root = (FrameworkElement)page.Window.Content;
            root.Measure(new Size(416, 668));
            root.Arrange(new Rect(0, 0, 416, 668));
            root.UpdateLayout();
            Pump(240);
            var output = new RenderTargetBitmap(416, 668, 96, 96, PixelFormats.Pbgra32);
            output.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(output));
            var previews = Directory.CreateDirectory(Path.Combine("build", "previews"));
            using (var file = File.Create(Path.Combine(previews.FullName, name + ".png"))) encoder.Save(file);
        }

        [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(IntPtr process);

        private static int Fixture()
        {
            using (var form = new System.Windows.Forms.Form())
            {
                var memory = new byte[48 << 20];
                Console.WriteLine(form.Handle);
                string command;
                while ((command = Console.ReadLine()) != null)
                {
                    if (command == "touch")
                    {
                        for (int i = 0; i < memory.Length; i += 4096) memory[i]++;
                    }
                    else if (command == "evict")
                    {
                        for (int i = 0; i < memory.Length; i += 4096) memory[i]++;
                        if (!EmptyWorkingSet(new IntPtr(-1))) return 1;
                    }
                    else return 1;
                    Console.WriteLine(command);
                }
                GC.KeepAlive(memory);
            }
            return 0;
        }

        private static string FixtureReply(System.Diagnostics.Process fixture)
        {
            var reply = fixture.StandardOutput.ReadLineAsync();
            if (!reply.Wait(15000)) throw new TimeoutException("Fixture did not respond within 15 seconds");
            return reply.Result;
        }

        internal static void FixtureCommand(System.Diagnostics.Process fixture, string command)
        {
            fixture.StandardInput.WriteLine(command);
            if (FixtureReply(fixture) != command) throw new Exception("Fixture failed to " + command);
        }

        private static int SmartTest(bool stress)
        {
            var start = new System.Diagnostics.ProcessStartInfo(typeof(Checks).Assembly.Location, "--idle-fixture") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            using (var fixture = System.Diagnostics.Process.Start(start))
            {
                try
                {
                    long hwnd;
                    if (!long.TryParse(FixtureReply(fixture), out hwnd)) throw new Exception("Fixture failed to start");
                    Memory.SmartSession.CheckFixture(fixture, new IntPtr(hwnd), stress);
                    Console.WriteLine("OK excluded, idle, cooldown" + (stress ? ", eviction, focus transitions" : ""));
                }
                finally { fixture.StandardInput.Close(); fixture.WaitForExit(3000); }
            }
            return 0;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (Array.IndexOf(args, "--idle-fixture") >= 0) return Fixture();
                if (Array.IndexOf(args, "--smart-test") >= 0) return SmartTest(false);
                if (Array.IndexOf(args, "--smart-stress") >= 0) return SmartTest(true);
                if (Array.IndexOf(args, "--software") >= 0) RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                if (Array.IndexOf(args, "--profile") >= 0) return Profile();
                System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                if (Array.IndexOf(args, "--toast") >= 0) { CheckNativeToast(); return 0; }
                if (Array.IndexOf(args, "--toast-action") >= 0) { SendToastAction(); return 0; }
                if (Array.IndexOf(args, "--tray") >= 0)
                {
                    new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    CheckTray();
                    CheckWindowNotifications();
                    return 0;
                }
                var live = Memory.Sample();
                Check(live.Available > 0 && live.Available <= live.Total && live.Commit <= live.Limit &&
                    live.Percent > 0 && live.Percent <= 100, "live physical and commit counters");
                Check(Memory.Valid(ActionSet.Deep) && !Memory.Valid(ActionSet.All) &&
                    !Memory.Valid(ActionSet.None) && !Memory.Valid((ActionSet)256), "worker allowlist");
                Check(!Memory.AllowedName("JAVAthough", "javathough.exe") && !Memory.AllowedName("javaw", "") &&
                    !Memory.AllowedName("explorer", "") && Memory.AllowedName("demo", "other"), "protected names");
                using (var self = System.Diagnostics.Process.GetCurrentProcess())
                    Check(Memory.ImageName(new IntPtr(-1), new System.Text.StringBuilder(512)) == self.ProcessName &&
                        Memory.ImageName(new IntPtr(-1), new System.Text.StringBuilder(4)) == self.ProcessName,
                        "process name lookup and long path fallback");
                Check(Snapshot.Delta(-1024 * 1024) == "−1 MB" && Snapshot.Delta(0) == "0 MB", "signed change");
                var p = new Pressure();
                Check(!p.Ready(0, 90, 85, false) && !p.Ready(10, 88, 85, true) &&
                    !p.Ready(22, 76, 85, true) && !p.Ready(28, 90, 85, true) && p.Ready(43, 91, 85, true),
                    "continuous pressure only");
                p.Reset(43);
                Check(!p.Ready(350, 90, 85, true) && !p.Ready(351, 80, 85, true) &&
                    !p.Ready(352, 88, 85, true) && p.Ready(367, 88, 85, true), "recovery threshold");
                p.Reset(367);
                Check(!p.Ready(400, 60, 85, true) && !p.Ready(450, 93, 85, true) &&
                    !p.Ready(500, 93, 85, true), "cooldown");
                var dir = Path.GetFullPath("build/test-data");
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, "preferences.txt"), new[] {"1", "85", "True", "True", "True", "32", "test.exe"});
                var disk = new Preferences(dir);
                Check(!disk.SilentAuto && !new Preferences(null).SilentAuto, "silent optimization defaults off on upgrade and first use");
                disk.SilentAuto = true;
                Check(disk.Language == "system" && disk.Excluded == "test.exe", "upgrade from seven-line settings");
                Check(disk.CloseToTray && new Preferences(null).CloseToTray, "new and upgraded settings enable close to tray");
                disk.CloseToTray = false;
                disk.Language = "en-US";
                disk.Smart.Level = 2;
                disk.Smart.Children = disk.Smart.Feedback = disk.Smart.Protect = false;
                for (int i = 0; i < 32; i++) disk.Record("row" + i + "\nmessage");
                Check(disk.Save(), "save");
                var loaded = new Preferences(dir);
                Check(loaded.SilentAuto, "silent preference persists");
                Check(!loaded.CloseToTray, "disabled tray preference persists");
                Check(loaded.Smart.Level == 2 && !loaded.Smart.Children && !loaded.Smart.Feedback && !loaded.Smart.Protect &&
                    loaded.Smart.Idle && loaded.Smart.Minimized && loaded.Smart.Adaptive, "smart options round trip");
                File.WriteAllLines(Path.Combine(dir, "preferences.txt"), new[] {"0", "85", "False", "False", "True", "7", "", "en-US"});
                Check(!new Preferences(dir).Smart.IncludesApps, "migration preserves self-only mode");
                var policy = new SmartOptions();
                Check(Memory.SmartSession.TestFamilies(), "skip excluded families, visible apps and disabled roots");
                Check(Memory.SmartSession.Budget(1, true, 91) > Memory.SmartSession.Budget(1, true, 60) &&
                    Memory.SmartSession.Budget(2, false, 40) == Memory.SmartSession.Budget(2, false, 99) &&
                    Memory.SmartSession.Score(policy, 450, .01, 0, 150, .8) > Memory.SmartSession.Score(policy, 50, .01, 0, 150, .2) &&
                    Memory.SmartSession.Score(policy, 500, .8, 0, 150, 1) < 0 &&
                    Memory.SmartSession.Score(policy, 500, 0, 1, 150, 1) < 0 &&
                    Memory.SmartSession.Score(policy, 500, 0, 0, 5, 1) < 0 &&
                    Memory.SmartSession.Retained(500, 100, 420) == .2, "adaptive limits, ranking, activity and rebound");
                Check(loaded.Language == "en-US" && loaded.Mode == 1 && loaded.Auto && loaded.Excluded == "test.exe" && loaded.Deep == ActionSet.Combine &&
                    loaded.Records.Count == 30 && loaded.Records[0] == "row31\nmessage", "settings and bounded history");
                var report = new RunReport { Time = "12-01 12:00:00", Mode = 2, Requested = 7, Succeeded = 1 };
                Check(RunReport.History(report.Serialize(), new UiText("en-US")).Contains("Failed or unsupported") &&
                    RunReport.History(report.Serialize(), new UiText("zh-CN")).Contains("清除所有待机内存"), "localized partial results");
                report.Error = 1223;
                Check(RunReport.History(report.Serialize(), new UiText("en-US")).Contains("Optimization canceled") &&
                    RunReport.History("原始记录", new UiText("en-US")) == "原始记录", "localized cancellation and legacy history");
                new Application();
                CheckAutomatic();
                var prefs = new Preferences(null) { Language = "zh-CN" };
                var ui = new Dashboard(prefs, new Alerts { Enabled = false });
                Check(ui.Window.ResizeMode == ResizeMode.CanMinimize && !ui.Window.AllowsTransparency &&
                    ui.Window.WindowStartupLocation == WindowStartupLocation.CenterScreen &&
                    ui.Window.Width <= 416 && ui.Window.Height <= 668, "fixed-size centered window");
                ui.Draw(live);
                Render(ui, "live");
                ui.Draw(new Snapshot { Total = 16L << 30, Available = 6L << 30, Commit = 12L << 30, Limit = 24L << 30 });
                Render(ui, "overview");
                var arc = (PathGeometry)ui.Get<System.Windows.Shapes.Path>("ValueArc").Data;
                var segment = (ArcSegment)arc.Figures[0].Segments[0];
                var before = segment.Point;
                ui.Draw(new Snapshot { Total = 16L << 30, Available = 1L << 30 });
                Check(segment.Point != before && segment.IsLargeArc && ui.Get<TextBlock>("Percent").Text == "94" &&
                    ui.Get<System.Windows.Documents.Run>("Available").Text == Snapshot.Size(1L << 30),
                    "reused arc and memory labels track new readings");
                ui.Draw(new Snapshot { Total = 16L << 30, Available = 6L << 30, Commit = 12L << 30, Limit = 24L << 30 });
                VerifyPill(ui.Get<Button>("Go"));
                LanguageTests(ui, prefs);
                Click(ui.Get<Button>("Quit"));
                Render(ui, "tray");
                Click(ui.Get<Button>("Cancel"));
                Click(ui.Get<Button>("Settings"));
                Render(ui, "settings");
                Check(ui.Get<ScrollViewer>("Scroller").ScrollableHeight == 0, "Chinese settings fit without scrolling");
                var slider = ui.Get<StackPanel>("DialogBody").Children.OfType<Slider>().Single();
                slider.Value = 90;
                Click(ui.Get<Button>("Confirm"));
                Check(prefs.Threshold == 90, "threshold change");
                var modes = ui.Get<UniformGrid>("Modes");
                ((RadioButton)modes.Children[1]).IsChecked = true;
                prefs.Auto = true;
                ui.CheckPressure(0, 95);
                ui.CheckPressure(15, 95);
                Check(ui.Get<TextBlock>("DialogTitle").Text == "智能模式" && prefs.Mode == 1 && prefs.Records.Count == 0,
                    "unavailable notification falls back to Smart review without switching modes");
                Click(ui.Get<Button>("Cancel"));
                ui.CheckPressure(31, 95);
                Check(ui.Get<Grid>("Overlay").Visibility == Visibility.Collapsed && prefs.Records.Count == 0,
                    "cancel automatic review without immediate repeat");
                prefs.Auto = false;
                Click(ui.Get<Button>("Go"));
                Render(ui, "game");
                Click(ui.Get<Button>("Dismiss"));
                Check(prefs.Mode == 1 && prefs.Records.Count == 0, "game confirmation cancellation");
                ((RadioButton)modes.Children[2]).IsChecked = true;
                Click(ui.Get<Button>("Go"));
                Render(ui, "deep");
                var body = ui.Get<StackPanel>("DialogBody");
                var low = (CheckBox)body.Children[4];
                low.IsChecked = true;
                Click(low);
                Check(((CheckBox)body.Children[3]).IsChecked == false, "standby options mutually exclusive");
                Click(ui.Get<Button>("Dismiss"));
                Check(prefs.Deep == ActionSet.Deep && prefs.Records.Count == 0, "deep cancellation leaves preferences intact");
                ui.Draw(new Snapshot { Total = 32L << 30, Available = 1L << 30 });
                ui.Get<CheckBox>("Auto").IsChecked = true;
                Render(ui, "high");
                prefs.Record("12-23 10:00  ·  自动优化结果\n可用内存变化  +25 MB");
                Click(ui.Get<Button>("History"));
                Render(ui, "history");
                Click(ui.Get<Button>("Confirm"));
                Check(ui.Get<Grid>("Overlay").Visibility == Visibility.Collapsed, "history navigation");
                ((RadioButton)modes.Children[0]).IsChecked = true;
                Click(ui.Get<Button>("Options"));
                Render(ui, "smart-settings");
                var strength = (UniformGrid)((ContentControl)body.Children[1]).Content;
                var switches = body.Children.OfType<CheckBox>().ToArray();
                Check(((RadioButton)strength.Children[1]).IsChecked == true && switches.Length == 6 &&
                    switches.All(b => b.IsChecked == true), "balanced defaults and six smart controls");
                ((RadioButton)strength.Children[2]).IsChecked = true;
                switches[0].IsChecked = switches[1].IsChecked = false;
                Click(ui.Get<Button>("Confirm"));
                Check(!prefs.Smart.IncludesApps && prefs.Smart.Level == 2 && prefs.Mode == 0 && !prefs.Auto && prefs.Records.Count == 1,
                    "saving smart settings does not run cleanup");
                Click(ui.Get<Button>("Go"));
                body.Children.OfType<CheckBox>().First().IsChecked = true;
                Render(ui, "smart-review");
                Click(ui.Get<Button>("Cancel"));
                Check(!prefs.Smart.IncludesApps && prefs.Records.Count == 1, "cancel discards edits and skips cleanup");
                Click(ui.Get<Button>("Go"));
                Check(!body.Children.OfType<CheckBox>().First().IsChecked.Value && !prefs.Smart.IncludesApps, "only the test process is eligible");
                var frame = new DispatcherFrame();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                poll.Tick += (s, e) => {
                    if (prefs.Records.Count > 1 || watch.Elapsed.TotalSeconds > 8) frame.Continue = false;
                };
                Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => Click(ui.Get<Button>("Confirm"))));
                poll.Start();
                Dispatcher.PushFrame(frame);
                poll.Stop();
                Check(prefs.Records.Count == 2 && RunReport.History(prefs.Records[0], new UiText("zh-CN")).Contains("已优化内存助手") &&
                    RunReport.History(prefs.Records[0], new UiText("en-US")).Contains("Memory Assistant was optimized") &&
                    ui.Get<Grid>("Overlay").Visibility == Visibility.Visible, "self-only optimization and result");
                Render(ui, "result");
                if (Array.IndexOf(args, "--window") >= 0)
                {
                    var livePage = new Dashboard(new Preferences(null));
                    var window = livePage.Window;
                    window.ShowActivated = false;
                    livePage.Start();
                    window.Show();
                    window.UpdateLayout();
                    var center = window.PointToScreen(new Point(window.ActualWidth / 2, window.ActualHeight / 2));
                    var monitor = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)center.X, (int)center.Y));
                    var area = monitor.WorkingArea;
                    double dx = Math.Abs(center.X - area.Left - area.Width / 2.0);
                    double dy = Math.Abs(center.Y - area.Top - area.Height / 2.0);
                    Console.WriteLine("Window: {0} x {1} DIP, center offset {2}, {3} px", window.ActualWidth, window.ActualHeight, dx, dy);
                    Check(dx <= 2 && dy <= 2 && window.ResizeMode == ResizeMode.CanMinimize, "native window placement");
                    CheckMotion(livePage);
                    livePage.Exit();
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
