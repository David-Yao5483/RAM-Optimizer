using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace RamOptimizer
{
    public enum Cue { None, Pointer, Keyboard }

    // The focused element still receives keyboard input after the pointer leaves.
    // Only the most recent input target owns the transient visual feedback.
    public sealed class InputCue
    {
        public static readonly DependencyProperty KindProperty = DependencyProperty.RegisterAttached(
            "Kind", typeof(Cue), typeof(InputCue), new PropertyMetadata(Cue.None));
        public static Cue GetKind(DependencyObject target) { return (Cue)target.GetValue(KindProperty); }
        public static void SetKind(DependencyObject target, Cue value) { target.SetValue(KindProperty, value); }

        private readonly Window window;
        private Control active;
        private bool keyboard;

        internal InputCue(Window window)
        {
            this.window = window;
            window.PreviewMouseMove += Pointer;
            window.PreviewMouseDown += Pointer;
            window.PreviewMouseUp += Pointer;
            window.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((s, e) => {
                var item = e.OriginalSource as RadioButton;
                if (!keyboard && item != null && item.IsMouseOver) PointAt(Mouse.GetPosition(window));
            }));
            window.MouseLeave += (s, e) => Clear();
            window.Deactivated += (s, e) => Clear();
            window.PreviewKeyDown += (s, e) => {
                switch (e.Key)
                {
                    case Key.Tab: case Key.Left: case Key.Right: case Key.Up: case Key.Down:
                    case Key.Home: case Key.End: case Key.PageUp: case Key.PageDown:
                    case Key.Space: case Key.Enter:
                        keyboard = true;
                        Update(Keyboard.FocusedElement as DependencyObject);
                        break;
                }
            };
            window.GotKeyboardFocus += (s, e) => {
                if (keyboard) Update(e.NewFocus as DependencyObject);
            };
        }

        private void Pointer(object sender, MouseEventArgs e)
        {
            // Mouse capture redirects events to the pressed control even outside its bounds.
            if (Mouse.Captured != null) PointAt(e.GetPosition(window));
            else
            {
                keyboard = false;
                Update(e.OriginalSource as DependencyObject);
            }
        }

        internal void PointAt(Point position)
        {
            keyboard = false;
            // While dragging, only the captured control can have a hover state.
            var hit = window.InputHitTest(position) as DependencyObject;
            if (Mouse.Captured != null && hit != null && !IsInside(hit, Mouse.Captured)) hit = null;
            Update(hit);
        }

        private static DependencyObject Parent(DependencyObject element)
        {
            return element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }

        private static bool IsInside(DependencyObject hit, IInputElement owner)
        {
            for (; hit != null; hit = Parent(hit)) if (hit == owner) return true;
            return false;
        }

        internal void Clear()
        {
            keyboard = false;
            Update(null);
        }

        internal void ChangePage()
        {
            // Tab navigation can follow the next focus owner. A pointer cue
            // must never be restored from the previously focused element.
            Update(null);
        }

        private void Update(DependencyObject target)
        {
            Control next = null;
            for (; target != null; target = Parent(target))
            {
                // The moving layer belongs only to the selected segment. Crossing a
                // divider must clear it even while still inside the same picker.
                var segment = target as RadioButton;
                if (!keyboard && segment != null && segment.IsChecked != true) break;
                if (target is Button || target is CheckBox || target is TextBox || target is Slider ||
                    (target is ContentControl && ((ContentControl)target).Content is UniformGrid))
                {
                    var control = (Control)target;
                    if (control.IsEnabled && control.IsVisible && control.IsHitTestVisible) next = control;
                    break;
                }
            }
            var kind = keyboard ? Cue.Keyboard : Cue.Pointer;
            if (next == active && (next == null || GetKind(next) == kind)) return;
            if (active != null) active.ClearValue(KindProperty);
            active = next;
            if (next != null) SetKind(next, kind);
        }
    }
}
