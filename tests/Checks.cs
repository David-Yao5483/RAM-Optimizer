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

namespace RamOptimizer
{
    internal static class Checks
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int WindowStyle(IntPtr window, int index);

        private static void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var stop = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            stop.Tick += (s, e) => frame.Continue = false;
            stop.Start();
            Dispatcher.PushFrame(frame);
            stop.Stop();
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
            var track = (TranslateTransform)page.Get<Border>("ModeSelection").RenderTransform;
            var buttons = page.Get<UniformGrid>("Modes").Children;
            var toggle = page.Get<CheckBox>("Auto");
            var thumb = (TranslateTransform)((Grid)toggle.Template.FindName("thumb", toggle)).RenderTransform;
            var card = page.Get<Border>("DialogCard");
            var overlay = page.Get<Grid>("Overlay");
            int slideFrames = 0, switchFrames = 0, entryFrames = 0, exitFrames = 0;
            bool exiting = false;
            EventHandler sample = (s, e) => {
                if (track.X > 0 && track.X < 244) slideFrames++;
                if (thumb.X > 0 && thumb.X < 20) switchFrames++;
                if (card.Opacity > 0 && card.Opacity < 1) { if (exiting) exitFrames++; else entryFrames++; }
            };
            CompositionTarget.Rendering += sample;
            Click((Button)buttons[2]);
            toggle.IsChecked = true;
            Pump(350);
            Check(track.X == 244 && thumb.X == 20, "mode and switch endpoints");
            Click((Button)buttons[0]);
            toggle.IsChecked = false;
            Pump(70);
            double middle = track.X;
            Click((Button)buttons[1]);
            Check(Math.Abs(track.X - middle) < 1, "no jump on retarget");
            Pump(340);
            Check(track.X == 122 && thumb.X == 0, "repeated switching");
            Click(page.Get<Button>("Options"));
            Pump(310);
            Check(card.Opacity == 1 && overlay.Visibility == Visibility.Visible, "dialog entered");
            var option = (CheckBox)page.Get<StackPanel>("DialogBody").Children[0];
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
            Click(page.Get<Button>("Settings"));
            Pump(60);
            Click(page.Get<Button>("Dismiss"));
            Pump(280);
            Check(overlay.Visibility == Visibility.Collapsed && page.Get<Grid>("Home").IsEnabled, "interrupted dialog entry");
            Click(page.Get<Button>("Minimize"));
            Pump(500);
            Check(window.WindowState == WindowState.Minimized, "title bar system minimize");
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
            using (var file = File.Create("build/" + name + ".png")) encoder.Save(file);
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                var live = Memory.Sample();
                Check(live.Available > 0 && live.Available <= live.Total && live.Commit <= live.Limit &&
                    live.Percent > 0 && live.Percent <= 100, "live physical and commit counters");
                Check(Memory.Valid(ActionSet.Deep) && !Memory.Valid(ActionSet.All) &&
                    !Memory.Valid(ActionSet.None) && !Memory.Valid((ActionSet)256), "worker allowlist");
                Check(!Memory.AllowedName("JAVAthough", "javathough.exe") && !Memory.AllowedName("javaw", "") &&
                    !Memory.AllowedName("explorer", "") && Memory.AllowedName("demo", "other"), "protected names");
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
                var disk = new Preferences(dir) { Mode = 1, Excluded = "test.exe", Auto = true, Deep = ActionSet.Combine };
                for (int i = 0; i < 32; i++) disk.Record("row" + i + "\nmessage");
                Check(disk.Save(), "save");
                var loaded = new Preferences(dir);
                Check(loaded.Mode == 1 && loaded.Auto && loaded.Excluded == "test.exe" && loaded.Deep == ActionSet.Combine &&
                    loaded.Records.Count == 30 && loaded.Records[0] == "row31\nmessage", "settings and bounded history");
                new Application();
                var prefs = new Preferences(null);
                var ui = new Dashboard(prefs);
                Check(ui.Window.ResizeMode == ResizeMode.CanMinimize && !ui.Window.AllowsTransparency &&
                    ui.Window.WindowStartupLocation == WindowStartupLocation.CenterScreen &&
                    ui.Window.Width <= 416 && ui.Window.Height <= 668, "fixed-size centered window");
                ui.Draw(live);
                Render(ui, "live");
                ui.Draw(new Snapshot { Total = 16L << 30, Available = 6L << 30, Commit = 12L << 30, Limit = 24L << 30 });
                Render(ui, "overview");
                Click(ui.Get<Button>("Settings"));
                Render(ui, "settings");
                var slider = (Slider)ui.Get<StackPanel>("DialogBody").Children[1];
                slider.Value = 90;
                Click(ui.Get<Button>("Confirm"));
                Check(prefs.Threshold == 90, "threshold change");
                var modes = ui.Get<UniformGrid>("Modes");
                Click((Button)modes.Children[1]);
                Click(ui.Get<Button>("Go"));
                Render(ui, "game");
                Click(ui.Get<Button>("Dismiss"));
                Check(prefs.Mode == 1 && prefs.Records.Count == 0, "game confirmation cancellation");
                Click((Button)modes.Children[2]);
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
                Click((Button)modes.Children[0]);
                Click(ui.Get<Button>("Options"));
                ((CheckBox)body.Children[0]).IsChecked = false;
                Click(ui.Get<Button>("Confirm"));
                Check(!prefs.Background && prefs.Mode == 0 && !prefs.Auto, "only the test process is eligible");
                var frame = new DispatcherFrame();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                poll.Tick += (s, e) => {
                    if (prefs.Records.Count > 1 || watch.Elapsed.TotalSeconds > 8) frame.Continue = false;
                };
                Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() => Click(ui.Get<Button>("Go"))));
                poll.Start();
                Dispatcher.PushFrame(frame);
                poll.Stop();
                Check(prefs.Records.Count == 2 && prefs.Records[0].Contains("已整理本程序") &&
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
                    window.Close();
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
