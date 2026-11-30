using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UltraIDevice
{
    /// <summary>
    /// Application-wide text/UI scaling for Low Vision mode. Same mechanism as the
    /// other Ultra apps: every Window calls UiScaling.Register(this) once, right
    /// after InitializeComponent(). Register() moves the window's real content one
    /// level deeper, into a plain Grid whose LayoutTransform is a ScaleTransform.
    /// At scale 1.0 this is completely invisible.
    /// </summary>
    public static class UiScaling
    {
        private const double MinScale = 1.0;
        private const double MaxScale = 2.5;

        private static double _scale = 1.0;
        public static double CurrentScale => _scale;

        private sealed class WindowScaleState
        {
            public ScaleTransform Transform;
            public double BaseWidth;   // double.NaN => window is SizeToContent for width
            public double BaseHeight;  // double.NaN => window is SizeToContent for height
        }

        // ConditionalWeakTable so we never keep a window alive just because it's registered.
        private static readonly ConditionalWeakTable<Window, WindowScaleState> _states
            = new ConditionalWeakTable<Window, WindowScaleState>();

        // Separate weak list so SetScale can enumerate currently-open windows.
        private static readonly List<WeakReference<Window>> _openWindows
            = new List<WeakReference<Window>>();

        /// <summary>
        /// Wraps this window's content in a scaling container. Call once,
        /// immediately after InitializeComponent(). Safe to call multiple
        /// times (no-op after the first).
        /// </summary>
        public static void Register(Window window)
        {
            if (window == null) return;
            if (_states.TryGetValue(window, out _)) return;

            var originalContent = window.Content as UIElement;
            window.Content = null;

            var scaleRoot = new Grid();
            var transform = new ScaleTransform(1.0, 1.0);
            scaleRoot.LayoutTransform = transform;
            if (originalContent != null)
                scaleRoot.Children.Add(originalContent);

            // Wrapped in a ScrollViewer as a safety net: if a window gets clamped
            // to the screen's work area at high scale, the user gets a vertical
            // scrollbar instead of silently clipped content.
            // Horizontal scrolling is DISABLED on purpose: with it enabled the
            // content is measured with infinite width, so WrapPanels (the Actions
            // buttons) never wrap and run off the right edge of the window.
            var scrollHost = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = scaleRoot
            };
            window.Content = scrollHost;

            var state = new WindowScaleState
            {
                Transform = transform,
                BaseWidth = double.IsNaN(window.Width) ? double.NaN : window.Width,
                BaseHeight = double.IsNaN(window.Height) ? double.NaN : window.Height,
            };
            _states.Add(window, state);
            _openWindows.Add(new WeakReference<Window>(window));

            // Covers windows opened while a larger scale is already active.
            if (_scale != 1.0)
                ApplyScaleToWindow(window, state, _scale);

            window.Closed += (s, e) =>
            {
                _states.Remove(window);
                _openWindows.RemoveAll(wr => !wr.TryGetTarget(out var w) || w == window);
            };
        }

        /// <summary>
        /// Sets the global scale factor (1.0 = normal) and immediately
        /// re-scales every currently open, registered window. Clamped to
        /// [1.0, 2.5].
        /// </summary>
        public static void SetScale(double scale)
        {
            scale = Math.Max(MinScale, Math.Min(MaxScale, scale));
            _scale = scale;

            _openWindows.RemoveAll(wr => !wr.TryGetTarget(out _));
            foreach (var wr in _openWindows.ToList())
            {
                if (wr.TryGetTarget(out var window) && _states.TryGetValue(window, out var state))
                    ApplyScaleToWindow(window, state, _scale);
            }
        }

        private static void ApplyScaleToWindow(Window window, WindowScaleState state, double scale)
        {
            state.Transform.ScaleX = scale;
            state.Transform.ScaleY = scale;

            var wa = SystemParameters.WorkArea;

            if (!double.IsNaN(state.BaseWidth))
                window.Width = Math.Min(state.BaseWidth * scale, wa.Width - 20);

            if (!double.IsNaN(state.BaseHeight))
                window.Height = Math.Min(state.BaseHeight * scale, wa.Height - 20);

            if (window.WindowStartupLocation == WindowStartupLocation.CenterScreen
                && window.IsLoaded
                && (!double.IsNaN(state.BaseWidth) || !double.IsNaN(state.BaseHeight)))
            {
                window.Left = Math.Max(wa.Left, wa.Left + (wa.Width - window.ActualWidth) / 2);
                window.Top = Math.Max(wa.Top, wa.Top + (wa.Height - window.ActualHeight) / 2);
            }
        }
    }
}
