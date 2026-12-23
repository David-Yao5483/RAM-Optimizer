using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
[assembly: AssemblyVersion("1.1.0.0")]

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
            using (var instance = new System.Threading.Mutex(true, @"Local\RAMOptimizer.Main.1", out first))
            {
                if (!first) { MessageBox.Show("内存助手已在运行，请从任务栏打开。", "内存助手"); return 0; }
                var app = new Application();
                var prefs = new Preferences(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RAMOptimizer"));
                var main = new Dashboard(prefs);
                main.Start();
                return app.Run(main.Window);
            }
        }
    }

    internal sealed class Dashboard
    {
        internal readonly Window Window;
        private readonly Preferences prefs;
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer saveDelay = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly Pressure pressure = new Pressure();
        private readonly string[] modes = { "智能", "游戏", "深度" };
        private readonly string[] icons = {
            "M10 1 L11.5 7.5 L18 10 L11.5 12.5 L10 19 L7.5 12.5 L1 10 L7.5 7.5 Z",
            "M6 5 H14 Q17 5 18 10 L19 15 Q19 18 16 16 L13 13 H7 L4 16 Q1 18 1 15 L2 10 Q3 5 6 5 Z M5 9.5 H9 M7 7.5 V11.5 M13 10.5 H13.3 M15 8.5 H15.3",
            "M1 6 L10 1 L19 6 L10 11 Z M1 10 L10 15 L19 10 M1 14 L10 19 L19 14" };
        private Snapshot current;
        private bool running, editing, leaving;
        private IInputElement previousFocus;
        private Action confirm;
        private readonly Brush primary = Paint("#006B57");
        private readonly Brush inactive = Paint("#304C46");
        private readonly Geometry check = Geometry.Parse("M3 10 L8 15 L17 5");
        private readonly Shape[] symbols = new Shape[3];
        private readonly Geometry[] glyphs = new Geometry[3];
        private readonly TextBlock[] captions = new TextBlock[3];
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int length);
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
        internal Dashboard(Preferences options)
        {
            prefs = options;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                Window = (Window)XamlReader.Load(stream);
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
            Btn("Quit").Click += (s, e) => Window.Close();
            Window.Closing += (s, e) => { e.Cancel = running; };
            saveDelay.Tick += (s, e) => {
                saveDelay.Stop();
                if (!prefs.Save() && !editing && !running)
                {
                    Show("未能保存", "知道了", null);
                    Note("无法写入本地设置，本次更改仅在当前会话生效。");
                }
            };
            Window.Closed += (s, e) => {
                timer.Stop();
                if (saveDelay.IsEnabled) { saveDelay.Stop(); prefs.Save(); }
            };
            Btn("Go").Click += (s, e) => Request();
            Btn("Options").Click += (s, e) => Configure(false);
            Btn("History").Click += (s, e) => History();
            Btn("Settings").Click += (s, e) => Settings();
            Btn("Dismiss").Click += (s, e) => Hide();
            Btn("Confirm").Click += (s, e) => Hide(confirm);
            Window.PreviewKeyDown += (s, e) => {
                if (editing && e.Key == Key.Escape) { Hide(); e.Handled = true; }
            };
            var toggle = Get<CheckBox>("Auto");
            toggle.IsChecked = prefs.Auto;
            toggle.Click += (s, e) => { prefs.Auto = toggle.IsChecked == true; Save(); };
            var group = Get<System.Windows.Controls.Primitives.UniformGrid>("Modes");
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                var button = new Button { FontSize = 14, Template = (ControlTemplate)Window.Resources["ModeButton"],
                    FocusVisualStyle = (Style)Window.Resources["PillFocus"] };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                var icon = new Canvas { Width = 20, Height = 20, Margin = new Thickness(0, 0, 7, 0) };
                glyphs[i] = Geometry.Parse(icons[i]);
                symbols[i] = new Shape { StrokeLineJoin = PenLineJoin.Round, StrokeThickness = 1.8,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                icon.Children.Add(symbols[i]);
                row.Children.Add(icon);
                captions[i] = new TextBlock { Text = modes[i], VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(captions[i]);
                button.Content = row;
                AutomationProperties.SetName(button, modes[i] + "模式");
                button.Click += (s, e) => {
                    if (prefs.Mode == index) return;
                    prefs.Mode = index;
                    Refresh();
                    Save();
                };
                group.Children.Add(button);
            }
            DrawBackground();
            Refresh();
            timer.Tick += (s, e) => Tick();
        }
        internal void Start() { Tick(); timer.Start(); }

        private void Save()
        {
            // Coalesce rapid clicks and keep file writes outside the transition.
            saveDelay.Stop();
            saveDelay.Start();
        }

        private void Animate(DependencyObject target, DependencyProperty property, double value,
            int milliseconds, EasingMode easing, Action finished = null)
        {
            // Capture the displayed position, including any interrupted transition.
            double from = (double)target.GetValue(property);
            var animatable = (IAnimatable)target;
            target.SetValue(property, value);
            if (!Window.IsVisible || !SystemParameters.ClientAreaAnimation || Math.Abs(from - value) < .001)
            {
                animatable.BeginAnimation(property, null);
                if (finished != null) finished();
                return;
            }
            var motion = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(milliseconds)) {
                FillBehavior = FillBehavior.Stop, EasingFunction = new SineEase { EasingMode = easing }
            };
            if (finished != null) motion.Completed += (s, e) => finished();
            animatable.BeginAnimation(property, motion, HandoffBehavior.SnapshotAndReplace);
        }
        private void Refresh()
        {
            var group = Get<System.Windows.Controls.Primitives.UniformGrid>("Modes");
            var selection = Get<Border>("ModeSelection");
            double destination = prefs.Mode * selection.Width;
            if ((double)selection.RenderTransform.GetAnimationBaseValue(TranslateTransform.XProperty) != destination)
                Animate(selection.RenderTransform, TranslateTransform.XProperty, destination, 260, EasingMode.EaseInOut);
            for (int i = 0; i < 3; i++)
            {
                bool active = prefs.Mode == i;
                var button = (Button)group.Children[i];
                symbols[i].Data = active ? check : glyphs[i];
                symbols[i].Stroke = button.Foreground = active ? primary : inactive;
                captions[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                AutomationProperties.SetItemStatus(button, active ? "已选择" : "未选择");
            }
            Label("Hint").Text = prefs.Mode == 0 ? (prefs.Background ? "整理本程序和已最小化的应用，保留前台工作集。" : "仅回收内存助手自身的闲置内存。") :
                prefs.Mode == 1 ? (prefs.GameLow ? "保护游戏进程，整理最小化应用和低优先级待机页。" : "整理已最小化的应用，跳过前台和受保护进程。") :
                "按配置整理系统内存，需要管理员权限，可能短暂卡顿。";
            Label("AutoHint").Text = "使用率持续 15 秒达到 " + prefs.Threshold + "% 时智能优化";
        }

        private static Point Dial(double fraction)
        {
            double a = (145 + 250 * fraction) * Math.PI / 180;
            return new Point(124 + 98 * Math.Cos(a), 109 + 98 * Math.Sin(a));
        }
        private static Geometry Arc(double fraction)
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(Dial(0), false, false);
                ctx.ArcTo(Dial(fraction), new Size(98, 98), 0, fraction > .72, SweepDirection.Clockwise, true, false);
            }
            geo.Freeze();
            return geo;
        }
        private void DrawBackground()
        {
            Get<Shape>("Track").Data = Arc(1);
            Get<Shape>("ValueArc").Stroke = new LinearGradientBrush(Color.FromRgb(41, 183, 124), Color.FromRgb(0, 109, 92),
                new Point(28, 160), new Point(185, 30)) { MappingMode = BrushMappingMode.Absolute };
            var art = Get<Canvas>("Waves");
            var ink = Paint("#399B83");
            for (int i = 0; i < 13; i++)
            {
                var curve = new PathFigure { StartPoint = new Point(-10, 57 + i * 6) };
                curve.Segments.Add(new BezierSegment(new Point(56, 59 + i * 7), new Point(40, 241 + i * 3),
                    new Point(194, 187 + i * 6), true));
                curve.Segments.Add(new BezierSegment(new Point(300, 145 + i * 8), new Point(262, 80 + i * 8),
                    new Point(389, 58 + i * 8), true));
                art.Children.Add(new Shape { Data = new PathGeometry(new[] { curve }), Stroke = ink, StrokeThickness = 1, Opacity = .12,
                    OpacityMask = new LinearGradientBrush(new GradientStopCollection {
                        new GradientStop(Colors.Black,0), new GradientStop(Colors.Transparent,.37),
                        new GradientStop(Colors.Transparent,.63), new GradientStop(Colors.Black,1) },0) });
            }
        }
        internal void Draw(Snapshot sample)
        {
            current = sample;
            int percent = (int)Math.Round(sample.Percent);
            double fraction = Math.Min(1, Math.Max(0, sample.Percent / 100));
            Label("Percent").Text = percent.ToString();
            Get<Shape>("ValueArc").Data = Arc(fraction);
            Point p = Dial(fraction);
            var dot = Get<System.Windows.Shapes.Ellipse>("Marker");
            Canvas.SetLeft(dot, p.X - 6);
            Canvas.SetTop(dot, p.Y - 6);
            Get<Run>("Total").Text = Snapshot.Size(sample.Total);
            Get<Run>("Used").Text = Snapshot.Size(sample.Used);
            Get<Run>("Available").Text = Snapshot.Size(sample.Available);
            var state = Label("Status");
            string newState = percent >= 90 ? "内存紧张" : percent >= 75 ? "占用较高" : "状态良好";
            if (newState != state.Text)
            {
                state.Text = newState;
                state.Foreground = Paint(percent >= 90 ? "#9D2827" : percent >= 75 ? "#7E5300" : "#075D48");
                Get<System.Windows.Shapes.Ellipse>("Dot").Fill = state.Foreground;
                Get<Border>("StatusChip").Background = Paint(percent >= 90 ? "#FFDAD6" : percent >= 75 ? "#FFE8B4" : "#B7EBD2");
            }
        }
        private void Tick()
        {
            if (running) return;
            try { Draw(Memory.Sample()); Btn("Go").IsEnabled = true; }
            catch (Win32Exception) { Label("Status").Text = "读取失败"; Btn("Go").IsEnabled = false; return; }
            if (pressure.Ready(Now, current.Percent, prefs.Threshold, prefs.Auto && !editing))
                Run(true, ActionSet.None);
        }
        private void Show(string title, string label, Action callback)
        {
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
            Btn("Confirm").IsEnabled = true;
            Body.Children.Clear();
            Get<ScrollViewer>("Scroller").ScrollToTop();
            Btn("Dismiss").Focus();
            var card = Get<Border>("DialogCard");
            Animate(Get<Border>("Scrim"), UIElement.OpacityProperty, 1, 180, EasingMode.EaseOut);
            Animate(card, UIElement.OpacityProperty, 1, 160, EasingMode.EaseOut);
            Animate(card.RenderTransform, TranslateTransform.YProperty, 0, 220, EasingMode.EaseOut);
        }
        private void Hide(Action after = null)
        {
            if (!editing || leaving) return;
            leaving = true;
            confirm = null;
            var overlay = Get<Grid>("Overlay");
            overlay.IsHitTestVisible = false;
            var card = Get<Border>("DialogCard");
            Animate(Get<Border>("Scrim"), UIElement.OpacityProperty, 0, 150, EasingMode.EaseInOut);
            Animate(card.RenderTransform, TranslateTransform.YProperty, 16, 150, EasingMode.EaseIn);
            Animate(card, UIElement.OpacityProperty, 0, 150, EasingMode.EaseInOut, () => {
                overlay.Visibility = Visibility.Collapsed;
                Body.Children.Clear();
                Get<Grid>("Home").IsEnabled = true;
                Get<Grid>("TitleBar").IsEnabled = true;
                leaving = editing = false;
                if (previousFocus != null) Keyboard.Focus(previousFocus);
                previousFocus = null;
                if (after != null) after();
            });
        }
        private TextBlock Note(string text, bool bold = false)
        {
            var note = new TextBlock { Text = text, FontSize = bold ? 15 : 13, LineHeight = bold ? 23 : 21,
                TextWrapping = TextWrapping.Wrap, Foreground = Paint(bold ? "#173D34" : "#48605A"),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, 3, 4, 6) };
            Body.Children.Add(note);
            return note;
        }
        private CheckBox Toggle(string text, bool value)
        {
            var box = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 0, 4, 0) };
            Body.Children.Add(box);
            return box;
        }
        private void Settings()
        {
            Show("设置", "保存设置", null);
            var title = Note("自动优化阈值  ·  " + prefs.Threshold + "%", true);
            var slider = new Slider { Minimum = 60, Maximum = 95, TickFrequency = 5, IsSnapToTickEnabled = true,
                SmallChange = 5, LargeChange = 5, Value = prefs.Threshold, Margin = new Thickness(2, 7, 6, 9) };
            AutomationProperties.SetName(slider, "自动优化阈值");
            slider.ValueChanged += (s, e) => title.Text = "自动优化阈值  ·  " + slider.Value + "%";
            Body.Children.Add(slider);
            Note("仅在本程序运行时启用。连续 15 秒达到阈值后执行智能模式，至少间隔 5 分钟。使用率需先降低至阈值以下 5 个百分点才会再次触发。");
            Note("保护进程", true);
            var list = new TextBox { Text = prefs.Excluded, FontSize = 14, MaxLength = 500, Padding = new Thickness(10, 9, 10, 9),
                Background = Brushes.White, BorderBrush = Paint("#819F95"), MaxWidth = 328 };
            AutomationProperties.SetName(list, "保护进程，逗号分隔");
            Body.Children.Add(list);
            Note("输入进程名，用逗号分隔，如 chrome.exe, Code.exe。智能和游戏模式始终跳过前台、Java 和关键进程。全局操作不适用此名单。");
            Note("系统提交量  " + Snapshot.Size(current.Commit) + " / " + Snapshot.Size(current.Limit) + " GB", true);
            Note("内存压缩由 Windows 管理。不会更改页面文件、JVM 参数或结束进程。");
            confirm = () => { prefs.Excluded = list.Text.Trim(); prefs.Threshold = (int)slider.Value; Refresh(); Save(); };
        }
        private void Configure(bool execute)
        {
            Show(modes[prefs.Mode] + "模式", execute ? "确认并优化" : "保存配置", null);
            if (prefs.Mode == 0)
            {
                var bg = Toggle("整理已最小化的应用", prefs.Background);
                Note("仅处理当前会话中属于你、所有可见窗口均最小化的应用。受保护进程会跳过。关闭此项后只整理本程序。");
                Note("此配置也用于自动优化，不会请求管理员权限。");
                confirm = () => { prefs.Background = bg.IsChecked == true; Refresh(); Save(); };
                return;
            }
            if (prefs.Mode == 1)
            {
                var low = Toggle("清理低优先级待机页", prefs.GameLow);
                Note("游戏模式会整理已最小化的应用。请把需要保护的其他游戏进程加入设置中的保护名单。");
                Note("清理低优先级待机页需要管理员权限，影响全系统缓存，可能增加后续读盘。适合在进入游戏前按需使用。");
                confirm = () => {
                    prefs.GameLow = low.IsChecked == true; Refresh(); Save();
                    if (execute) Run(false, prefs.GameLow ? ActionSet.Low : ActionSet.None);
                };
                return;
            }
            Note("将请求管理员权限。全局操作也会影响前台和受保护进程，可能增加磁盘读写或造成短暂卡顿。");
            var boxes = new CheckBox[Memory.Steps.Length];
            Action validate = () => Btn("Confirm").IsEnabled = Array.Exists(boxes, b => b.IsChecked == true);
            for (int i = 0; i < boxes.Length; i++)
            {
                int n = i;
                var box = boxes[n] = Toggle(Memory.Names[n], (prefs.Deep & Memory.Steps[n]) != 0);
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
            Show("优化记录", "完成", null);
            if (prefs.Records.Count == 0)
            {
                Note("还没有优化记录", true);
                Note("手动和自动优化后，这里会保留最近 30 次的时间、操作与可用内存变化。");
                return;
            }
            var clear = new Button { Content = "清空记录", Height = 38, Width = 100, HorizontalAlignment = HorizontalAlignment.Right, Foreground = primary };
            clear.Click += (s, e) => Hide(() => {
                Show("清空优化记录？", "确认清空", () => { prefs.Records.Clear(); Save(); });
                Note("将删除保存在本机的所有优化记录，此操作无法撤销。");
            });
            Body.Children.Add(clear);
            foreach (var row in prefs.Records)
            {
                var lines = row.Split(new[] { '\n' }, 2);
                Note(lines[0], true);
                if (lines.Length > 1) Note(lines[1]);
            }
        }
        private void Request()
        {
            if (running || editing) return;
            if (prefs.Mode == 2 || (prefs.Mode == 1 && prefs.GameLow)) Configure(true);
            else Run(false, ActionSet.None);
        }

        private async void Run(bool automatic, ActionSet actions)
        {
            if (running) return;
            running = true;
            Get<Grid>("Home").IsEnabled = false;
            Btn("Quit").IsEnabled = Btn("History").IsEnabled = Btn("Settings").IsEnabled = false;
            Label("GoText").Text = "正在优化…";
            int mode = automatic ? 0 : prefs.Mode;
            var elapsed = Stopwatch.StartNew();
            string title = automatic ? "自动优化" : modes[mode] + "优化";
            string result, delta = null, amounts = null, details = null;
            try
            {
                Snapshot before = Memory.Sample();
                details = await Task.Run(() => {
                    string system = actions != ActionSet.None ? Memory.SystemActions(actions) : "";
                    string local = mode != 2 ? Memory.Local(mode == 1 || prefs.Background, prefs.Excluded) : "";
                    return local + (local.Length > 0 && system.Length > 0 ? "\n" : "") + system;
                });
                await Task.Delay(650);
                Draw(Memory.Sample());
                delta = Snapshot.Delta(current.Available - before.Available);
                amounts = (before.Available / 1048576.0).ToString("N0") + " MB  →  " +
                    (current.Available / 1048576.0).ToString("N0") + " MB";
                result = "可用内存变化  " + delta + "\n" + amounts + "\n" + details;
                title += "结果";
            }
            catch (Win32Exception e)
            {
                title += e.NativeErrorCode == 1223 ? "已取消" : "异常";
                result = e.NativeErrorCode == 1223 ? "管理员授权已取消，未执行本次整理。" : e.Message;
            }
            catch (Exception e) { title += "异常"; result = e.Message; }
            finally
            {
                pressure.Reset(Now);
                running = false;
                Label("GoText").Text = "立即优化";
                Get<Grid>("Home").IsEnabled = true;
                Btn("Quit").IsEnabled = Btn("History").IsEnabled = Btn("Settings").IsEnabled = true;
            }
            prefs.Record(DateTime.Now.ToString("MM-dd HH:mm:ss") + "  ·  " + title + "\n" + result);
            Save();
            if (!automatic)
            {
                Show(title, "完成", null);
                if (delta != null)
                {
                    var card = new StackPanel();
                    card.Children.Add(new TextBlock { Text = delta,
                        FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = primary, HorizontalAlignment = HorizontalAlignment.Center });
                    card.Children.Add(new TextBlock { Text = "可用内存   " + amounts, FontSize = 13, Margin = new Thickness(0, 4, 0, 0),
                        Foreground = Paint("#355E54"), HorizontalAlignment = HorizontalAlignment.Center });
                    Body.Children.Add(new Border { Child = card, Background = Paint("#D9F3E8"), CornerRadius = new CornerRadius(20),
                        Padding = new Thickness(12, 16, 12, 16), Margin = new Thickness(0, 0, 0, 12) });
                    Note(details, true);
                    Note("用时 " + elapsed.Elapsed.TotalSeconds.ToString("0.0") + " 秒。可用内存也会随其他应用的活动变化。");
                }
                else Note(result);
            }
        }
    }
}
