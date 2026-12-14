using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using PdfSicht.Pdfium;

namespace PdfSicht;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _reloadTimer;
    private readonly DispatcherTimer _statusTimer;
    private string? _filePath;
    private FileSystemWatcher? _watcher;
    private int _loadVersion;
    private bool _isLoading;
    private bool _manualReloadPending;
    private bool _reloadProblemShown;
    private bool _passwordPromptOpen;
    private bool _reloadDeferred;
    private bool _isClosed;
    private readonly DispatcherTimer _watchRetryTimer;

    // Full screen
    private bool _isFullScreen;
    private WindowState _savedState;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResizeMode;

    public MainWindow()
    {
        InitializeComponent();

        _reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _reloadTimer.Tick += (_, _) =>
        {
            _reloadTimer.Stop();
            if (_filePath != null) _ = LoadAsync(_filePath, isReload: true);
        };
        _watchRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchRetryTimer.Tick += (_, _) =>
        {
            _watchRetryTimer.Stop();
            if (_filePath == null || _watcher != null) return;
            if (StartWatching(_filePath)) OnWatchedFileChanged(_filePath); // catch up on missed changes
            else _watchRetryTimer.Start();
        };
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusText.Text = "";
        };

        WindowPlacementStore.Attach(this, () => _isFullScreen ? _savedState == WindowState.Maximized : null);

        View.StateChanged += (_, _) => UpdateUi();
        PreviewKeyDown += OnWindowPreviewKeyDown;
        DragOver += OnDragOver;
        DragEnter += OnDragOver;
        Drop += OnDrop;
        Activated += (_, _) => { if (Keyboard.FocusedElement is not TextBox) View.FocusView(); };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _loadVersion++; // invalidate loads still in flight
            StopWatching();
            _reloadTimer.Stop();
            _watchRetryTimer.Stop();
            View.SetDocument(null, keepPosition: false);
        };

        UpdateUi();
    }

    // ------------------------------------------------------------------ loading

    public Task OpenFileAsync(string path) => LoadAsync(path, isReload: false);

    private async Task LoadAsync(string path, bool isReload)
    {
        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            ShowLoadError(path, ex.Message);
            return;
        }

        // A reload must never supersede an explicit open in progress, nor start while the
        // password prompt is shown (its modal loop keeps timers running). Retry afterwards.
        if (_isClosed) return;
        if (isReload && (_isLoading || _passwordPromptOpen))
        {
            _reloadDeferred = true;
            _manualReloadPending = false;
            return;
        }

        int version = ++_loadVersion;
        bool manual = _manualReloadPending;
        _manualReloadPending = false;
        if (!isReload)
        {
            _reloadTimer.Stop();
            _isLoading = true;
            ShowStatus("Lade …", sticky: true);
            UpdateUi();
        }

        try
        {
            byte[] data;
            try
            {
                // While another program is still writing the file, reading may fail: retry on reload.
                data = await ReadFileAsync(path, attempts: isReload ? 6 : 2);
            }
            catch (Exception ex)
            {
                if (version != _loadVersion) return;
                if (isReload) ShowReloadProblem(File.Exists(path) ? "Neu laden fehlgeschlagen" : "Datei nicht mehr vorhanden");
                else ShowLoadError(path, ex is FileNotFoundException or DirectoryNotFoundException ? "Die Datei wurde nicht gefunden." : ex.Message);
                return;
            }
            if (version != _loadVersion) return;

            var current = View.Document;
            if (isReload && current != null && current.Data.AsSpan().SequenceEqual(data))
            {
                if (manual) ShowStatus("Keine Änderungen");
                else if (_reloadProblemShown) ShowStatus("");
                return;
            }

            string? password = isReload ? current?.Password : null;
            PdfiumDocument doc;
            while (true)
            {
                try
                {
                    string? pw = password;
                    doc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(data, pw));
                    break;
                }
                catch (PdfPasswordRequiredException pex)
                {
                    if (version != _loadVersion) return;
                    _passwordPromptOpen = true;
                    try
                    {
                        password = PasswordDialog.Ask(this, Path.GetFileName(path), pex.PasswordWasGiven && password != null);
                    }
                    finally
                    {
                        _passwordPromptOpen = false;
                    }
                    if (version != _loadVersion) return;
                    if (password == null)
                    {
                        if (isReload) ShowReloadProblem("Neu laden abgebrochen (Kennwort)");
                        else ShowStatus("");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    if (version != _loadVersion) return;
                    // A half-written file during reload: keep showing the old version, the next
                    // change notification triggers another attempt.
                    if (isReload) ShowReloadProblem("Neu laden fehlgeschlagen – Datei unvollständig?");
                    else ShowLoadError(path, ex.Message);
                    return;
                }
            }

            if (version != _loadVersion || _isClosed)
            {
                PdfiumThread.Post(doc.Dispose);
                return;
            }

            bool keepPosition = isReload && string.Equals(path, _filePath, StringComparison.OrdinalIgnoreCase);
            _filePath = path;
            HideMessage();
            View.SetDocument(doc, keepPosition);
            if (!isReload)
            {
                if (!StartWatching(path)) _watchRetryTimer.Start();
                ShowStatus("");
                View.FocusView();
            }
            else
            {
                ShowStatus("Aktualisiert " + DateTime.Now.ToString("T", CultureInfo.CurrentCulture));
            }
        }
        finally
        {
            if (version == _loadVersion && _isLoading)
            {
                _isLoading = false;
                if (StatusText.Text == "Lade …") ShowStatus("");
            }
            if (_reloadDeferred && !_isLoading && !_passwordPromptOpen && !_isClosed && _filePath != null)
            {
                _reloadDeferred = false;
                OnWatchedFileChanged(_filePath);
            }
            UpdateUi();
        }
    }

    private static async Task<byte[]> ReadFileAsync(string path, int attempts)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await Task.Run(() =>
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
                    long length = fs.Length;
                    if (length > Array.MaxLength) throw new IOException("Die Datei ist zu groß.");
                    var buffer = new byte[length];
                    fs.ReadExactly(buffer);
                    return buffer;
                });
            }
            catch (Exception ex) when (attempt < attempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(250 * attempt);
            }
        }
    }

    private void ShowLoadError(string path, string message)
    {
        _isLoading = false;
        ShowStatus("");
        if (View.Document != null)
        {
            // Keep the current document, report the problem in a dialog.
            MessageBox.Show(this, $"„{Path.GetFileName(path)}“ konnte nicht geöffnet werden.\n\n{message}", "PdfSicht",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        MessageTitle.Text = $"„{Path.GetFileName(path)}“ konnte nicht geöffnet werden";
        MessageText.Text = message;
        MessagePanel.Visibility = Visibility.Visible;
        UpdateUi();
    }

    private void HideMessage() => MessagePanel.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ file watching

    /// <summary>Starts watching the file for changes. Returns false if that is not possible.</summary>
    private bool StartWatching(string path)
    {
        StopWatching();
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return false;
            var watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
            };
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (string.Equals(e.FullPath, path, StringComparison.OrdinalIgnoreCase))
                    Dispatcher.BeginInvoke(() => OnWatchedFileChanged(path));
            };
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Renamed += (_, e) => onChange(watcher, e);
            watcher.Deleted += (_, e) => Dispatcher.BeginInvoke(() =>
            {
                if (_filePath == path) ShowReloadProblem("Datei nicht mehr vorhanden");
            });
            watcher.Error += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                // Buffer overflow or network problem: re-create the watcher and check for changes.
                if (_filePath != path) return;
                if (StartWatching(path)) OnWatchedFileChanged(path);
                else _watchRetryTimer.Start(); // e.g. share temporarily unreachable
            });
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
            return true;
        }
        catch (Exception ex)
        {
            // Some locations (e.g. certain network shares) do not support change notifications.
            Debug.WriteLine("FileSystemWatcher failed: " + ex.Message);
            return false;
        }
    }

    private void StopWatching()
    {
        _watchRetryTimer.Stop();
        if (_watcher == null) return;
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _watcher = null;
    }

    private void OnWatchedFileChanged(string path)
    {
        if (_filePath != path) return;
        _reloadTimer.Stop();
        _reloadTimer.Start(); // debounce: writers often produce several events
    }

    // ------------------------------------------------------------------ UI state

    private void UpdateUi()
    {
        bool hasDoc = View.Document != null;
        int count = View.PageCount;

        EmptyState.Visibility = !hasDoc && !_isLoading && MessagePanel.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;

        string name = _filePath != null && hasDoc ? Path.GetFileName(_filePath) : "";
        FileNameText.Text = name;
        FileNameText.ToolTip = hasDoc ? _filePath : null;
        Title = name.Length > 0 ? $"{name} – PdfSicht" : "PdfSicht";

        if (!PageBox.IsKeyboardFocusWithin)
            PageBox.Text = hasDoc && count > 0 ? (View.CurrentPage + 1).ToString(CultureInfo.CurrentCulture) : "";
        PageCountText.Text = "/ " + count.ToString(CultureInfo.CurrentCulture);
        if (!ZoomBox.IsKeyboardFocusWithin)
            ZoomBox.Text = hasDoc ? FormatZoom(View.Zoom) : "";

        PrevButton.IsEnabled = hasDoc && View.CurrentPage > 0;
        NextButton.IsEnabled = hasDoc && View.CurrentPage < count - 1;
        PageBox.IsEnabled = hasDoc;
        foreach (var c in new UIElement[] { ZoomOutButton, ZoomInButton, ZoomBox, ZoomMenuButton, FitWidthButton, FitPageButton, RotateButton, ReloadButton, PrintToolButton })
            c.IsEnabled = hasDoc;
        ZoomOutButton.IsEnabled = hasDoc && View.Zoom > PdfView.MinZoom + 1e-6;
        ZoomInButton.IsEnabled = hasDoc && View.Zoom < PdfView.MaxZoom - 1e-6;
        FitWidthButton.IsChecked = hasDoc && View.ZoomMode == ZoomMode.FitWidth;
        FitPageButton.IsChecked = hasDoc && View.ZoomMode == ZoomMode.FitPage;
    }

    private static string FormatZoom(double zoom) =>
        Math.Round(zoom * 100).ToString(CultureInfo.CurrentCulture) + " %";

    /// <summary>Sticky status for a failed automatic reload; cleared by the next successful (or no-op) reload.</summary>
    private void ShowReloadProblem(string text)
    {
        ShowStatus(text, sticky: true);
        _reloadProblemShown = true;
    }

    private void ShowStatus(string text, bool sticky = false)
    {
        _reloadProblemShown = false;
        _statusTimer.Stop();
        StatusText.Text = text;
        if (!sticky && text.Length > 0) _statusTimer.Start();
    }

    // ------------------------------------------------------------------ commands

    private void ShowOpenDialog()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "PDF-Dateien (*.pdf)|*.pdf|Alle Dateien (*.*)|*.*",
            Title = "PDF-Datei öffnen",
        };
        if (_filePath != null)
        {
            try { dlg.InitialDirectory = Path.GetDirectoryName(_filePath); } catch { /* ignored */ }
        }
        if (dlg.ShowDialog(this) == true)
            _ = OpenFileAsync(dlg.FileName);
    }

    /// <summary>Full path of the displayed file, or null.</summary>
    internal string? FilePath => View.Document != null ? _filePath : null;

    private bool _printDialogOpen;

    /// <summary>Opens the print dialog for the displayed document (Ctrl+P).</summary>
    private async Task ShowPrintDialogAsync()
    {
        var current = View.Document;
        if (current == null || _filePath == null || _printDialogOpen || _isClosed) return;
        if (current.PrintPermission == PrintPermission.Denied)
        {
            MessageBox.Show(this, "Der Ersteller dieses Dokuments hat das Drucken nicht erlaubt.", "Drucken",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _printDialogOpen = true;
        try
        {
            // The dialog works on a document instance of its own: an automatic reload of the
            // file while the dialog is open must not pull the pages away from under it.
            PdfiumDocument doc;
            try
            {
                doc = await PdfiumThread.InvokeAsync(() => PdfiumDocument.Load(current.Data, current.Password));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Das Dokument kann nicht gedruckt werden:\n" + ex.Message, "Drucken",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_isClosed)
            {
                PdfiumThread.Post(doc.Dispose);
                return;
            }

            PrintWindow dialog;
            try
            {
                dialog = new PrintWindow(doc, View.CurrentPage, Path.GetFileName(_filePath)) { Owner = this };
            }
            catch (Exception ex)
            {
                PdfiumThread.Post(doc.Dispose); // otherwise owned (and disposed) by the dialog
                MessageBox.Show(this, "Der Druckdialog konnte nicht geöffnet werden:\n" + ex.Message, "Drucken",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            dialog.ShowModal();
            if (!_isClosed && dialog.ResultMessage is { } message) ShowStatus(message);
        }
        finally
        {
            _printDialogOpen = false;
            if (!_isClosed) View.FocusView();
        }
    }

    private void Reload()
    {
        if (_filePath == null) return;
        _manualReloadPending = true;
        _reloadTimer.Stop();
        _ = LoadAsync(_filePath, isReload: true);
    }

    private void ToggleFullScreen()
    {
        if (!_isFullScreen)
        {
            _savedState = WindowState;
            _savedStyle = WindowStyle;
            _savedResizeMode = ResizeMode;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; // re-maximize to cover the taskbar
            WindowState = WindowState.Maximized;
            Toolbar.Visibility = Visibility.Collapsed;
            _isFullScreen = true;
        }
        else
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResizeMode;
            WindowState = WindowState.Normal;
            WindowState = _savedState;
            Toolbar.Visibility = Visibility.Visible;
            _isFullScreen = false;
        }
        View.FocusView();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        bool ctrl = mods.HasFlag(ModifierKeys.Control);
        bool shift = mods.HasFlag(ModifierKeys.Shift);
        bool hasDoc = View.Document != null;

        if (ctrl)
        {
            switch (key)
            {
                case Key.O: ShowOpenDialog(); break;
                case Key.N: App.StartNewInstance(null); break;
                case Key.W: Close(); break;
                case Key.P when hasDoc: _ = ShowPrintDialogAsync(); break;
                case Key.G when hasDoc: PageBox.Focus(); break;
                case Key.R when hasDoc: View.Rotate(clockwise: !shift); break;
                case Key.OemPlus or Key.Add when hasDoc: View.ZoomStep(zoomIn: true); break;
                case Key.OemMinus or Key.Subtract when hasDoc: View.ZoomStep(zoomIn: false); break;
                case Key.D0 or Key.NumPad0 when hasDoc: View.SetZoomMode(ZoomMode.FitPage); break;
                case Key.D1 or Key.NumPad1 when hasDoc: View.SetZoom(1.0); break;
                case Key.D2 or Key.NumPad2 when hasDoc: View.SetZoomMode(ZoomMode.FitWidth); break;
                default: return;
            }
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.F1: ShowAbout(); break;
            case Key.F5: Reload(); break;
            case Key.F11: ToggleFullScreen(); break;
            case Key.Escape when _isFullScreen: ToggleFullScreen(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        var existing = files.Where(File.Exists).ToList();
        if (existing.Count == 0) return;
        e.Handled = true;
        foreach (var extra in existing.Skip(1)) App.StartNewInstance(extra);
        Activate();
        _ = OpenFileAsync(existing[0]);
    }

    // ------------------------------------------------------------------ toolbar handlers

    private void OpenButton_Click(object sender, RoutedEventArgs e) => ShowOpenDialog();
    private void PrintToolButton_Click(object sender, RoutedEventArgs e) => _ = ShowPrintDialogAsync();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => View.PreviousPage();
    private void NextButton_Click(object sender, RoutedEventArgs e) => View.NextPage();
    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => View.ZoomStep(zoomIn: false);
    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => View.ZoomStep(zoomIn: true);
    private void FitWidthButton_Click(object sender, RoutedEventArgs e) => View.SetZoomMode(ZoomMode.FitWidth);
    private void FitPageButton_Click(object sender, RoutedEventArgs e) => View.SetZoomMode(ZoomMode.FitPage);
    private void RotateButton_Click(object sender, RoutedEventArgs e) => View.Rotate(clockwise: true);
    private void ReloadButton_Click(object sender, RoutedEventArgs e) => Reload();
    private void FullScreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void SelectAllOnFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox tb) tb.Dispatcher.BeginInvoke(tb.SelectAll);
    }

    private void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (int.TryParse(PageBox.Text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out int page))
                View.GoToPage(page - 1);
            View.FocusView();
            UpdateUi();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            View.FocusView();
            UpdateUi();
            e.Handled = true;
        }
    }

    private void PageBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateUi();

    private void ZoomBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string text = ZoomBox.Text.Replace("%", "").Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double percent) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out percent))
            {
                if (percent > 0 && double.IsFinite(percent)) View.SetZoom(percent / 100.0);
            }
            View.FocusView();
            UpdateUi();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            View.FocusView();
            UpdateUi();
            e.Handled = true;
        }
    }

    private void ZoomBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateUi();

    private void ZoomMenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        AddItem(menu, "Seitenbreite", () => View.SetZoomMode(ZoomMode.FitWidth), "Strg+2");
        AddItem(menu, "Ganze Seite", () => View.SetZoomMode(ZoomMode.FitPage), "Strg+0");
        menu.Items.Add(new Separator());
        foreach (int p in new[] { 50, 75, 100, 125, 150, 200, 300, 400 })
        {
            double z = p / 100.0;
            AddItem(menu, p + " %", () => View.SetZoom(z), p == 100 ? "Strg+1" : null);
        }
        OpenMenu(menu, (Button)sender);
    }

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        AddItem(menu, "Öffnen …", ShowOpenDialog, "Strg+O");
        AddItem(menu, "Neues Fenster", () => App.StartNewInstance(null), "Strg+N");
        if (_filePath != null && View.Document != null)
        {
            string path = _filePath;
            AddItem(menu, "Drucken …", () => _ = ShowPrintDialogAsync(), "Strg+P");
            AddItem(menu, "Im Explorer anzeigen", () =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false }); }
                catch { /* ignored */ }
            });
            AddItem(menu, "Dateipfad kopieren", () =>
            {
                try { Clipboard.SetText(path); ShowStatus("Pfad kopiert"); } catch { /* clipboard busy */ }
            });
        }
        menu.Items.Add(new Separator());
        bool registered = FileAssociation.IsRegisteredForThisExe();
        bool anyRegistration = FileAssociation.IsRegistered();
        AddItem(menu, registered ? "PDF-Verknüpfung erneuern / als Standard wählen …" : "Mit PDF-Dateien verknüpfen …",
            () => App.RunRegistration(register: true, quiet: false, owner: this));
        var unreg = AddItem(menu, "PDF-Verknüpfung entfernen", () => App.RunRegistration(register: false, quiet: false, owner: this));
        unreg.IsEnabled = anyRegistration; // also when it points to a moved/older copy of the EXE
        menu.Items.Add(new Separator());
        AddItem(menu, "Tastenkürzel und Info", ShowAbout, "F1");
        OpenMenu(menu, (Button)sender);
    }

    private void ShowAbout()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
        MessageBox.Show(this,
            $"PdfSicht {version} – leichtgewichtiger PDF-Viewer (Rendering: PDFium)\n\n" +
            "Strg+O\tÖffnen\n" +
            "Strg+N\tNeues Fenster\n" +
            "Strg+P\tDrucken\n" +
            "Strg+W\tFenster schließen\n" +
            "F5\tNeu laden (geschieht bei Dateiänderungen automatisch)\n" +
            "F11\tVollbild (Esc beendet)\n\n" +
            "Bild ↑/↓, ←/→\tVorherige / nächste Seite\n" +
            "Pos1 / Ende\tAnfang / Ende des Dokuments\n" +
            "Strg+G\tGehe zu Seite\n\n" +
            "Strg++ / Strg+−\tZoom (auch Strg+Mausrad)\n" +
            "Strg+0\tGanze Seite\n" +
            "Strg+1\tOriginalgröße (100 %)\n" +
            "Strg+2\tSeitenbreite\n" +
            "Strg+R\tDrehen (Umschalt+Strg+R: gegen den Uhrzeigersinn)\n\n" +
            "Mit gedrückter linker Maustaste lässt sich das Dokument verschieben.",
            "PdfSicht", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static MenuItem AddItem(ContextMenu menu, string header, Action action, string? gesture = null)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private static void OpenMenu(ContextMenu menu, Button target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
}
