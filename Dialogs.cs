using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace UltraIDevice
{
    /// <summary>
    /// Mali pomoćni dijalozi. Potvrde idu kroz standardni MessageBox (potpuno
    /// pristupačan), a duži tekst (lista grešaka, prečice, About) ide kroz
    /// ShowText — tematizovan prozor sa read-only tekstom koji čitač ekrana može
    /// da čita red po red, i dugmetom Zatvori (Esc).
    /// </summary>
    public static class Dialogs
    {
        // Button texts like "Device _information" carry a keyboard access key ("_").
        // When the same text is reused as a window title or heading, the underscore
        // must go, otherwise it is shown and read literally ("Device _information").
        // A doubled "__" stays as a real underscore.
        private static string Clean(string text) =>
            string.IsNullOrEmpty(text) ? text
                : text.Replace("__", "\u0001").Replace("_", "").Replace("\u0001", "_");

        public static bool Confirm(Window owner, string title, string message)
        {
            var r = System.Windows.MessageBox.Show(owner, message, Clean(title),
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            return r == MessageBoxResult.Yes;
        }

        /// <summary>Pitanje sa tri izbora (Da / Ne / Otkaži). Podrazumevano je Otkaži.</summary>
        public static MessageBoxResult YesNoCancel(Window owner, string title, string message)
        {
            return System.Windows.MessageBox.Show(owner, message, Clean(title),
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        }

        public static void Info(Window owner, string title, string message)
        {
            System.Windows.MessageBox.Show(owner, message, Clean(title), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public static void Error(Window owner, string title, string message)
        {
            System.Windows.MessageBox.Show(owner, message, Clean(title), MessageBoxButton.OK, MessageBoxImage.Error);
        }

        /// <summary>
        /// Pristupačan unos jedne linije teksta. Vraća uneti tekst, ili null ako je
        /// korisnik odustao. Fokus ide na polje; Enter potvrđuje, Esc odustaje.
        /// </summary>
        public static string Prompt(Window owner, string title, string label, string initial = "")
        {
            bool sr = LanguageManager.Current == "sr";
            string result = null;

            var win = new Window
            {
                Title = Clean(title),
                Owner = owner,
                Width = 440,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                Background = ThemeBrushes.MainWindowBg,
                Foreground = ThemeBrushes.TextPrimary,
            };

            var panel = new StackPanel { Margin = new Thickness(16) };

            var lbl = new Label { Content = label, Foreground = ThemeBrushes.TextPrimary, Padding = new Thickness(0, 0, 0, 4) };
            panel.Children.Add(lbl);

            var box = new TextBox
            {
                Text = initial ?? "",
                Background = ThemeBrushes.ControlBg,
                Foreground = ThemeBrushes.TextPrimary,
                BorderBrush = ThemeBrushes.ThemeBorderBrush,
                FontSize = 14,
                Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 0, 12),
            };
            System.Windows.Automation.AutomationProperties.SetLabeledBy(box, lbl);
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            panel.Children.Add(box);

            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = sr ? "U redu" : "OK", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var cancel = new Button { Content = sr ? "Odustani" : "Cancel", Padding = new Thickness(16, 6, 16, 6), IsCancel = true };
            ok.Click += (s, e) => { result = box.Text; win.Close(); };
            cancel.Click += (s, e) => { result = null; win.Close(); };
            row.Children.Add(ok);
            row.Children.Add(cancel);
            panel.Children.Add(row);

            win.Content = panel;
            win.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            UiScaling.Register(win);
            win.ShowDialog();
            return result;
        }

        /// <summary>Tematizovan prozor sa dužim, čitljivim tekstom.</summary>
        public static void ShowText(Window owner, string title, string body)
        {
            var win = new Window
            {
                Title = Clean(title),
                Owner = owner,
                Width = 620,
                Height = 540,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = ThemeBrushes.MainWindowBg,
                Foreground = ThemeBrushes.TextPrimary,
            };

            var grid = new Grid { Margin = new Thickness(16) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new TextBlock
            {
                Text = Clean(title),
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = ThemeBrushes.TextPrimary,
                Margin = new Thickness(0, 0, 0, 10),
            };
            System.Windows.Automation.AutomationProperties.SetHeadingLevel(heading, System.Windows.Automation.AutomationHeadingLevel.Level1);
            Grid.SetRow(heading, 0);
            grid.Children.Add(heading);

            var text = new TextBox
            {
                Text = body,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = ThemeBrushes.ControlBg,
                Foreground = ThemeBrushes.TextPrimary,
                BorderBrush = ThemeBrushes.ThemeBorderBrush,
                FontSize = 13,
                Padding = new Thickness(8),
            };
            Grid.SetRow(text, 1);
            grid.Children.Add(text);

            var closeBtn = new Button
            {
                Content = LanguageManager.Current == "sr" ? "Zatvori" : "Close",
                Padding = new Thickness(16, 6, 16, 6),
                Margin = new Thickness(0, 12, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                IsCancel = true,
                IsDefault = true,
            };
            closeBtn.Click += (s, e) => win.Close();
            Grid.SetRow(closeBtn, 2);
            grid.Children.Add(closeBtn);

            win.Content = grid;
            win.KeyDown += (s, e) => { if (e.Key == Key.Escape) win.Close(); };
            UiScaling.Register(win);
            win.ShowDialog();
        }
    }
}
