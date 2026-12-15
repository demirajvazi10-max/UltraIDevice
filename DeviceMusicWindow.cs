using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace UltraIDevice
{
    /// <summary>
    /// „Muzika sa telefona“: spisak pesama iz aplikacije Muzika na povezanom
    /// telefonu; označiš šta hoćeš (Space) i kopiraš na računar.
    /// Lista je u režimu višestrukog izbora, pa čitač ekrana sam kaže
    /// „izabrano / nije izabrano“. Pretraga filtrira spisak dok kucaš,
    /// a izbor se pamti i kad se spisak filtrira.
    /// </summary>
    public sealed class DeviceMusicWindow : Window
    {
        private readonly bool _sr = LanguageManager.Current == "sr";
        private readonly DeviceInfo _device;
        private List<MusicSync.DeviceSong> _all = new();
        private readonly HashSet<MusicSync.DeviceSong> _marked = new();
        private readonly TextBox _search;
        private readonly ListBox _list;
        private readonly TextBlock _status;
        private readonly ProgressBar _bar;
        private readonly List<Button> _buttons = new();
        private CancellationTokenSource _cts;
        private bool _busy, _refreshing;

        public DeviceMusicWindow(Window owner, DeviceInfo device)
        {
            _device = device;
            Owner = owner;
            Title = _sr ? "Muzika i melodije zvona sa telefona" : "Music and ringtones from the phone";
            Width = 720; Height = 660;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = ThemeBrushes.MainWindowBg;
            Foreground = ThemeBrushes.TextPrimary;

            var grid = new Grid { Margin = new Thickness(16) };
            for (int i = 0; i < 7; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = i == 3 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

            var heading = new TextBlock { Text = Title, FontSize = 17, FontWeight = FontWeights.Bold, Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 0, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetHeadingLevel(heading, System.Windows.Automation.AutomationHeadingLevel.Level1);
            Grid.SetRow(heading, 0); grid.Children.Add(heading);

            var note = new TextBlock
            {
                Text = _sr
                    ? "Označi pesme i melodije zvona razmakom (Space) i izaberi Kopiraj označene na računar. Melodije zvona su na kraju spiska i idu u fasciklu Melodije zvona. Pesme iz Apple Music pretplate i kupljene melodije su zaštićene i ne mogu da se kopiraju; program ih preskače."
                    : "Mark songs and ringtones with Space and choose Copy marked to the PC. Ringtones are at the end of the list and go into a Ringtones folder. Apple Music subscription songs and purchased ringtones are protected and can't be copied; the app skips them.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeBrushes.TextSecondary, Margin = new Thickness(0, 0, 0, 8),
            };
            Grid.SetRow(note, 1); grid.Children.Add(note);

            var searchRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var searchLabel = new Label { Content = _sr ? "_Pretraga:" : "_Search:", Foreground = ThemeBrushes.TextPrimary, Padding = new Thickness(0, 4, 8, 4) };
            _search = new TextBox { FontSize = 14, Background = ThemeBrushes.ControlBg, Foreground = ThemeBrushes.TextPrimary };
            searchLabel.Target = _search;
            System.Windows.Automation.AutomationProperties.SetName(_search, _sr ? "Pretraga po naslovu, izvođaču ili albumu" : "Search by title, artist or album");
            _search.TextChanged += (s, e) => RefreshList();
            _search.KeyDown += (s, e) => { if (e.Key == Key.Down || e.Key == Key.Enter) { _list.Focus(); e.Handled = true; } };
            DockPanel.SetDock(searchLabel, Dock.Left);
            searchRow.Children.Add(searchLabel);
            searchRow.Children.Add(_search);
            Grid.SetRow(searchRow, 2); grid.Children.Add(searchRow);

            _list = new ListBox
            {
                SelectionMode = SelectionMode.Multiple, FontSize = 14,
                Background = ThemeBrushes.ControlBg, Foreground = ThemeBrushes.TextPrimary, BorderBrush = ThemeBrushes.ThemeBorderBrush,
            };
            System.Windows.Automation.AutomationProperties.SetName(_list, _sr ? "Pesme i melodije zvona na telefonu" : "Songs and ringtones on the phone");
            System.Windows.Automation.AutomationProperties.SetHelpText(_list, _sr
                ? "Space označava ili poništava pesmu. Ctrl+A označava sve što je na spisku."
                : "Space marks or unmarks a song. Ctrl+A marks everything on the list.");
            _list.SelectionChanged += OnSelectionChanged;
            Grid.SetRow(_list, 3); grid.Children.Add(_list);

            _bar = new ProgressBar { Height = 14, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            System.Windows.Automation.AutomationProperties.SetName(_bar, _sr ? "Napredak" : "Progress");
            Grid.SetRow(_bar, 4); grid.Children.Add(_bar);

            _status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, MinHeight = 24, Foreground = ThemeBrushes.TextPrimary, Margin = new Thickness(0, 8, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Assertive);
            Grid.SetRow(_status, 5); grid.Children.Add(_status);

            var row = new WrapPanel();
            row.Children.Add(Act(_sr ? "Označi sve na spisku" : "Mark all on the list", () => { _list.SelectAll(); return Task.CompletedTask; }));
            row.Children.Add(Act(_sr ? "Označi ceo album izabrane pesme" : "Mark the whole album of the current song", MarkAlbum));
            row.Children.Add(Act(_sr ? "Poništi sve oznake" : "Unmark all", () => { _marked.Clear(); RefreshList(); Say(MarkedText()); return Task.CompletedTask; }));
            row.Children.Add(Act(_sr ? "Kopiraj označene na računar..." : "Copy marked to the PC...", ExportAsync));
            row.Children.Add(Act(_sr ? "Ponovo učitaj sa telefona" : "Reload from the phone", LoadAsync));
            var close = new Button { Content = _sr ? "Zatvori" : "Close", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 8) };
            close.Click += (s, e) => Close();
            row.Children.Add(close);
            Grid.SetRow(row, 6); grid.Children.Add(row);

            Content = grid;
            KeyDown += (s, e) => { if (e.Key == Key.Escape) { if (_busy) _cts?.Cancel(); else Close(); } };
            Closing += (s, e) =>
            {
                if (!_busy) return;
                if (Dialogs.Confirm(this, Title, _sr ? "Radnja je u toku. Prekinuti je?" : "Work is in progress. Stop it?")) _cts?.Cancel();
                e.Cancel = true;
            };
            Loaded += async (s, e) => await LoadAsync();
            UiScaling.Register(this);
        }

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
            _search.IsEnabled = !busy;
            _bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy) _bar.Value = 0;
        }

        private string MarkedText()
        {
            int n = _marked.Count, ok = _marked.Count(m => m.CanCopy);
            if (_sr) return n == ok ? $"Označeno: {n}." : $"Označeno: {n}, od toga može da se kopira {ok}.";
            return n == ok ? $"Marked: {n}." : $"Marked: {n}, of which {ok} can be copied.";
        }

        private IEnumerable<MusicSync.DeviceSong> Filtered()
        {
            string q = (_search.Text ?? "").Trim();
            if (q.Length == 0) return _all;
            string fq = MusicSync.Fold(q);
            return _all.Where(s => MusicSync.Fold(s.Title).Contains(fq) || MusicSync.Fold(s.Artist).Contains(fq) || MusicSync.Fold(s.Album).Contains(fq));
        }

        private void RefreshList()
        {
            _refreshing = true;
            try
            {
                _list.Items.Clear();
                foreach (var s in Filtered())
                {
                    var li = new ListBoxItem { Content = s.Display(_sr), Tag = s };
                    _list.Items.Add(li);
                    if (_marked.Contains(s)) li.IsSelected = true;
                }
            }
            finally { _refreshing = false; }
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshing) return;
            foreach (var x in e.AddedItems.OfType<ListBoxItem>()) if (x.Tag is MusicSync.DeviceSong s) _marked.Add(s);
            foreach (var x in e.RemovedItems.OfType<ListBoxItem>()) if (x.Tag is MusicSync.DeviceSong s) _marked.Remove(s);
            // Kratka najava samo za veće promene (npr. Ctrl+A); za Space čitač ekrana sam kaže stanje.
            if (e.AddedItems.Count + e.RemovedItems.Count > 1) Say(MarkedText());
            else _status.Text = MarkedText();
        }

        private Task MarkAlbum()
        {
            var cur = (_list.Items.Count > 0 ? (_list.Items.CurrentItem ?? _list.SelectedItem) : null) as ListBoxItem;
            if (Keyboard.FocusedElement is ListBoxItem focused) cur = focused;
            if (cur?.Tag is not MusicSync.DeviceSong song) { Say(_sr ? "Prvo dođi na neku pesmu u spisku." : "Move to a song in the list first."); return Task.CompletedTask; }
            int before = _marked.Count;
            foreach (var s in _all.Where(x => x.Album == song.Album && x.Artist == song.Artist)) _marked.Add(s);
            RefreshList();
            Say((_sr ? $"Označen album {song.Album}: dodato {_marked.Count - before}. " : $"Marked album {song.Album}: added {_marked.Count - before}. ") + MarkedText());
            return Task.CompletedTask;
        }

        private async Task LoadAsync()
        {
            _cts = new CancellationTokenSource();
            SetBusy(true);
            Say(_sr ? "Učitavam spisak pesama sa telefona..." : "Loading the song list from the phone...");
            try
            {
                _all = await MusicSync.ListDeviceSongsAsync(_device.Udid, t => Dispatcher.Invoke(() => Say(t)), _cts.Token);
                // Posle ponovnog učitanja zadrži oznake po ID-u pesme.
                var keep = new HashSet<long>(_marked.Select(m => m.Pid));
                _marked.Clear();
                foreach (var x in _all) if (keep.Contains(x.Pid)) _marked.Add(x);
                RefreshList();
                int songs = _all.Count(s => !s.IsRingtone), tones = _all.Count(s => s.IsRingtone);
                int copyable = _all.Count(s => s.CanCopy);
                Say(_all.Count == 0
                    ? (_sr ? "Na telefonu nema pesama ni melodija zvona." : "There are no songs or ringtones on the phone.")
                    : (_sr ? $"Na telefonu je {songs} pesama i {tones} melodija zvona; može da se kopira {copyable}. Melodije zvona su na kraju spiska."
                           : $"The phone has {songs} songs and {tones} ringtones; {copyable} can be copied. Ringtones are at the end of the list."));
                if (_list.Items.Count > 0) { _list.Focus(); ((ListBoxItem)_list.Items[0]).Focus(); }
            }
            catch (OperationCanceledException) { Say(_sr ? "Prekinuto." : "Stopped."); }
            catch (Exception ex)
            {
                Logger.Write("Device music list failed: " + ex);
                Say((_sr ? "Nije uspelo: " : "Failed: ") + ex.Message);
            }
            finally { SetBusy(false); _cts.Dispose(); _cts = null; }
        }

        private int _lastSpokenTenth = -1;

        private async Task ExportAsync()
        {
            var songs = _all.Where(s => _marked.Contains(s)).ToList();
            if (songs.Count == 0) { Say(_sr ? "Nijedna pesma nije označena. Označi ih razmakom." : "No songs are marked. Mark them with Space."); return; }

            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = _sr ? "Izaberi fasciklu na računaru za muziku" : "Choose a folder on the PC for the music",
                UseDescriptionForTitle = true,
                SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            };
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            string folder = dlg.SelectedPath;

            _cts = new CancellationTokenSource();
            _lastSpokenTenth = -1;
            SetBusy(true);
            (int copied, int skipped) res = (0, 0);
            bool ok = false;
            try
            {
                res = await MusicSync.ExportDeviceSongsAsync(_device.Udid, songs, folder, (text, pct) => Dispatcher.Invoke(() =>
                {
                    _bar.Value = pct;
                    int tenth = (int)(pct / 10);
                    if (tenth != _lastSpokenTenth) { _lastSpokenTenth = tenth; Say(text); } else _status.Text = text;
                }), _cts.Token);
                ok = true;
            }
            catch (OperationCanceledException) { Say(_sr ? "Prekinuto." : "Stopped."); }
            catch (Exception ex)
            {
                Logger.Write("Device music export failed: " + ex);
                Say((_sr ? "Nije uspelo: " : "Failed: ") + ex.Message);
                Dialogs.Error(this, Title, ex.Message);
            }
            finally { SetBusy(false); _cts.Dispose(); _cts = null; }
            if (!ok) return;

            string msg = _sr
                ? $"Gotovo: kopirano {res.copied} u {folder}." + (res.skipped > 0 ? $" Preskočeno {res.skipped} (zaštićene ili nisu na telefonu)." : "")
                : $"Done: {res.copied} copied to {folder}." + (res.skipped > 0 ? $" Skipped {res.skipped} (protected or not on the phone)." : "");
            Say(msg);
            if (res.copied > 0 && Dialogs.Confirm(this, Title, msg + (_sr ? "\n\nOtvoriti fasciklu?" : "\n\nOpen the folder?")))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true }); }
                catch { }
            }
        }
    }
}
