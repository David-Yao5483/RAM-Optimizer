using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Shape = System.Windows.Shapes.Path;

[assembly: AssemblyTitle("内存助手")]
[assembly: AssemblyProduct("RAM Optimizer")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]
[assembly: AssemblyInformationalVersion("1.1.1")]

namespace RamOptimizer
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            int mask;
            if (args.Length != 0)
                return args.Length == 2 && args[0] == "--system" && int.TryParse(args[1], out mask)
                    ? Memory.Worker((ActionSet)mask) : 1;
            bool first;
            bool newSignal;
            using (var instance = new System.Threading.Mutex(true, @"Local\RAMOptimizer.Main.1", out first))
            using (var reopen = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,
                @"Local\RAMOptimizer.Reopen.1", out newSignal))
            {
                if (!first && !newSignal)
                {
                    reopen.Set();
                    return 0;
                }
                var prefs = new Preferences(Preferences.DefaultFolder);
                if (!first)
                {
                    // Older versions hold the mutex but do not listen for reopen requests.
                    var ui = new UiText(prefs.Language);
                    MessageBox.Show(ui["AlreadyRunning"], ui["AppTitle"]);
                    return 0;
                }
                var app = new Application();
                var main = new Dashboard(prefs);
                app.SessionEnding += (s, e) => main.EndSession();
                var listener = System.Threading.ThreadPool.RegisterWaitForSingleObject(reopen, (s, timedOut) =>
                    app.Dispatcher.BeginInvoke(new Action(main.Restore)), null, -1, false);
                main.Start();
                try { return app.Run(main.Window); }
                finally { listener.Unregister(null); }
            }
        }
    }

    internal sealed class Dashboard
    {
        internal readonly Window Window;
        internal readonly InputCue Cues;
        private readonly Preferences prefs;
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer saveDelay = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Memory.SmartSession smart = new Memory.SmartSession();
        private readonly Pressure pressure = new Pressure();
        private readonly INotifications notifications;
        private bool pendingReview;
        private bool Background { get { return InTray || Window.WindowState == WindowState.Minimized || !Window.IsActive; } }
        private UiText ui;
        private readonly string[] icons = {
            "M10 1 L11.5 7.5 L18 10 L11.5 12.5 L10 19 L7.5 12.5 L1 10 L7.5 7.5 Z",
            "M6 5 H14 Q17 5 18 10 L19 15 Q19 18 16 16 L13 13 H7 L4 16 Q1 18 1 15 L2 10 Q3 5 6 5 Z M5 9.5 H9 M7 7.5 V11.5 M13 10.5 H13.3 M15 8.5 H15.3",
            "M1 6 L10 1 L19 6 L10 11 Z M1 10 L10 15 L19 10 M1 14 L10 19 L19 14" };
        private Snapshot current;
        private readonly ArcSegment gauge = new ArcSegment { Size = new Size(98, 98), SweepDirection = SweepDirection.Clockwise };
        private readonly TranslateTransform marker = new TranslateTransform();
        private int lastPercent = -1, lastArc = -1;
        private long lastUsed = -1, lastAvailable = -1, lastTotal = -1;
        private Run usedText, availableText, totalText;
        private TextBlock percentText, statusText;
        private bool running, editing, leaving;
        private bool exiting, closePending;
        private TrayIcon tray;
        internal bool InTray { get { return tray != null; } }
        private IInputElement previousFocus;
        private Action confirm;
        private Brush Primary { get { return (Brush)Window.Resources["Primary"]; } }
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int length);
        [StructLayout(LayoutKind.Sequential)]
        private struct FlashInfo { public int Size; public IntPtr Handle; public uint Flags, Count, Timeout; }
        [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);
        private static Brush Paint(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
        internal T Get<T>(string name) where T : class { return (T)Window.FindName(name); }
        private Button Btn(string name) { return Get<Button>(name); }
        private TextBlock Label(string name) { return Get<TextBlock>(name); }
        private StackPanel Body { get { return Get<StackPanel>("DialogBody"); } }
        private long Now { get { return clock.ElapsedMilliseconds / 1000; } }
        internal Dashboard(Preferences options, INotifications alerts = null)
        {
            prefs = options;
            notifications = alerts ?? new Notifications();
            Application.Current.Resources["HalfHeight"] = new PillRadius();
            var assembly = Assembly.GetExecutingAssembly();
            var mapper = new XamlTypeMapper(new string[0]);
            mapper.AddMappingProcessingInstruction("urn:ram-optimizer", "RamOptimizer", assembly.FullName);
            using (var stream = assembly.GetManifestResourceStream("Main.xaml"))
                Window = (Window)XamlReader.Load(stream, new ParserContext { XamlTypeMapper = mapper });
            Cues = new InputCue(Window);
            ui = new UiText(prefs.Language);
            ui.Apply(Window);
            // Keep WS_CAPTION and WS_MINIMIZEBOX for Explorer and DWM. Only the visuals are custom.
            WindowChrome.SetWindowChrome(Window, new WindowChrome {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false
            });
            Window.SourceInitialized += (s, e) => {
                // DWMWA_WINDOW_CORNER_PREFERENCE is ignored on Windows 10.
                int round = 2;
                DwmSetWindowAttribute(new WindowInteropHelper(Window).Handle, 33, ref round, sizeof(int));
            };
            Rect work = SystemParameters.WorkArea;
            double scale = Math.Min(1, Math.Min((work.Width - 12) / 416, (work.Height - 12) / 668));
            Window.Width = Math.Round(416 * scale);
            Window.Height = Math.Round(668 * scale);
            Get<Grid>("TitleBar").MouseLeftButtonDown += (s, e) => {
                if (e.LeftButton == MouseButtonState.Pressed) Window.DragMove();
            };
            Btn("Minimize").Click += (s, e) => SystemCommands.MinimizeWindow(Window);
            Btn("Quit").Click += (s, e) => RequestClose();
            Window.Closing += (s, e) => {
                if (exiting) return;
                if (running) { e.Cancel = true; return; }
                if (!prefs.CloseToTray) return;
                // WPF disallows hiding the window until the Closing event has returned.
                e.Cancel = true;
                if (closePending) return;
                closePending = true;
                Window.Dispatcher.BeginInvoke(new Action(() => {
                    closePending = false;
                    if (!exiting && !InTray) RequestClose();
                }));
            };
            saveDelay.Tick += (s, e) => {
                saveDelay.Stop();
                if (!prefs.Save() && !editing && !running)
                {
                    if (InTray) Restore();
                    Show(ui["SaveError"], ui["OK"], null);
                    Note(ui["SaveHelp"]);
                }
            };
            Window.Closed += (s, e) => {
                EndSession();
                timer.Stop();
                if (saveDelay.IsEnabled) { saveDelay.Stop(); prefs.Save(); }
            };
            Btn("Go").Click += (s, e) => Request();
            Btn("Options").Click += (s, e) => Configure(false);
            Btn("History").Click += (s, e) => History();
            Btn("Settings").Click += (s, e) => Settings();
            Btn("Cancel").Click += (s, e) => Hide();
            Btn("NotNow").Click += (s, e) => Hide(MinimizeToTray);
            Btn("Dismiss").Click += (s, e) => Hide();
            Btn("Confirm").Click += (s, e) => Hide(confirm);
            Window.PreviewKeyDown += (s, e) => {
                if (editing && e.Key == Key.Escape) { Hide(); e.Handled = true; }
            };
            var toggle = Get<CheckBox>("Auto");
            toggle.IsChecked = prefs.Auto;
            SetupSwitch(toggle);
            toggle.Click += (s, e) => {
                prefs.Auto = toggle.IsChecked == true;
                if (!prefs.Auto)
                {
                    prefs.SilentAuto = false;
                    ClearReview();
                    pressure.Ready(Now, 0, prefs.Threshold, false);
                }
                Refresh();
                Save();
            };
            var modes = Get<UniformGrid>("Modes");
            for (int i = 0; i < icons.Length; i++)
            {
                var mode = new RadioButton { Tag = Geometry.Parse(icons[i]) };
                mode.SetResourceReference(ContentControl.ContentProperty, "Mode" + i);
                modes.Children.Add(mode);
            }
            SetupSegments(Get<ContentControl>("ModePicker"), prefs.Mode, SelectMode);
            DrawBackground();
            Window.Activated += (s, e) => ReviewPending();
            Window.StateChanged += (s, e) => {
                if (Window.WindowState != WindowState.Minimized && !running) Tick();
            };
            Refresh();
            timer.Tick += (s, e) => Tick();
        }
        internal void Start() { Tick(); timer.Start(); }

        private void RequestClose()
        {
            if (running || leaving || exiting || InTray) return;
            if (!prefs.CloseToTray) { Window.Close(); return; }
            if (editing) { Hide(); return; }
            if (prefs.Auto) { MinimizeToTray(); return; }
            if (Window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(Window);
            Show(ui["TrayQuestion"], ui["TrayEnable"], () => {
                prefs.Auto = true;
                Get<CheckBox>("Auto").IsChecked = true;
                Save();
                MinimizeToTray();
            });
            Btn("NotNow").Visibility = Btn("Cancel").Visibility = Visibility.Visible;
            Note(ui.Format("TrayPrompt", prefs.Threshold));
        }

        private void MinimizeToTray()
        {
            if (exiting || InTray) return;
            var icon = new TrayIcon(Window, ui, Restore, Exit);
            if (!icon.Show())
            {
                icon.Dispose();
                Show(ui["TrayError"], ui["OK"], null);
                Note(ui["TrayRecovery"]);
                return;
            }
            tray = icon;
            Cues.Clear();
            Window.Hide();
            if (!prefs.Auto)
            {
                timer.Stop();
                pressure.Ready(Now, 0, prefs.Threshold, false);
            }
        }

        internal void Restore()
        {
            if (exiting) return;
            if (InTray)
            {
                tray.Dispose();
                tray = null;
                Window.Show();
                timer.Start();
                Tick();
            }
            if (Window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(Window);
            Window.Activate();
            ReviewPending();
            if (editing) Btn("Dismiss").Focus();
        }

        internal void EndSession()
        {
            if (exiting) return;
            exiting = true;
            notifications.Dispose();
            if (InTray) { tray.Dispose(); tray = null; }
        }

        internal void Exit()
        {
            EndSession();
            Window.Close();
        }

        private void SelectMode(int index)
        {
            if (prefs.Mode == index) return;
            prefs.Mode = index;
            Refresh();
            Save();
        }

        private void Save()
        {
            // Coalesce rapid clicks and keep file writes outside the transition.
            saveDelay.Stop();
            saveDelay.Start();
        }

        private static int TravelTime(double remaining, double span, int duration)
        {
            if (span <= 0 || remaining < .1) return 0;
            return (int)Math.Max(65, duration * Math.Sqrt(Math.Min(1, remaining / span)));
        }

        private void Animate(DependencyObject target, DependencyProperty property, double value,
            int milliseconds, EasingMode easing, Action finished = null)
        {
            // Capture the displayed position, including any interrupted transition.
            double from = (double)target.GetValue(property);
            var animatable = (IAnimatable)target;
            if (milliseconds == 0 || !Window.IsVisible || !SystemParameters.ClientAreaAnimation || Math.Abs(from - value) < .001)
            {
                target.SetValue(property, value);
                animatable.BeginAnimation(property, null);
                if (finished != null) finished();
                return;
            }
            // WPF reads the base value before the first clock tick. Publishing the
            // destination here would briefly flash the endpoint on a first or fast click.
            target.SetValue(property, from);
            var motion = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(milliseconds)) {
                FillBehavior = FillBehavior.HoldEnd, EasingFunction = new SineEase { EasingMode = easing }
            };
            if (finished != null) motion.Completed += (s, e) => {
                // Don't keep a dismissed dialog's controls alive through its last animation clock.
                var callback = finished;
                finished = null;
                if (callback != null) callback();
            };
            animatable.BeginAnimation(property, motion, HandoffBehavior.SnapshotAndReplace);
        }

        private void SetupSwitch(CheckBox box)
        {
            box.Style = (Style)Window.Resources[typeof(CheckBox)];
            box.ApplyTemplate();
            var thumb = (Grid)box.Template.FindName("thumb", box);
            var track = (Border)box.Template.FindName("onTrack", box);
            var face = (UIElement)box.Template.FindName("onThumb", box);
            var motion = new TranslateTransform();
            thumb.RenderTransform = motion;
            Action<bool> update = animate => {
                double on = box.IsChecked == true ? 1 : 0;
                int ms = animate && box.IsVisible ? TravelTime(Math.Abs(20 * on - motion.X), 20, 180) : 0;
                Animate(motion, TranslateTransform.XProperty, 20 * on, ms, EasingMode.EaseInOut);
                Animate(track, UIElement.OpacityProperty, on, ms, EasingMode.EaseInOut);
                Animate(face, UIElement.OpacityProperty, on, ms, EasingMode.EaseInOut);
            };
            update(false);
            box.Checked += (s, e) => update(true);
            box.Unchecked += (s, e) => update(true);
        }
        // The selection and focus ring travel together, including on a reversed transition.
        private void SetupSegments(ContentControl host, int selected, Action<int> changed)
        {
            var group = (UniformGrid)host.Content;
            if (selected < 0 || selected >= group.Children.Count) selected = 0;
            host.Template = (ControlTemplate)Window.Resources["SegmentGroup"];
            host.Focusable = false;
            host.ApplyTemplate();
            var frame = (Grid)host.Template.FindName("Segments", host);
            var fill = (Border)host.Template.FindName("Selection", host);
            var focus = (Border)host.Template.FindName("FocusRing", host);
            var motion = new TranslateTransform();
            fill.RenderTransform = motion;
            var glyphs = new object[group.Children.Count];
            var labels = new TranslateTransform[group.Children.Count];
            var check = (Geometry)Window.Resources["CheckMark"];
            int shown = -1, revision = 0;
            // Radio buttons handle input/accessibility only. No destination state layer
            // or check mark can appear ahead of the animated surface.
            Action<bool> position = animate => {
                int request = ++revision;
                if (shown >= 0 && shown != selected)
                {
                    var previous = (RadioButton)group.Children[shown];
                    previous.Tag = glyphs[shown];
                    previous.ClearValue(Control.ForegroundProperty);
                    shown = -1;
                }
                focus.CornerRadius = new CornerRadius(0);
                double x = selected * frame.ActualWidth / group.Columns;
                int ms = animate ? TravelTime(Math.Abs(x - motion.X), frame.ActualWidth / group.Columns, 260) : 0;
                // Leave the icon column in layout. Slide text-only labels into place
                // with the selection so revealing the check never shifts the text.
                for (int i = 0; i < labels.Length; i++)
                    if (labels[i] != null)
                        Animate(labels[i], TranslateTransform.XProperty, i == selected ? 0 : -13, ms, EasingMode.EaseInOut);
                Animate(motion, TranslateTransform.XProperty, x, ms, EasingMode.EaseInOut, () => {
                    if (request != revision) return;
                    shown = selected;
                    var item = (RadioButton)group.Children[shown];
                    item.Tag = check;
                    item.Foreground = (Brush)Window.Resources["OnSecondaryContainer"];
                    focus.CornerRadius = shown == 0 ? new CornerRadius(19, 0, 0, 19) :
                        shown == group.Columns - 1 ? new CornerRadius(0, 19, 19, 0) : new CornerRadius(0);
                });
            };
            frame.SizeChanged += (s, e) => {
                var mask = new RectangleGeometry(new Rect(e.NewSize), 20, 20);
                mask.Freeze();
                frame.Clip = mask;
                position(false);
            };
            for (int i = 0; i < group.Children.Count; i++)
            {
                int index = i;
                var item = (RadioButton)group.Children[i];
                glyphs[i] = item.Tag;
                item.Style = (Style)Window.Resources["Segment"];
                if (glyphs[i] == null)
                {
                    item.ApplyTemplate();
                    var row = (StackPanel)item.Template.FindName("LabelRow", item);
                    row.RenderTransform = labels[i] = new TranslateTransform();
                }
                item.IsChecked = item.IsTabStop = i == selected;
                item.Checked += (s, e) => {
                    ((RadioButton)group.Children[selected]).IsTabStop = false;
                    item.IsTabStop = true;
                    selected = index;
                    position(true);
                    changed(index);
                };
            }
            position(false);
            group.PreviewKeyDown += (s, e) => {
                int index, count = group.Children.Count;
                switch (e.Key)
                {
                    case Key.Left: case Key.Up: index = (selected + count - 1) % count; break;
                    case Key.Right: case Key.Down: index = (selected + 1) % count; break;
                    case Key.Home: index = 0; break;
                    case Key.End: index = count - 1; break;
                    default: return;
                }
                e.Handled = true;
                var item = (RadioButton)group.Children[index];
                item.IsChecked = true;
                item.Focus();
            };
        }
        private void Refresh()
        {
            var group = Get<UniformGrid>("Modes");
            for (int i = 0; i < group.Children.Count; i++)
            {
                var mode = (RadioButton)group.Children[i];
                AutomationProperties.SetName(mode, ui.Format("ModeTitle", ui["Mode" + i]));
                AutomationProperties.SetItemStatus(mode, ui[prefs.Mode == i ? "Selected" : "NotSelected"]);
            }
            Label("Hint").Text = ui[prefs.Mode == 0 ? (prefs.Smart.IncludesApps ? "SmartHint" : "SelfHint") :
                prefs.Mode == 1 ? (prefs.GameLow ? "GameHint" : "GameLocalHint") : "DeepHint"];
            Label("AutoHint").Text = ui.Format(prefs.Auto && prefs.SilentAuto ? "SilentHint" : "AutoHint", prefs.Threshold);
        }

        private static Point Dial(double fraction)
        {
            double a = (145 + 250 * fraction) * Math.PI / 180;
            return new Point(124 + 98 * Math.Cos(a), 109 + 98 * Math.Sin(a));
        }
        private void DrawBackground()
        {
            usedText = Get<Run>("Used");
            availableText = Get<Run>("Available");
            totalText = Get<Run>("Total");
            percentText = Label("Percent");
            statusText = Label("Status");
            Get<System.Windows.Shapes.Ellipse>("Marker").RenderTransform = marker;
            var track = new StreamGeometry();
            using (var ctx = track.Open())
            {
                ctx.BeginFigure(Dial(0), false, false);
                ctx.ArcTo(Dial(1), gauge.Size, 0, true, SweepDirection.Clockwise, true, false);
            }
            track.Freeze();
            Get<Shape>("Track").Data = track;
            var value = Get<Shape>("ValueArc");
            value.Data = new PathGeometry(new[] { new PathFigure(Dial(0), new[] { gauge }, false) });
            var brush = new LinearGradientBrush(Color.FromRgb(41, 183, 124), Color.FromRgb(0, 109, 92),
                new Point(28, 160), new Point(185, 30)) { MappingMode = BrushMappingMode.Absolute };
            brush.Freeze();
            value.Stroke = brush;
            // A single frozen stroke replaces 13 paths and 13 intermediate opacity masks.
            var waves = new StreamGeometry();
            using (var ctx = waves.Open())
            {
                for (int i = 0; i < 13; i++)
                {
                    ctx.BeginFigure(new Point(-10, 57 + i * 6), false, false);
                    ctx.BezierTo(new Point(56, 59 + i * 7), new Point(40, 241 + i * 3), new Point(194, 187 + i * 6), true, false);
                    ctx.BezierTo(new Point(300, 145 + i * 8), new Point(262, 80 + i * 8), new Point(389, 58 + i * 8), true, false);
                }
            }
            waves.Freeze();
            var ink = Color.FromArgb(31, 57, 155, 131);
            var clear = Color.FromArgb(0, 57, 155, 131);
            var fade = new LinearGradientBrush(new GradientStopCollection {
                new GradientStop(ink, 0), new GradientStop(clear, .37),
                new GradientStop(clear, .63), new GradientStop(ink, 1) }, 0);
            fade.Freeze();
            Get<Canvas>("Waves").Children.Add(new Shape { Data = waves, Stroke = fade, StrokeThickness = 1 });
        }
        private static void UpdateSize(Run text, long bytes, ref long last)
        {
            long tenths = (long)Math.Round(bytes / 1073741824d * 10, MidpointRounding.AwayFromZero);
            if (last == tenths) return;
            text.Text = Snapshot.Size(bytes);
            last = tenths;
        }
        internal void Draw(Snapshot sample)
        {
            current = sample;
            int percent = (int)Math.Round(sample.Percent);
            if (percent != lastPercent)
            {
                percentText.Text = percent.ToString();
                lastPercent = percent;
            }
            // 0.01 percentage point moves the arc by less than 0.05 DIP.
            int arc = Math.Max(0, Math.Min(10000, (int)Math.Round(sample.Percent * 100)));
            if (lastArc != arc)
            {
                var p = Dial(arc / 10000d);
                gauge.IsLargeArc = arc > 7200;
                gauge.Point = p;
                marker.X = p.X - 6;
                marker.Y = p.Y - 6;
                lastArc = arc;
            }
            UpdateSize(totalText, sample.Total, ref lastTotal);
            UpdateSize(usedText, sample.Used, ref lastUsed);
            UpdateSize(availableText, sample.Available, ref lastAvailable);
            var state = statusText;
            string newState = ui[percent >= 90 ? "Low" : percent >= 75 ? "High" : "Normal"];
            if (newState != state.Text)
            {
                state.Text = newState;
                state.Foreground = Paint(percent >= 90 ? "#9D2827" : percent >= 75 ? "#7E5300" : "#075D48");
                Get<Border>("StatusChip").Background = Paint(percent >= 90 ? "#FFDAD6" : percent >= 75 ? "#FFE8B4" : "#B7EBD2");
            }
        }
        private void Tick()
        {
            if (running) return;
            try
            {
                smart.Observe();
                current = Memory.Sample();
                if (!InTray && Window.WindowState != WindowState.Minimized) Draw(current);
                if (!editing && !Btn("Go").IsEnabled) Btn("Go").IsEnabled = true;
            }
            catch (Win32Exception) { Label("Status").Text = ui["Unavailable"]; Btn("Go").IsEnabled = false; return; }
            CheckPressure(Now, current.Percent);
        }
        internal void CheckPressure(long now, double usage)
        {
            if (!pressure.Ready(now, usage, prefs.Threshold, prefs.Auto && !editing && !running && !exiting)) return;
            pressure.Reset(now);
            ClearReview();
            if (prefs.SilentAuto)
            {
                Run(true, ActionSet.None, true);
                return;
            }
            if (Background)
            {
                pendingReview = notifications.Show(ui, ui[prefs.Smart.IncludesApps ? "AskSmart" : "AskSmartSelf"],
                    ui.Format("AskDetails", prefs.Threshold), true, Reply);
                if (pendingReview) return;
            }
            Configure(true, true);
            if (InTray) tray.Notify(ui.Format("TrayAlert", prefs.Threshold));
            else if (Window.IsVisible && !Window.IsActive)
            {
                var flash = new FlashInfo { Size = Marshal.SizeOf(typeof(FlashInfo)),
                    Handle = new WindowInteropHelper(Window).Handle, Flags = 2, Count = 3 };
                FlashWindowEx(ref flash);
            }
        }
        private void ClearReview()
        {
            if (!pendingReview) return;
            pendingReview = false;
            notifications.Clear();
        }
        private void ReviewPending()
        {
            if (!pendingReview || exiting || editing || running) return;
            ClearReview();
            if (prefs.Auto) Configure(true, true);
        }
        private void Reply(string action)
        {
            if (!pendingReview || exiting || editing || running || !prefs.Auto) return;
            if (action == "open") { Restore(); return; }
            ClearReview();
            if (action == "yes") Run(true, ActionSet.None, true);
        }
        private void Show(string title, string label, Action callback)
        {
            ClearReview();
            Cues.ChangePage();
            previousFocus = Keyboard.FocusedElement;
            editing = true;
            confirm = callback;
            Get<Grid>("Home").IsEnabled = false;
            Get<Grid>("TitleBar").IsEnabled = false;
            var overlay = Get<Grid>("Overlay");
            overlay.Visibility = Visibility.Visible;
            overlay.IsHitTestVisible = true;
            Label("DialogTitle").Text = title;
            Btn("Confirm").Content = label;
            Btn("NotNow").Visibility = Btn("Cancel").Visibility = Visibility.Collapsed;
            Btn("Confirm").IsEnabled = true;
            Body.Children.Clear();
            Get<ScrollViewer>("Scroller").ScrollToTop();
            if (Window.IsActive) Btn("Dismiss").Focus();
            var card = Get<Border>("DialogCard");
            // Composite the card as one surface during motion. Restore vector text
            // for editing and release the surface as soon as the transition ends.
            if (Window.IsVisible && SystemParameters.ClientAreaAnimation) card.CacheMode = new BitmapCache();
            Animate(Get<Border>("Scrim"), UIElement.OpacityProperty, 1, 180, EasingMode.EaseOut);
            Animate(card, UIElement.OpacityProperty, 1, 160, EasingMode.EaseOut);
            Animate(card.RenderTransform, TranslateTransform.YProperty, 0, 220, EasingMode.EaseOut,
                () => card.CacheMode = null);
        }
        private void Hide(Action after = null)
        {
            if (!editing || leaving) return;
            Cues.ChangePage();
            leaving = true;
            confirm = null;
            var overlay = Get<Grid>("Overlay");
            overlay.IsHitTestVisible = false;
            var card = Get<Border>("DialogCard");
            if (Window.IsVisible && SystemParameters.ClientAreaAnimation && card.CacheMode == null)
                card.CacheMode = new BitmapCache();
            Animate(Get<Border>("Scrim"), UIElement.OpacityProperty, 0, 150, EasingMode.EaseInOut);
            Animate(card.RenderTransform, TranslateTransform.YProperty, 16, 150, EasingMode.EaseIn);
            Animate(card, UIElement.OpacityProperty, 0, 150, EasingMode.EaseInOut, () => {
                overlay.Visibility = Visibility.Collapsed;
                card.CacheMode = null;
                Body.Children.Clear();
                Get<Grid>("Home").IsEnabled = true;
                Get<Grid>("TitleBar").IsEnabled = true;
                leaving = editing = false;
                if (Window.IsActive && previousFocus != null) Keyboard.Focus(previousFocus);
                previousFocus = null;
                if (after != null) after();
            });
        }
        private TextBlock Note(string text, bool bold = false)
        {
            var note = new TextBlock { Text = text, FontSize = bold ? 16 : 14, LineHeight = bold ? 24 : 20,
                TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Window.Resources[bold ? "OnSurface" : "OnSurfaceVariant"],
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 4, 0, 4) };
            Body.Children.Add(note);
            return note;
        }
        private CheckBox Toggle(string text, bool value)
        {
            var box = new CheckBox { Content = text, IsChecked = value };
            SetupSwitch(box);
            Body.Children.Add(box);
            return box;
        }
        // A single transform moves the two clipped fills, end marker mask and handle.
        // RangeBase still supplies keyboard navigation, value events and accessibility.
        internal sealed class ThresholdSlider : Slider
        {
            private readonly Dashboard owner;
            private readonly TranslateTransform motion = new TranslateTransform();
            private double span, origin, offset;
            private bool dragging;
            private Grid handle;

            internal ThresholdSlider(Dashboard page)
            {
                owner = page;
                Style = (Style)page.Window.Resources[typeof(Slider)];
                ValueChanged += (s, e) => { if (!dragging && span > 0) Settle(true); };
                PreviewMouseLeftButtonDown += (s, e) => {
                    if (span <= 0 || !CaptureMouse()) return;
                    Focus();
                    Press(e.GetPosition(this).X);
                    e.Handled = true;
                };
                PreviewMouseMove += (s, e) => {
                    if (!IsMouseCaptured) return;
                    Drag(e.GetPosition(this).X);
                    e.Handled = true;
                };
                PreviewMouseLeftButtonUp += (s, e) => {
                    if (!IsMouseCaptured) return;
                    Drag(e.GetPosition(this).X);
                    ReleaseMouseCapture();
                    e.Handled = true;
                };
                LostMouseCapture += (s, e) => EndDrag();
            }

            public override void OnApplyTemplate()
            {
                base.OnApplyTemplate();
                var rail = (Grid)GetTemplateChild("Rail");
                handle = (Grid)GetTemplateChild("Handle");
                var sweep = (Canvas)GetTemplateChild("Sweep");
                var before = (Border)GetTemplateChild("Before");
                var after = (Border)GetTemplateChild("After");
                var mark = (Grid)GetTemplateChild("StopMark");
                handle.RenderTransform = sweep.RenderTransform = motion;
                rail.SizeChanged += (s, e) => {
                    double width = e.NewSize.Width;
                    span = Math.Max(0, width - handle.Width);
                    before.Width = after.Width = width;
                    Canvas.SetLeft(before, -width);
                    var mask = new RectangleGeometry(new Rect(e.NewSize), 8, 8);
                    mask.Freeze();
                    rail.Clip = mask;
                    mark.Clip = new RectangleGeometry(new Rect(handle.Width, 0, width, e.NewSize.Height)) { Transform = motion };
                    Settle(false);
                };
            }

            private void Settle(bool animate)
            {
                double x = span * (Value - Minimum) / (Maximum - Minimum);
                int ms = animate ? TravelTime(Math.Abs(x - motion.X), span, 195) : 0;
                owner.Animate(motion, TranslateTransform.XProperty, x, ms, EasingMode.EaseInOut);
            }

            internal void Press(double pointer)
            {
                origin = pointer;
                double relative = origin - motion.X;
                dragging = relative >= 0 && relative <= handle.Width;
                offset = dragging ? relative : handle.Width / 2;
                MoveTo(pointer);
            }

            internal void Drag(double pointer)
            {
                if (!dragging && Math.Abs(pointer - origin) < 2) return;
                dragging = true;
                MoveTo(pointer);
            }

            private void MoveTo(double pointer)
            {
                if (span <= 0) return;
                double x = Math.Max(0, Math.Min(span, pointer - offset));
                // Remove the previous clock once, then write just the displayed position.
                if (dragging)
                {
                    if (motion.HasAnimatedProperties) motion.BeginAnimation(TranslateTransform.XProperty, null);
                    motion.X = x;
                }
                double ticks = (Maximum - Minimum) / TickFrequency;
                Value = Minimum + TickFrequency * Math.Round(x / span * ticks, MidpointRounding.AwayFromZero);
            }

            internal void EndDrag()
            {
                if (!dragging) return;
                dragging = false;
                Settle(true);
            }
        }

        private void Settings()
        {
            Show(ui["SettingsTitle"], ui["Save"], null);
            Note(ui["Language"], true);
            var choices = new UniformGrid { Columns = 3 };
            foreach (var name in new[] { ui["SystemLanguage"], "简体中文", "English" })
                choices.Children.Add(new RadioButton { Content = name });
            var picker = new ContentControl { Content = choices, Margin = new Thickness(0, 0, 0, 8) };
            string language = prefs.Language;
            SetupSegments(picker, Array.IndexOf(UiText.Choices, language), index => language = UiText.Choices[index]);
            Body.Children.Add(picker);
            var closeToTray = Toggle(ui["CloseToTray"], prefs.CloseToTray);
            closeToTray.ToolTip = ui["TrayHelp"];
            AutomationProperties.SetHelpText(closeToTray, ui["TrayHelp"]);
            var silent = Toggle(ui["SilentAuto"], prefs.Auto && prefs.SilentAuto);
            silent.IsEnabled = prefs.Auto;
            silent.ToolTip = ui[prefs.Auto ? "SilentHelp" : "SilentDisabled"];
            ToolTipService.SetShowOnDisabled(silent, true);
            AutomationProperties.SetHelpText(silent, (string)silent.ToolTip);
            var title = Note(ui.Format("ThresholdValue", prefs.Threshold), true);
            var slider = new ThresholdSlider(this) { Minimum = 60, Maximum = 95, TickFrequency = 5, IsSnapToTickEnabled = true,
                SmallChange = 5, LargeChange = 5, Value = prefs.Threshold, Margin = new Thickness(0, 0, 0, 4) };
            AutomationProperties.SetName(slider, ui["Threshold"]);
            Body.Children.Add(slider);
            slider.ToolTip = ui.Format("ThresholdHelp", prefs.Threshold - 5);
            slider.ValueChanged += (s, e) => {
                title.Text = ui.Format("ThresholdValue", slider.Value);
                slider.ToolTip = ui.Format("ThresholdHelp", slider.Value - 5);
            };
            Note(ui["Exclusions"], true);
            var list = new TextBox { Text = prefs.Excluded, MaxLength = 500 };
            AutomationProperties.SetName(list, ui["Exclusions"]);
            Body.Children.Add(list);
            Note(ui["ExclusionsHelp"]);
            Note(ui.Format("Committed", Snapshot.Size(current.Commit), Snapshot.Size(current.Limit)), true).ToolTip = ui["Compression"];
            confirm = () => {
                prefs.Excluded = list.Text.Trim();
                prefs.CloseToTray = closeToTray.IsChecked == true;
                prefs.SilentAuto = prefs.Auto && silent.IsChecked == true;
                prefs.Threshold = (int)slider.Value;
                if (prefs.Language != language)
                {
                    prefs.Language = language;
                    ui = new UiText(language);
                    ui.Apply(Window);
                    if (Btn("Go").IsEnabled) Draw(current);
                    else Label("Status").Text = ui["Unavailable"];
                }
                Refresh();
                Save();
            };
        }
        private void Configure(bool execute, bool automatic = false)
        {
            int mode = automatic ? 0 : prefs.Mode;
            Show(ui.Format("ModeTitle", ui["Mode" + mode]), ui[execute ? "OptimizeLabel" : "Save"], null);
            Btn("Cancel").Visibility = Visibility.Visible;
            if (mode == 0)
            {
                var options = prefs.Smart;
                int level = options.Level;
                Note(ui["Strength"], true);
                var group = new UniformGrid { Columns = 3 };
                for (int i = 0; i < 3; i++)
                    group.Children.Add(new RadioButton { Content = ui["Level" + i], ToolTip = ui["LevelHelp" + i] });
                var picker = new ContentControl { Content = group, Margin = new Thickness(0, 0, 0, 6) };
                AutomationProperties.SetName(picker, ui["Strength"]);
                SetupSegments(picker, level, value => level = value);
                Body.Children.Add(picker);
                var minimized = Toggle(ui["SmartToggle"], options.Minimized);
                var idle = Toggle(ui["SmartIdle"], options.Idle);
                var children = Toggle(ui["SmartChildren"], options.Children);
                var adaptive = Toggle(ui["SmartAdaptive"], options.Adaptive);
                var protect = Toggle(ui["SmartProtect"], options.Protect);
                var feedback = Toggle(ui["SmartFeedback"], options.Feedback);
                children.ToolTip = ui["ChildHelp"];
                protect.ToolTip = ui["ProtectHelp"];
                feedback.ToolTip = ui["FeedbackHelp"];
                adaptive.ToolTip = ui["AdaptiveHelp"];
                var note = Note("");
                Action refresh = () => {
                    bool any = minimized.IsChecked == true || idle.IsChecked == true;
                    children.IsEnabled = adaptive.IsEnabled = protect.IsEnabled = feedback.IsEnabled = picker.IsEnabled = any;
                    picker.Opacity = any ? 1 : .5;
                    note.Text = !any ? (automatic ? ui.Format("SmartAutoSelf", prefs.Threshold) : ui["SelfHint"]) :
                        automatic ? ui.Format("SmartAuto", prefs.Threshold) :
                        ui[execute ? "SmartReview" : "SmartNote"];
                };
                foreach (var box in new[] { minimized, idle })
                {
                    box.Checked += (s, e) => refresh();
                    box.Unchecked += (s, e) => refresh();
                }
                refresh();
                confirm = () => {
                    prefs.Smart = new SmartOptions { Level = level, Minimized = minimized.IsChecked == true,
                        Idle = idle.IsChecked == true, Children = children.IsChecked == true,
                        Adaptive = adaptive.IsChecked == true, Protect = protect.IsChecked == true,
                        Feedback = feedback.IsChecked == true };
                    Refresh();
                    Save();
                    if (execute) Run(automatic, ActionSet.None);
                };
                return;
            }
            if (prefs.Mode == 1)
            {
                var low = Toggle(ui["GameToggle"], prefs.GameLow);
                Note(ui["GameNote"]);
                Note(ui["GameWarning"]);
                confirm = () => {
                    prefs.GameLow = low.IsChecked == true; Refresh(); Save();
                    if (execute) Run(false, prefs.GameLow ? ActionSet.Low : ActionSet.None);
                };
                return;
            }
            Note(ui["DeepWarning"]);
            var boxes = new CheckBox[Memory.Steps.Length];
            Action validate = () => Btn("Confirm").IsEnabled = Array.Exists(boxes, b => b.IsChecked == true);
            for (int i = 0; i < boxes.Length; i++)
            {
                int n = i;
                var box = boxes[n] = Toggle(ui["Step" + n], (prefs.Deep & Memory.Steps[n]) != 0);
                box.Click += (s, e) => {
                    if (box.IsChecked == true && (n == 2 || n == 3)) boxes[5 - n].IsChecked = false;
                    validate();
                };
            }
            confirm = () => {
                ActionSet selected = ActionSet.None;
                for (int i = 0; i < boxes.Length; i++)
                    if (boxes[i].IsChecked == true) selected |= Memory.Steps[i];
                prefs.Deep = selected; Save();
                if (execute) Run(false, selected);
            };
        }
        private void History()
        {
            Show(ui["HistoryTitle"], ui["Done"], null);
            if (prefs.Records.Count == 0)
            {
                Note(ui["HistoryEmpty"], true);
                Note(ui["HistoryNote"]);
                return;
            }
            var clear = new Button { Content = ui["ClearHistory"], Height = 38, Padding = new Thickness(14,0,14,0), HorizontalAlignment = HorizontalAlignment.Right, Foreground = Primary };
            clear.Click += (s, e) => Hide(() => {
                Show(ui["ClearTitle"], ui["Clear"], () => { prefs.Records.Clear(); Save(); });
                Note(ui["ClearNote"]);
            });
            Body.Children.Add(clear);
            foreach (var row in prefs.Records)
            {
                var lines = RunReport.History(row, ui).Split(new[] { '\n' }, 2);
                Note(lines[0], true);
                if (lines.Length > 1) Note(lines[1]);
            }
        }
        private void Request()
        {
            if (running || editing) return;
            Configure(true);
        }

        private async void Run(bool automatic, ActionSet actions, bool quiet = false)
        {
            if (running || exiting) return;
            ClearReview();
            running = true;
            Get<Grid>("Home").IsEnabled = false;
            Btn("Quit").IsEnabled = Btn("History").IsEnabled = Btn("Settings").IsEnabled = false;
            Label("GoText").Text = ui["Running"];
            int mode = automatic ? 0 : prefs.Mode;
            var elapsed = Stopwatch.StartNew();
            var report = new RunReport { Mode = automatic ? 3 : mode, Requested = (int)actions };
            try
            {
                report.Before = Memory.Sample().Available;
                await Task.Run(() => {
                    if (actions != ActionSet.None) report.Succeeded = Memory.SystemActions(actions);
                    if (mode == 0) smart.Run(prefs.Smart, prefs.Excluded, report);
                    else if (mode == 1) Memory.Local(true, prefs.Excluded, report);
                });
                await Task.Delay(650);
                Draw(Memory.Sample());
                report.After = current.Available;
            }
            catch (Win32Exception e) { report.Error = e.NativeErrorCode; }
            catch (Exception e) { report.Error = e.HResult; }
            finally
            {
                pressure.Reset(Now);
                running = false;
                Label("GoText").SetResourceReference(TextBlock.TextProperty, "OptimizeLabel");
                Get<Grid>("Home").IsEnabled = true;
                Btn("Quit").IsEnabled = Btn("History").IsEnabled = Btn("Settings").IsEnabled = true;
            }
            if (exiting) return;
            report.Time = DateTime.Now.ToString("MM-dd HH:mm:ss");
            report.Seconds = elapsed.Elapsed.TotalSeconds;
            prefs.Record(report.Serialize());
            Save();
            // Focus can change while the worker runs or waits for elevation.
            if (Background) NotifyResult(report);
            if (!quiet) ShowResult(report);
        }

        private void NotifyResult(RunReport report)
        {
            string title = report.NotificationTitle(ui);
            string message = report.Error == 1223 ? ui["CanceledHelp"] :
                report.Incomplete ? ui["CheckHistory"] : ui.Format("Change", Snapshot.Delta(report.After - report.Before));
            if (!notifications.Show(ui, title, message, false, action => { if (action == "open") Restore(); }) && InTray)
                tray.Notify(title + "\n" + message);
        }

        private void ShowResult(RunReport report)
        {
            Show(report.Title(ui), ui["Done"], null);
            if (!report.Error.HasValue)
            {
                var card = new StackPanel();
                card.Children.Add(new TextBlock { Text = Snapshot.Delta(report.After - report.Before),
                    FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = Primary, HorizontalAlignment = HorizontalAlignment.Center });
                card.Children.Add(new TextBlock { Text = ui.Format("AvailableChange", report.Amounts), FontSize = 13, Margin = new Thickness(0, 4, 0, 0),
                    Foreground = Paint("#355E54"), HorizontalAlignment = HorizontalAlignment.Center });
                Body.Children.Add(new Border { Child = card, Background = Paint("#D9F3E8"), CornerRadius = new CornerRadius(20),
                    Padding = new Thickness(12, 16, 12, 16), Margin = new Thickness(0, 0, 0, 12) });
                Note(report.Details(ui), true);
                Note(ui.Format("Duration", report.Seconds.ToString("0.0")));
            }
            else Note(report.Details(ui));
        }
    }
}
