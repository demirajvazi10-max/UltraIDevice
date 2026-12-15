using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace UltraIDevice
{
    /// <summary>
    /// Prozor „Muzika i melodije zvona“: biraš pesme (ili celu fasciklu) na
    /// računaru i ubacuješ ih u aplikaciju Muzika na iPhone-u, ili ih šalješ kao
    /// melodije zvona (eksperimentalno). Za čitač ekrana: lista sa imenom i
    /// objašnjenjem, Delete uklanja izabranu stavku, a status se čita sam.
    /// </summary>
    public sealed class MusicWindow : Window
    {
        private readonly bool _sr = LanguageManager.Current == "sr";
        private readonly DeviceInfo _device;
        private readonly List<MusicSync.Song> _songs = new();
        private readonly ListBox _list;
        private readonly TextBlock _status;
        private readonly ProgressBar _bar;
        private readonly List<Button> _buttons = new();
        private CancellationTokenSource _cts;
        private bool _busy;

        public MusicWindow(Window owner, DeviceInfo device)
        {
            _device = device;
            Owner = owner;
            Title = _sr ? "Muzika i melodije zvona" : "Music and ringtones";
            Width = 700; Height = 640;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = ThemeBrushes.MainWindowBg;
            Foreground = ThemeBrushes.TextPrimary;

            var grid = new Grid { Margin = new Thickness(16) };
            for (int i = 0; i < 6; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

            var heading = new TextBlock
            {
                Text = Title, FontSize = 17, FontWeight = FontWeights.Bold,
                Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 0, 0, 8),
            };
            System.Windows.Automation.AutomationProperties.SetHeadingLevel(heading, System.Windows.Automation.AutomationHeadingLevel.Level1);
            Grid.SetRow(heading, 0); grid.Children.Add(heading);

            var note = new TextBlock
            {
                Text = Note, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = ThemeBrushes.TextSecondary, Margin = new Thickness(0, 0, 0, 8),
            };
            Grid.SetRow(note, 1); grid.Children.Add(note);

            _list = new ListBox
            {
                Background = ThemeBrushes.ControlBg, Foreground = ThemeBrushes.TextPrimary,
                BorderBrush = ThemeBrushes.ThemeBorderBrush, FontSize = 14,
            };
            System.Windows.Automation.AutomationProperties.SetName(_list, _sr ? "Izabrane pesme" : "Chosen songs");
            System.Windows.Automation.AutomationProperties.SetHelpText(_list, _sr
                ? "Delete uklanja izabranu pesmu sa spiska. Dugmad za dodavanje i ubacivanje su ispod."
                : "Delete removes the selected song from the list. Buttons to add and send are below.");
            _list.KeyDown += (s, e) => { if (e.Key == Key.Delete) { RemoveSelected(); e.Handled = true; } };
            Grid.SetRow(_list, 2); grid.Children.Add(_list);

            _bar = new ProgressBar { Height = 14, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            System.Windows.Automation.AutomationProperties.SetName(_bar, _sr ? "Napredak" : "Progress");
            Grid.SetRow(_bar, 3); grid.Children.Add(_bar);

            _status = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontSize = 13, MinHeight = 24,
                Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 8, 0, 8),
            };
            System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Assertive);
            Grid.SetRow(_status, 4); grid.Children.Add(_status);

            var row = new WrapPanel();
            row.Children.Add(Act(_sr ? "Dodaj pesme..." : "Add songs...", AddFilesAsync));
            row.Children.Add(Act(_sr ? "Dodaj fasciklu..." : "Add folder...", AddFolderAsync));
            row.Children.Add(Act(_sr ? "Ukloni izabranu" : "Remove selected", () => { RemoveSelected(); return Task.CompletedTask; }));
            row.Children.Add(Act(_sr ? "Isprazni spisak" : "Clear list", () => { _songs.Clear(); RefreshList(); Say(_sr ? "Spisak je prazan." : "The list is empty."); return Task.CompletedTask; }));
            row.Children.Add(Act(_sr ? "Ubaci u Muziku" : "Send to Music", SendMusicAsync));
            row.Children.Add(Act(_sr ? "Ubaci kao melodije zvona (eksperimentalno)" : "Send as ringtones (experimental)", SendRingtonesAsync));
            row.Children.Add(Act(_sr ? "Uzmi muziku i melodije sa telefona..." : "Get music and ringtones from the phone...", () =>
            {
                new DeviceMusicWindow(this, _device).ShowDialog();
                return Task.CompletedTask;
            }));
            var close = new Button { Content = _sr ? "Zatvori" : "Close", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 8) };
            close.Click += (s, e) => Close();
            row.Children.Add(close);
            Grid.SetRow(row, 5); grid.Children.Add(row);

            Content = grid;
            KeyDown += (s, e) => { if (e.Key == Key.Escape) { if (_busy) _cts?.Cancel(); else Close(); } };
            Closing += (s, e) =>
            {
                if (!_busy) return;
                if (Dialogs.Confirm(this, Title, _sr ? "Ubacivanje je u toku. Prekinuti ga?" : "Sending is in progress. Stop it?")) _cts?.Cancel();
                e.Cancel = true;   // prozor se zatvara tek kad se radnja zaustavi
            };
            Loaded += (s, e) =>
            {
                RefreshList();
                Say(_sr ? "Dodaj pesme ili fasciklu, pa izaberi Ubaci u Muziku." : "Add songs or a folder, then choose Send to Music.");
            };
            UiScaling.Register(this);
        }

        private string Note => _sr
            ? "Pesme se ubacuju direktno u aplikaciju Muzika na telefonu (mp3, m4a, aac, wav, flac). Pre prvog ubacivanja preporučujemo backup telefona (dugme Backup u glavnom prozoru), da muzika ne bi bila izgubljena ako nešto pođe naopako. Zatvori aplikaciju Muzika na telefonu pre ubacivanja, a posle ubacivanja restartuj telefon. Melodije zvona su eksperimentalne: duže od 40 sekundi se skraćuju. Dugme Uzmi muziku i melodije sa telefona kopira pesme i melodije zvona sa telefona na računar."
            : "Songs go straight into the Music app on the phone (mp3, m4a, aac, wav, flac). Before the first send we recommend backing up the phone (the Backup button in the main window), so the music is not lost if something goes wrong. Close the Music app on the phone before sending, and restart the phone afterwards. Ringtones are experimental: anything longer than 40 seconds is shortened. Get music and ringtones from the phone copies songs and ringtones from the phone to the PC.";

        private Button Act(string content, Func<Task> onClick)
        {
            var b = new Button { Content = content, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 8), Cursor = Cursors.Hand };
            b.Click += async (s, e) => { if (!_busy) await onClick(); };
            _buttons.Add(b);
            return b;
        }

        private void Say(string text) => Announcer.Say(_status, text);

        private void SetBusy(bool busy)
        {
            _busy = busy;
            foreach (var b in _buttons) b.IsEnabled = !busy;
            _bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy) _bar.Value = 0;
        }

        private void RefreshList()
        {
            int keep = _list.SelectedIndex;
            _list.Items.Clear();
            foreach (var s in _songs)
                _list.Items.Add(new ListBoxItem { Content = s.Display(_sr), Tag = s });
            if (_list.Items.Count > 0) _list.SelectedIndex = Math.Clamp(keep, 0, _list.Items.Count - 1);
        }

        private void RemoveSelected()
        {
            if (_busy || _list.SelectedItem is not ListBoxItem li || li.Tag is not MusicSync.Song s) return;
            _songs.Remove(s);
            RefreshList();
            Say((_sr ? "Uklonjeno: " : "Removed: ") + s.Title + ". " + CountText());
            _list.Focus();
        }

        private string CountText() => _sr ? $"Na spisku: {_songs.Count}." : $"On the list: {_songs.Count}.";

        private async Task AddPathsAsync(IEnumerable<string> paths)
        {
            var files = paths.Where(p => MusicSync.MusicExtensions.Contains(Path.GetExtension(p).ToLowerInvariant())
                                      || Path.GetExtension(p).Equals(".m4r", StringComparison.OrdinalIgnoreCase))
                             .Where(p => !_songs.Any(s => s.LocalPath.Equals(p, StringComparison.OrdinalIgnoreCase)))
                             .ToList();
            if (files.Count == 0) { Say(_sr ? "Nema novih podržanih fajlova." : "No new supported files."); return; }
            SetBusy(true);
            Say(_sr ? $"Čitam podatke o {files.Count} pesama..." : $"Reading details of {files.Count} songs...");
            try
            {
                var read = await Task.Run(() => files.Select(MusicSync.ReadSong).ToList());
                _songs.AddRange(read);
            }
            finally { SetBusy(false); }
            RefreshList();
            Say((_sr ? $"Dodato: {files.Count}. " : $"Added: {files.Count}. ") + CountText());
            _list.Focus();
        }

        private async Task AddFilesAsync()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = _sr ? "Izaberi pesme" : "Choose songs",
                Multiselect = true,
                Filter = (_sr ? "Zvučni fajlovi" : "Audio files") + "|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.m4r|" + (_sr ? "Svi fajlovi" : "All files") + "|*.*",
            };
            if (dlg.ShowDialog(this) == true) await AddPathsAsync(dlg.FileNames);
        }

        private async Task AddFolderAsync()
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = _sr ? "Izaberi fasciklu sa muzikom (uzimaju se i podfascikle)" : "Choose a music folder (subfolders included)",
                UseDescriptionForTitle = true,
            };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            string folder = dlg.SelectedPath;
            var all = await Task.Run(() => Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories).ToList());
            await AddPathsAsync(all);
        }

        private async Task SendMusicAsync()
        {
            var songs = _songs.Where(s => !s.LocalPath.EndsWith(".m4r", StringComparison.OrdinalIgnoreCase)).ToList();
            if (songs.Count == 0) { Say(_sr ? "Na spisku nema pesama." : "There are no songs on the list."); return; }
            if (!Dialogs.Confirm(this, Title, _sr
                ? $"Ubaciti {songs.Count} pesama u aplikaciju Muzika na telefonu?\n\nPre toga zatvori aplikaciju Muzika na telefonu. Ako nemaš backup telefona, preporučujemo da ga prvo napraviš."
                : $"Send {songs.Count} songs to the Music app on the phone?\n\nClose the Music app on the phone first. If you have no backup of the phone, we recommend making one first."))
                return;
            await RunAsync(ct => MusicSync.ImportSongsAsync(_device.Udid, _device.ProductVersion, songs, Progress, ct),
                n => _sr ? $"Gotovo: ubačeno pesama: {n}." : $"Done: songs sent: {n}.");
        }

        private async Task SendRingtonesAsync()
        {
            var files = _songs.Select(s => s.LocalPath).ToList();
            if (files.Count == 0) { Say(_sr ? "Spisak je prazan." : "The list is empty."); return; }
            if (!Dialogs.Confirm(this, Title, _sr
                ? $"Poslati {files.Count} fajlova kao melodije zvona?\n\nOvo je eksperimentalno: na novijim verzijama iOS-a melodije se možda neće pojaviti u Podešavanjima, Zvuci. Duže od 40 sekundi se skraćuje."
                : $"Send {files.Count} files as ringtones?\n\nThis is experimental: on newer iOS versions the ringtones may not appear in Settings, Sounds. Anything longer than 40 seconds is shortened."))
                return;
            await RunAsync(ct => MusicSync.ImportRingtonesAsync(_device.Udid, _device.ProductVersion, files, Progress, ct),
                n => _sr ? $"Gotovo: poslato melodija: {n}. Proveri ih u Podešavanjima, Zvuci i dodir, Melodija zvona."
                         : $"Done: ringtones sent: {n}. Check them in Settings, Sounds and Haptics, Ringtone.");
        }

        private int _lastSpokenTenth = -1;

        private void Progress(string text, double pct) => Dispatcher.Invoke(() =>
        {
            if (pct >= 0) _bar.Value = pct;
            // Izgovori kad se promeni faza ili na svakih 10%, ne svaku pesmu.
            int tenth = pct >= 0 ? (int)(pct / 10) : -2;
            bool speak = pct < 0 || tenth != _lastSpokenTenth;
            if (pct >= 0) _lastSpokenTenth = tenth;
            if (speak) Say(text); else _status.Text = text;
        });

        private async Task RunAsync(Func<CancellationToken, Task<int>> work, Func<int, string> done)
        {
            _cts = new CancellationTokenSource();
            _lastSpokenTenth = -1;
            SetBusy(true);
            int n = 0;
            bool ok = false;
            try
            {
                n = await work(_cts.Token);
                ok = true;
            }
            catch (OperationCanceledException) { Say(_sr ? "Prekinuto." : "Stopped."); }
            catch (Exception ex)
            {
                Logger.Write("Music send failed: " + ex);
                Say((_sr ? "Nije uspelo: " : "Failed: ") + ex.Message);
                Dialogs.Error(this, Title, ex.Message);
            }
            finally { SetBusy(false); _cts.Dispose(); _cts = null; }

            if (!ok) return;
            Say(done(n));
            // Telefon sigurno ponovo pročita biblioteku posle restarta.
            if (Dialogs.Confirm(this, Title, done(n) + (_sr
                    ? "\n\nDa bi se sigurno pojavile na telefonu, telefon treba restartovati. Restartovati ga sada?"
                    : "\n\nTo be sure they show up on the phone, the phone should be restarted. Restart it now?")))
            {
                try
                {
                    await DeviceEngine.RestartAsync(_device.Udid, CancellationToken.None);
                    Say(_sr ? "Telefon se restartuje." : "The phone is restarting.");
                }
                catch (Exception ex) { Say((_sr ? "Restart nije uspeo: " : "Restart failed: ") + ex.Message); }
            }
        }
    }
}
