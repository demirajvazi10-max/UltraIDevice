using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace UltraIDevice
{
    /// <summary>
    /// Prozor posle uspešnog ažuriranja / restore-a — kao poruka u iTunes-u:
    /// „Instalacija je uspešno završena“ i odbrojavanje dok se iPhone ponovo ne
    /// pokrene. MainWindow u pozadini proverava da li se uređaj vratio i javlja
    /// to prozoru (DeviceBack), pa odbrojavanje staje čim je telefon spreman.
    ///
    /// Odbrojavanje se VIDI svake sekunde, a čitač ekrana ga izgovara samo na
    /// 90, 60, 30 i 10 sekundi — da ne priča bez prestanka.
    /// </summary>
    public sealed class RestoreDoneWindow : Window
    {
        private readonly bool _sr = LanguageManager.Current == "sr";
        private readonly TextBlock _heading;
        private readonly TextBlock _message;
        private readonly TextBlock _countdown;   // live region
        private readonly Button _close;
        private readonly DispatcherTimer _timer;
        private int _secondsLeft;
        private bool _finished;

        public RestoreDoneWindow(Window owner, bool wasRestore, int seconds)
        {
            Owner = owner;
            _secondsLeft = seconds;
            Title = _sr ? "Instalacija završena" : "Installation finished";
            Width = 520;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = ThemeBrushes.MainWindowBg;
            Foreground = ThemeBrushes.TextPrimary;

            var panel = new StackPanel { Margin = new Thickness(18) };

            _heading = new TextBlock
            {
                Text = wasRestore
                    ? (_sr ? "Restore je uspešno završen" : "The restore finished successfully")
                    : (_sr ? "Ažuriranje je uspešno završeno" : "The update finished successfully"),
                FontSize = 18, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 0, 0, 10),
            };
            System.Windows.Automation.AutomationProperties.SetHeadingLevel(_heading, System.Windows.Automation.AutomationHeadingLevel.Level1);
            panel.Children.Add(_heading);

            _message = new TextBlock
            {
                Text = wasRestore
                    ? (_sr ? "iPhone se sada ponovo pokreće i posle toga prikazuje ekran za podešavanje (Hello). Ne isključuj kabl dok se ne javi."
                           : "The iPhone is restarting now and will then show the setup (Hello) screen. Keep the cable connected until it is back.")
                    : (_sr ? "iPhone se sada ponovo pokreće sa novim iOS-om. Podaci su sačuvani. Ne isključuj kabl dok se ne javi."
                           : "The iPhone is restarting with the new iOS. Your data is kept. Keep the cable connected until it is back."),
                TextWrapping = TextWrapping.Wrap, FontSize = 14,
                Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 0, 0, 10),
            };
            panel.Children.Add(_message);

            _countdown = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 16, FontWeight = FontWeights.SemiBold,
                Foreground = ThemeBrushes.AccentBrush, Margin = new Thickness(0, 0, 0, 14),
            };
            System.Windows.Automation.AutomationProperties.SetLiveSetting(_countdown, System.Windows.Automation.AutomationLiveSetting.Polite);
            panel.Children.Add(_countdown);

            _close = new Button
            {
                Content = _sr ? "Zatvori" : "Close",
                Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right,
                IsDefault = true, IsCancel = true,
            };
            System.Windows.Automation.AutomationProperties.SetHelpText(_close, _heading.Text + ". " + _message.Text);
            _close.Click += (s, e) => Close();
            panel.Children.Add(_close);

            Content = panel;
            _countdown.Text = CountdownText();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (s, e) => Tick();

            Loaded += (s, e) =>
            {
                _close.Focus();
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                // Prvo izgovori celu poruku, jer fokus na dugmetu inače kaže samo „Zatvori“.
                Announcer.Say(_countdown, _heading.Text + ". " + _message.Text + " " + CountdownText());
                _timer.Start();
            };
            Closed += (s, e) => _timer.Stop();
            UiScaling.Register(this);
        }

        private string CountdownText()
        {
            var t = TimeSpan.FromSeconds(Math.Max(0, _secondsLeft));
            string mmss = $"{(int)t.TotalMinutes}:{t.Seconds:00}";
            return _sr ? $"Ponovno pokretanje: još oko {mmss}" : $"Restarting: about {mmss} left";
        }

        private void Tick()
        {
            if (_finished) return;
            _secondsLeft--;
            if (_secondsLeft <= 0)
            {
                _secondsLeft = 0;
                _timer.Stop();
                Announcer.Say(_countdown, _sr
                    ? "Još čekam da se telefon javi... Proveravam i dalje."
                    : "Still waiting for the phone to come back... Still checking.");
                return;
            }
            // Vidljivo svake sekunde, izgovoreno samo na prekretnicama.
            if (_secondsLeft == 90 || _secondsLeft == 60 || _secondsLeft == 30 || _secondsLeft == 10)
                Announcer.Say(_countdown, CountdownText());
            else
                _countdown.Text = CountdownText();
        }

        /// <summary>Uređaj se vratio posle restarta — zaustavi odbrojavanje i javi.</summary>
        public void DeviceBack(string deviceDescription)
        {
            if (_finished) return;
            _finished = true;
            _timer.Stop();
            _message.Text = deviceDescription ?? "";
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            Announcer.Say(_countdown, _sr ? "iPhone je ponovo uključen i spreman." : "The iPhone is back on and ready.");
        }

        /// <summary>Uređaj se nije javio u predviđenom vremenu.</summary>
        public void TimedOut()
        {
            if (_finished) return;
            _finished = true;
            _timer.Stop();
            Announcer.Say(_countdown, _sr
                ? "Telefon se još nije javio računaru. Ako mu ekran svetli, pritisni Osveži (F5) u glavnom prozoru. Posle restore-a telefon može da čeka na ekranu za podešavanje — to je normalno."
                : "The phone has not reported back yet. If its screen is on, press Refresh (F5) in the main window. After a restore the phone may wait on the setup screen — that is normal.");
        }
    }
}
