using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using Emulator.Core;
using Emulator.Core.Data;
using Emulator.Core.Http;
using Emulator.Core.Roblox;
using Emulator.Luau;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using Microsoft.Win32;

namespace Emulator.App;

public partial class MainWindow : Window
{
    private readonly EmulatorSettings _settings = new();
    private readonly GameIdentity _identity = new();
    private readonly ConsoleSink _console = new();
    private readonly EmulatorWorkspace _workspace = EmulatorWorkspace.CreateDefault();
    private readonly EmulatorStore _store = EmulatorStore.CreateDefault();

    private HttpInterceptor _http = null!;
    private ScriptHost _host = null!;
    private PlaceLookup _placeLookup = null!;
    private ExecutorList _executorList = null!;
    private IReadOnlyList<ExecutorList.Executor> _executors = [];
    private bool _fetchingExecutorNames;

    private readonly ObservableCollection<ConsoleRow> _consoleRows = [];
    private readonly ObservableCollection<HttpRow> _httpRows = [];
    private readonly ObservableCollection<HttpRow> _httpSummaryRows = [];
    private readonly ObservableCollection<string> _notes = [];

    /// <summary>
    /// Drains the console sink on a timer rather than per write.
    /// </summary>
    /// <remarks>
    /// A script can print faster than WPF can lay out text. Marshalling each line to the
    /// UI thread as it arrives makes the window unresponsive on any loop that prints;
    /// draining in batches on a timer keeps it usable at tens of thousands of lines.
    /// </remarks>
    private readonly DispatcherTimer _consoleTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };

    private IReadOnlyList<LibraryScript> _library = [];
    private IReadOnlyList<RunRecord> _runs = [];
    private bool _suppressSettingsEvents;

    public MainWindow()
    {
        InitializeComponent();

        _store.LoadSettings(_settings, _identity);

        BuildEnvironment();

        ConsoleList.ItemsSource = _consoleRows;
        HttpList.ItemsSource = _httpRows;
        HttpSummaryList.ItemsSource = _httpSummaryRows;
        NotesList.ItemsSource = _notes;

        LoadSyntaxHighlighting();
        LoadSampleScript();
        RefreshLibrary();
        RefreshHistory();
        LoadSettingsIntoUi();

        _consoleTimer.Tick += (_, _) => DrainConsole();
        _consoleTimer.Start();

        SetupShortcuts();

        StatusLeft.Text = $"Workspace: {_workspace.RootPath}";
        StatusRight.Text = LuauVm.NativeVersion;
        AboutBox.Text =
            $"Executor Emulator {BuildInfo.Version}\n{LuauVm.NativeVersion}\n.NET {Environment.Version}\nData: {_store.StorePath}";

        UpdateHttpNotice();
        UpdatePlaceSummary();
    }

    /// <summary>Creates the interceptor and script host. Also used by Restart environment.</summary>
    private void BuildEnvironment()
    {
        _http = new HttpInterceptor(_settings, _console)
        {
            ApprovalHandler = AskToApproveHost,
        };

        _http.ExchangeRecorded += OnExchangeRecorded;
        _http.ExchangeCompleted += OnExchangeCompleted;

        _placeLookup = new PlaceLookup(_http);
        _executorList = new ExecutorList(_http);

        _host = new ScriptHost(_settings, _workspace, _console, _http, _identity);
        _host.RunStarted += () => Dispatcher.Invoke(() => SetRunning(true));
        _host.RunCompleted += OnRunCompleted;

        // setclipboard goes to the pane in the sidebar, not to the real clipboard. A script
        // that replaces what you were about to paste is behaviour worth seeing rather than
        // suffering, and the emulator's whole purpose is reading what a script does.
        _ = _host.InvokeAsync(env => env.Environment.ClipboardWriter = ShowEmulatedClipboard);
    }

    // =================================================== editor setup

    private void LoadSyntaxHighlighting()
    {
        // The .xshd ships as an embedded resource so the published folder stays tidy.
        using Stream? stream = typeof(MainWindow).Assembly
            .GetManifestResourceStream("Emulator.App.LuauSyntax.xshd");

        if (stream is null)
        {
            _console.Warning("the Luau syntax definition is missing; the editor will be unhighlighted");
            return;
        }

        using XmlReader reader = XmlReader.Create(stream);
        Editor.SyntaxHighlighting = HighlightingLoader.Load(reader, HighlightingManager.Instance);

        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.IndentationSize = 4;
        Editor.Options.HighlightCurrentLine = true;
        Editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x2A));
        Editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        Editor.TextArea.TextView.LinkTextForegroundBrush = (Brush)FindResource("Accent");
        Editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x4C, 0x8D, 0xFF));
        Editor.TextArea.SelectionBorder = new Pen(Brushes.Transparent, 0);
        Editor.TextArea.Caret.CaretBrush = (Brush)FindResource("Foreground");
        Editor.TextArea.TextView.Options.ShowBoxForControlCharacters = false;
    }

    private void LoadSampleScript()
    {
        Editor.Text = """
            -- Executor Emulator
            --
            -- Everything here runs on the real Luau VM. Nothing is injected into Roblox and
            -- no downloaded script is executed unless you run it yourself.

            print("executor:", identifyexecutor())
            print("place:", game.PlaceId, game.Name)
            print("player:", game:GetService("Players").LocalPlayer.Name)

            -- The object model behaves like Roblox's.
            local folder = Instance.new("Folder")
            folder.Name = "Demo"
            folder.Parent = workspace

            local part = Instance.new("Part")
            part.Name = "Block"
            part.Position = Vector3.new(1, 2, 3)
            part.Parent = folder

            print("created:", part:GetFullName(), "| is a BasePart:", part:IsA("BasePart"))
            print("vector maths:", Vector3.new(3, 4, 0).Magnitude)

            -- The sandboxed filesystem lives under the emulator workspace folder.
            writefile("demo.txt", "written by a script at " .. os.date())
            print("read back:", readfile("demo.txt"))

            -- Fetching a script shows it in the HTTP Inspector. It is NOT executed:
            -- enable HTTP in Settings first, then uncomment.
            -- local source = game:HttpGet("https://example.com/script.lua")
            -- print("downloaded " .. #source .. " bytes")
            """;
    }

    private void SetupShortcuts()
    {
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnExecute(this, null!)), Key.F5, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnStop(this, null!)), Key.F5, ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnSave(this, null!)), Key.S, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnOpen(this, null!)), Key.O, ModifierKeys.Control));
    }

    // ===================================================== execution

    private async void OnExecute(object sender, RoutedEventArgs e)
    {
        if (_host.IsRunning)
            return;

        string source = Editor.Text;
        if (string.IsNullOrWhiteSpace(source))
            return;

        _notes.Clear();
        MainTabs.SelectedIndex = 0;

        ScriptRunCompleted completed = await _host.ExecuteAsync(source, "Script");

        _store.RecordRun(
            completed.ChunkName,
            source,
            completed.Result.Outcome.ToString(),
            completed.Result.Error,
            completed.Duration.TotalSeconds);

        RefreshHistory();
        await RefreshNotesAsync();
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        if (!_host.IsRunning)
            return;

        _host.Stop();
        _console.Info("stop requested");
    }

    private void OnRunCompleted(ScriptRunCompleted completed)
    {
        Dispatcher.Invoke(() =>
        {
            SetRunning(false);

            ScriptResult result = completed.Result;
            string duration = $"{completed.Duration.TotalMilliseconds:F0} ms";

            switch (result.Outcome)
            {
                case ScriptOutcome.Completed when result.Error is null:
                    RunStatus.Text = "Completed";
                    RunStatus.Foreground = (Brush)FindResource("SuccessBrush");
                    RunDetail.Text = $"finished in {duration}";
                    _console.Info($"script completed in {duration}");
                    break;

                case ScriptOutcome.CompileError:
                    RunStatus.Text = "Compile error";
                    RunStatus.Foreground = (Brush)FindResource("ErrorBrush");
                    RunDetail.Text = result.Error ?? "";
                    _console.Error(result.Error ?? "compile error");
                    break;

                case ScriptOutcome.TimedOut:
                    RunStatus.Text = "Timed out";
                    RunStatus.Foreground = (Brush)FindResource("WarningBrush");
                    RunDetail.Text = $"exceeded {_settings.ScriptTimeout.TotalSeconds:F0}s";
                    _console.Error($"script timed out after {_settings.ScriptTimeout.TotalSeconds:F0}s");
                    break;

                case ScriptOutcome.Stopped:
                    RunStatus.Text = "Stopped";
                    RunStatus.Foreground = (Brush)FindResource("WarningBrush");
                    RunDetail.Text = $"stopped after {duration}";
                    _console.Warning("script stopped");
                    break;

                default:
                    RunStatus.Text = "Runtime error";
                    RunStatus.Foreground = (Brush)FindResource("ErrorBrush");
                    RunDetail.Text = result.Error ?? "";
                    _console.Error(result.Error ?? "runtime error");

                    if (!string.IsNullOrWhiteSpace(result.Traceback))
                        _console.Error(result.Traceback);

                    break;
            }
        });
    }

    private void SetRunning(bool running)
    {
        ExecuteButton.IsEnabled = !running;
        StopButton.IsEnabled = running;

        if (running)
        {
            RunStatus.Text = "Running…";
            RunStatus.Foreground = (Brush)FindResource("Accent");
            RunDetail.Text = "";
        }
    }

    private async Task RefreshNotesAsync()
    {
        string[] notes = await _host.QueryAsync(env => env.Context.ApproximatedCalls.ToArray());

        _notes.Clear();
        foreach (string note in notes.OrderBy(n => n, StringComparer.Ordinal))
            _notes.Add(note);
    }

    // ======================================================= console

    private void DrainConsole()
    {
        List<ConsoleEntry> batch = _console.Drain();
        if (batch.Count == 0)
            return;

        foreach (ConsoleEntry entry in batch)
            _consoleRows.Add(new ConsoleRow(entry, this));

        // Keep the view bounded; the sink already caps what it hands out, but the UI
        // collection would otherwise grow for the life of the session.
        const int MaxRows = 20_000;
        while (_consoleRows.Count > MaxRows)
            _consoleRows.RemoveAt(0);

        ConsoleStatus.Text = $"{_consoleRows.Count:N0} lines";

        if (AutoScrollBox.IsChecked == true && _consoleRows.Count > 0)
            ConsoleList.ScrollIntoView(_consoleRows[^1]);
    }

    /// <summary>
    /// Copies the selected console lines, or all of them when nothing is selected.
    /// </summary>
    /// <remarks>
    /// The text copied is what the pane shows, timestamp and severity prefix included:
    /// those are usually the point of copying a line somewhere else.
    /// </remarks>
    private void OnCopyOutput(object sender, RoutedEventArgs e)
    {
        List<ConsoleRow> rows;

        if (ConsoleList.SelectedItems.Count > 0)
        {
            // Filtered from the collection rather than taken from SelectedItems, which is
            // in the order the user clicked: copied output should read top to bottom.
            HashSet<ConsoleRow> selected = [.. ConsoleList.SelectedItems.Cast<ConsoleRow>()];
            rows = [.. _consoleRows.Where(selected.Contains)];
        }
        else
        {
            rows = [.. _consoleRows];
        }

        if (rows.Count == 0)
        {
            ConsoleStatus.Text = "nothing to copy";
            return;
        }

        Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(r => r.Display)));
        ConsoleStatus.Text = $"copied {rows.Count:N0} line{(rows.Count == 1 ? "" : "s")}";
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _console.Clear();
        _consoleRows.Clear();
        ConsoleStatus.Text = "";
    }

    // ============================================= emulated clipboard

    /// <summary>What the last <c>setclipboard</c> wrote, held for the Copy button.</summary>
    /// <remarks>
    /// Kept beside the TextBox rather than read back out of it, because a TextBox
    /// normalises line endings and the point is to hand over exactly what the script
    /// wrote if the user asks for it.
    /// </remarks>
    private string _emulatedClipboard = "";

    /// <summary>
    /// Shows what a script put on the emulated clipboard. Called on the script thread.
    /// </summary>
    private void ShowEmulatedClipboard(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _emulatedClipboard = text;
            ClipboardBox.Text = text;
            CopyClipboardButton.IsEnabled = text.Length > 0;
            ClipboardNote.Text =
                $"setclipboard wrote {text.Length:N0} character(s). It is held here, not on your " +
                "real clipboard; press Copy to put it there.";
        });
    }

    private void ClearEmulatedClipboard()
    {
        _emulatedClipboard = "";
        ClipboardBox.Clear();
        CopyClipboardButton.IsEnabled = false;
        ClipboardNote.Text =
            "Nothing has called setclipboard. When something does, the text is held here " +
            "rather than on your real clipboard.";
    }

    private void OnCopyEmulatedClipboard(object sender, RoutedEventArgs e)
    {
        if (_emulatedClipboard.Length == 0)
            return;

        Clipboard.SetText(_emulatedClipboard);
        _console.Security(
            $"{_emulatedClipboard.Length:N0} character(s) were copied from the emulated clipboard " +
            "to the real system clipboard, at your request.");
    }

    // ========================================================== HTTP

    private void OnExchangeRecorded(HttpExchange exchange)
    {
        // Raised on the script thread; the collections are bound, so marshal.
        Dispatcher.BeginInvoke(() =>
        {
            var row = new HttpRow(exchange, this);
            _httpRows.Insert(0, row);
            _httpSummaryRows.Insert(0, row);

            while (_httpSummaryRows.Count > 50)
                _httpSummaryRows.RemoveAt(_httpSummaryRows.Count - 1);
        });
    }

    private void OnExchangeCompleted(HttpExchange exchange)
    {
        Dispatcher.BeginInvoke(() =>
        {
            foreach (HttpRow row in _httpRows)
            {
                if (row.Exchange.Id == exchange.Id)
                {
                    row.Refresh();
                    break;
                }
            }

            foreach (HttpRow row in _httpSummaryRows)
            {
                if (row.Exchange.Id == exchange.Id)
                {
                    row.Refresh();
                    break;
                }
            }

            if (HttpList.SelectedItem is HttpRow selected && selected.Exchange.Id == exchange.Id)
                ShowExchange(selected.Exchange);
        });
    }

    private void OnHttpSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HttpList.SelectedItem is HttpRow row)
            ShowExchange(row.Exchange);
    }

    private void ShowExchange(HttpExchange exchange)
    {
        HttpDetailHeader.Text = exchange.Summary;

        ResponseBodyBox.Text = exchange.State switch
        {
            HttpExchangeState.Denied => $"This request was blocked before it was sent.\n\n{exchange.Error}",
            HttpExchangeState.Failed => $"The request failed before a response arrived.\n\n{exchange.Error}",
            HttpExchangeState.Pending => "Waiting for a response…",
            _ => exchange.BodyAsText(),
        };

        if (exchange.Truncated)
        {
            ResponseBodyBox.Text =
                $"[the body was truncated at {_settings.MaxResponseBytes:N0} bytes; raise the limit in Settings to see more]\n\n"
                + ResponseBodyBox.Text;
        }

        HeadersBox.Text = exchange.ResponseHeaders.Count == 0
            ? "(no response headers)"
            : string.Join('\n', exchange.ResponseHeaders
                .OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase)
                .Select(h => $"{h.Key}: {h.Value}"));

        var request = new System.Text.StringBuilder();
        request.AppendLine($"{exchange.Method} {exchange.Url}");
        request.AppendLine($"called by: {exchange.Source}");
        request.AppendLine();

        foreach (KeyValuePair<string, string> header in exchange.RequestHeaders.OrderBy(h => h.Key))
            request.AppendLine($"{header.Key}: {header.Value}");

        if (!string.IsNullOrEmpty(exchange.RequestBody))
        {
            request.AppendLine();
            request.AppendLine("--- body ---");
            request.AppendLine(exchange.RequestBody);
        }

        RequestBox.Text = request.ToString();

        bool hasBody = exchange.ResponseBody.Length > 0;
        SaveResponseButton.IsEnabled = hasBody;
        LoadIntoEditorButton.IsEnabled = hasBody;
    }

    private void OnHttpSummaryOpen(object sender, MouseButtonEventArgs e)
    {
        if (HttpSummaryList.SelectedItem is not HttpRow row)
            return;

        MainTabs.SelectedIndex = 1;

        foreach (HttpRow candidate in _httpRows)
        {
            if (candidate.Exchange.Id == row.Exchange.Id)
            {
                HttpList.SelectedItem = candidate;
                HttpList.ScrollIntoView(candidate);
                break;
            }
        }
    }

    private void OnClearHttp(object sender, RoutedEventArgs e)
    {
        _http.ClearHistory();
        _httpRows.Clear();
        _httpSummaryRows.Clear();
        HttpDetailHeader.Text = "Select a request to inspect it.";
        ResponseBodyBox.Clear();
        HeadersBox.Clear();
        RequestBox.Clear();
        SaveResponseButton.IsEnabled = false;
        LoadIntoEditorButton.IsEnabled = false;
    }

    private void OnSaveResponse(object sender, RoutedEventArgs e)
    {
        if (HttpList.SelectedItem is not HttpRow row)
            return;

        Uri.TryCreate(row.Exchange.Url, UriKind.Absolute, out Uri? uri);
        string suggested = Path.GetFileName(uri?.AbsolutePath ?? "") is { Length: > 0 } name
            ? Path.ChangeExtension(name, ".lua")
            : $"response-{row.Exchange.Id}.lua";

        var dialog = new SaveFileDialog
        {
            Filter = "Luau script (*.lua;*.luau)|*.lua;*.luau|All files (*.*)|*.*",
            FileName = suggested,
            Title = "Save the response body",
        };

        if (dialog.ShowDialog(this) != true)
            return;

        // Write the raw bytes: re-encoding would corrupt a non-UTF-8 response.
        File.WriteAllBytes(dialog.FileName, row.Exchange.ResponseBody);
        _console.Info($"saved {row.Exchange.ResponseBytes:N0} bytes to {dialog.FileName}");
    }

    private void OnLoadResponseIntoEditor(object sender, RoutedEventArgs e)
    {
        if (HttpList.SelectedItem is not HttpRow row)
            return;

        Editor.Text = HttpExchange.DecodeText(row.Exchange.ResponseBody);
        MainTabs.SelectedIndex = 0;

        // Say plainly that nothing has run: the point of the inspector is reading code
        // before deciding to execute it.
        _console.Security(
            $"loaded {row.Exchange.ResponseBytes:N0} bytes from {row.Exchange.Url} into the editor. " +
            "It has not been executed; press Execute if you want to run it.");
    }

    /// <summary>
    /// Asks the user whether a host may be contacted.
    /// </summary>
    /// <remarks>
    /// Called from the script thread, which is blocked waiting on the answer, so this
    /// must marshal to the UI thread and block until the dialog closes.
    /// </remarks>
    private bool AskToApproveHost(HttpApprovalRequest request)
    {
        return Dispatcher.Invoke(() =>
        {
            MessageBoxResult answer = MessageBox.Show(
                this,
                $"A script wants to send a request to:\n\n    {request.Host}\n\n" +
                $"{request.Method} {request.Url}\n\n" +
                $"Called via {request.Source}.\n\n" +
                "Allow requests to this host for the rest of this session?",
                "Allow outbound request?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);

            return answer == MessageBoxResult.Yes;
        });
    }

    private void OnEnableHttp(object sender, RoutedEventArgs e)
    {
        _settings.AllowHttp = true;
        _store.SaveSettings(_settings, _identity);
        LoadSettingsIntoUi();
        UpdateHttpNotice();
        _console.Security("outbound HTTP enabled");
    }

    private void UpdateHttpNotice()
    {
        HttpNotice.Visibility = _settings.AllowHttp ? Visibility.Collapsed : Visibility.Visible;
        UpdateHttpStatePill();
    }

    // ================================================ place identity

    private void OnPlaceIdChanged(object sender, RoutedEventArgs e) => ApplyPlaceId();

    private void OnPlaceIdKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyPlaceId();
            Keyboard.ClearFocus();
        }
    }

    private void ApplyPlaceId()
    {
        string text = PlaceIdBox.Text.Trim();
        bool isNewPlace = false;

        if (text.Length == 0)
        {
            if (_identity.ChangePlace(0))
                ClearPlaceIcon();
        }
        else if (long.TryParse(text, out long placeId) && placeId >= 0)
        {
            if (_identity.ChangePlace(placeId))
            {
                // The icon belongs to the place that was resolved, not to the number in
                // the box. Leaving it up would label the new id with the old place.
                ClearPlaceIcon();

                isNewPlace = placeId > 0;
            }
        }
        else
        {
            MessageBox.Show(this, $"'{text}' is not a valid place id.", "Place ID",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            PlaceIdBox.Text = _identity.PlaceId == 0 ? "" : _identity.PlaceId.ToString();
            return;
        }

        _store.SaveSettings(_settings, _identity);
        UpdatePlaceSummary();
        LoadSettingsIntoUi();

        // Typing an id is the request; pressing Resolve afterwards was a second way of
        // saying the same thing. Only on a genuinely new id, so re-committing the box -
        // which LostFocus does every time the field is clicked away from - does not
        // re-fetch what is already resolved.
        if (isNewPlace && _settings.AllowHttp)
            _ = ResolvePlaceAsync();
    }

    private void OnResolvePlace(object sender, RoutedEventArgs e)
    {
        ApplyPlaceId();

        if (_identity.PlaceId <= 0)
        {
            MessageBox.Show(this, "Enter a place id first.", "Resolve place",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_settings.AllowHttp)
        {
            MessageBox.Show(this,
                "Looking a place up uses Roblox's public API, so outbound HTTP has to be enabled.",
                "Resolve place", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _ = ResolvePlaceAsync();
    }

    /// <summary>
    /// Looks the current place id up and shows what came back.
    /// </summary>
    /// <remarks>
    /// Shared by the Resolve button and by committing a new id in the box. The button's
    /// handler keeps the two message boxes - an empty id and HTTP being off are worth
    /// saying when someone pressed a button and nothing happened. The automatic path has
    /// neither: a dialog every time a field loses focus would be unusable, so it simply
    /// does not resolve, and the button is still there to say why.
    /// <para>
    /// Re-entrancy is held off by the button's own enabled state rather than a second
    /// flag, since both callers go through here and neither can start while it is down. An
    /// id entered meanwhile is not lost: the lookup in progress discards its answer, and the
    /// loop asks again for the id that is there now.
    /// </para>
    /// </remarks>
    private async Task ResolvePlaceAsync()
    {
        if (!ResolveButton.IsEnabled)
            return;

        ResolveButton.IsEnabled = false;
        PlaceChipDetail.Text = "resolving…";

        byte[]? icon = null;

        try
        {
            PlaceLookup.LookupResult result;
            long placeId;

            do
            {
                placeId = _identity.PlaceId;
                result = await _placeLookup.ResolveAsync(_identity);
            }
            while (_identity.PlaceId != placeId && _identity.PlaceId > 0 && _settings.AllowHttp);

            if (result.Success)
                _console.Info(result.Message);
            else
                _console.Warning(result.Message);

            icon = result.Icon;
            _store.SaveSettings(_settings, _identity);
        }
        finally
        {
            ResolveButton.IsEnabled = true;
            UpdatePlaceSummary();
            LoadSettingsIntoUi();
            ShowPlaceIcon(icon);
        }
    }

    /// <summary>
    /// Fills the place chip: name on top, ids beneath, a tick when the details came from
    /// Roblox rather than from the box.
    /// </summary>
    /// <remarks>
    /// <see cref="GameIdentity.Describe"/> is still the one sentence that says all of it,
    /// and it is what the chip's tooltip carries; the chip splits it only because two
    /// short lines read faster in a toolbar than one long one.
    /// </remarks>
    private void UpdatePlaceSummary()
    {
        if (_identity.PlaceId == 0)
        {
            PlaceChipName.Text = "No place set";
            PlaceChipName.Foreground = (Brush)FindResource("Muted");
            PlaceChipDetail.Text = "scripts read PlaceId 0";
            PlaceResolvedTick.Visibility = Visibility.Collapsed;
        }
        else
        {
            PlaceChipName.Text = _identity.Resolved ? _identity.PlaceName : "Unresolved place";
            PlaceChipName.Foreground = (Brush)FindResource(_identity.Resolved ? "Foreground" : "Muted");

            PlaceChipDetail.Text = _identity.GameId != 0
                ? $"{_identity.PlaceId} · universe {_identity.GameId}"
                : _identity.PlaceId.ToString();

            PlaceResolvedTick.Visibility = _identity.Resolved ? Visibility.Visible : Visibility.Collapsed;
        }

        PlaceChip.ToolTip = _identity.Describe();
        JobIdLabel.Text = _identity.JobId;
    }

    /// <summary>The toolbar's HTTP state pill, kept in step with the master switch.</summary>
    private void UpdateHttpStatePill()
    {
        bool on = _settings.AllowHttp;

        HttpStateDot.Fill = (Brush)FindResource(on ? "SuccessBrush" : "Muted");
        HttpStateText.Text = on ? "HTTP on" : "HTTP off";
        HttpStatePill.ToolTip = on
            ? "Outbound HTTP is enabled. Every request still appears in the HTTP Inspector."
            : "Outbound HTTP is disabled. Scripts calling HttpGet or request will fail.";
    }

    /// <summary>
    /// Shows the place's icon beside the summary, or leaves the frame collapsed.
    /// </summary>
    /// <remarks>
    /// <c>OnLoad</c> is set to <c>OnDemand</c> and the stream is copied into the bitmap
    /// before the image is frozen, so nothing holds the stream after this returns. Frozen
    /// because the bitmap outlives the call and WPF will not share an unfrozen one across
    /// a later render pass without complaint.
    /// <para>
    /// A decode failure is swallowed to a cleared frame rather than a dialog: the icon is
    /// decoration on an identity that already resolved, and a message box over a bad PNG
    /// would interrupt work that succeeded.
    /// </para>
    /// </remarks>
    private void ShowPlaceIcon(byte[]? png)
    {
        if (png is null || png.Length == 0)
        {
            ClearPlaceIcon();
            return;
        }

        try
        {
            using var stream = new MemoryStream(png);

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            PlaceIcon.Source = bitmap;
            PlaceIconFrame.ToolTip = _identity.IconUrl;
            PlaceIconFrame.Visibility = Visibility.Visible;
        }
        catch (NotSupportedException)
        {
            // Not an image WPF can decode.
            ClearPlaceIcon();
        }
    }

    private void ClearPlaceIcon()
    {
        PlaceIcon.Source = null;
        PlaceIconFrame.ToolTip = null;
        PlaceIconFrame.Visibility = Visibility.Collapsed;
        _identity.IconUrl = "";
    }

    private void OnNewJobId(object sender, RoutedEventArgs e)
    {
        _identity.NewJobId();
        UpdatePlaceSummary();
        _console.Info($"new JobId: {_identity.JobId}");
    }

    private void OnIdentityChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents)
            return;

        if (long.TryParse(SettingsPlaceIdBox.Text.Trim(), out long placeId) &&
            placeId >= 0 &&
            _identity.ChangePlace(placeId))
        {
            // The boxes below still show the old place's universe and name, so reading them
            // now would put back what the change just cleared.
            ClearPlaceIcon();
        }
        else
        {
            if (long.TryParse(GameIdBox.Text.Trim(), out long gameId) && gameId >= 0)
                _identity.GameId = gameId;

            if (PlaceNameBox.Text.Trim() is { Length: > 0 } placeName)
                _identity.PlaceName = placeName;
        }

        if (LocalUserNameBox.Text.Trim() is { Length: > 0 } userName)
            _identity.LocalUserName = userName;

        if (long.TryParse(LocalUserIdBox.Text.Trim(), out long userId) && userId > 0)
            _identity.LocalUserId = userId;

        _store.SaveSettings(_settings, _identity);
        LoadSettingsIntoUi();
        UpdatePlaceSummary();
    }

    // ===================================================== settings

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedItem = SettingsTab;
    }

    private void LoadSettingsIntoUi()
    {
        _suppressSettingsEvents = true;

        try
        {
            AllowHttpBox.IsChecked = _settings.AllowHttp;
            PromptPerHostBox.IsChecked = _settings.PromptPerHost;
            FollowRedirectsBox.IsChecked = _settings.FollowRedirects;
            WarnDangerousBox.IsChecked = _settings.WarnOnDangerousCalls;
            AllowLoadstringBox.IsChecked = _settings.AllowLoadstring;

            HttpTimeoutBox.Text = _settings.HttpTimeout.TotalSeconds.ToString("F0");
            MaxResponseBox.Text = (_settings.MaxResponseBytes / (1024 * 1024)).ToString();
            ScriptTimeoutBox.Text = _settings.ScriptTimeout.TotalSeconds.ToString("F0");
            if (!ExecutorNameBox.Items.Contains(_settings.ExecutorName))
                ExecutorNameBox.ItemsSource = ExecutorList.Choices(_settings.ExecutorName, _executors);

            ExecutorNameBox.SelectedItem = _settings.ExecutorName;
            ExecutorVersionLabel.Text = $"version {_settings.ExecutorVersion}";

            PlaceIdBox.Text = _identity.PlaceId == 0 ? "" : _identity.PlaceId.ToString();
            SettingsPlaceIdBox.Text = _identity.PlaceId.ToString();
            GameIdBox.Text = _identity.GameId.ToString();
            PlaceNameBox.Text = _identity.PlaceName;
            LocalUserNameBox.Text = _identity.LocalUserName;
            LocalUserIdBox.Text = _identity.LocalUserId.ToString();

            WorkspacePathBox.Text = _workspace.RootPath;

            HostDecisionSummary.Text =
                $"{_settings.ApprovedHosts.Count} approved, {_settings.BlockedHosts.Count} refused";
        }
        finally
        {
            _suppressSettingsEvents = false;
        }
    }

    private void OnSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents)
            return;

        _settings.AllowHttp = AllowHttpBox.IsChecked == true;
        _settings.PromptPerHost = PromptPerHostBox.IsChecked == true;
        _settings.FollowRedirects = FollowRedirectsBox.IsChecked == true;
        _settings.WarnOnDangerousCalls = WarnDangerousBox.IsChecked == true;
        _settings.AllowLoadstring = AllowLoadstringBox.IsChecked == true;

        if (double.TryParse(HttpTimeoutBox.Text, out double httpTimeout) && httpTimeout > 0)
            _settings.HttpTimeout = TimeSpan.FromSeconds(httpTimeout);

        if (long.TryParse(MaxResponseBox.Text, out long maxResponseMb) && maxResponseMb > 0)
            _settings.MaxResponseBytes = maxResponseMb * 1024 * 1024;

        if (double.TryParse(ScriptTimeoutBox.Text, out double scriptTimeout) && scriptTimeout > 0)
            _settings.ScriptTimeout = TimeSpan.FromSeconds(scriptTimeout);

        if (ExecutorNameBox.SelectedItem is string executorName && executorName != _settings.ExecutorName)
        {
            _settings.ExecutorName = executorName;
            _settings.ExecutorVersion = ExecutorList.VersionOf(executorName, _executors);
        }

        _store.SaveSettings(_settings, _identity);
        UpdateHttpNotice();
        LoadSettingsIntoUi();
    }

    /// <summary>
    /// Fetches the executor names the first time the list is opened, and again on a later
    /// opening if that failed.
    /// </summary>
    private async void OnExecutorNamesOpened(object? sender, EventArgs e)
    {
        if (_executors.Count > 0 || _fetchingExecutorNames)
            return;

        if (!_settings.AllowHttp)
        {
            ExecutorNamesNote.Text = "Turn on outbound HTTP above to load the names from ScriptBlox.";
            return;
        }

        _fetchingExecutorNames = true;
        ExecutorNamesNote.Text = "Loading names from ScriptBlox…";

        ExecutorList.FetchResult result = await _executorList.FetchAsync();

        _fetchingExecutorNames = false;

        if (result.Error is not null)
        {
            ExecutorNamesNote.Text = $"Could not load the names: {result.Error}. Open the list again to retry.";
            return;
        }

        _executors = result.Executors;
        ExecutorNamesNote.Text = $"{_executors.Count} names from ScriptBlox.";

        _suppressSettingsEvents = true;
        ExecutorNameBox.ItemsSource = ExecutorList.Choices(_settings.ExecutorName, _executors);
        _suppressSettingsEvents = false;

        // Also catches up a name picked in an earlier session, whose version has moved on.
        if (_executors.Any(executor => executor.Name == _settings.ExecutorName))
        {
            _settings.ExecutorVersion = ExecutorList.VersionOf(_settings.ExecutorName, _executors);
            _store.SaveSettings(_settings, _identity);
        }

        LoadSettingsIntoUi();
    }

    private void OnResetHostDecisions(object sender, RoutedEventArgs e)
    {
        _settings.ApprovedHosts.Clear();
        _settings.BlockedHosts.Clear();
        LoadSettingsIntoUi();
        _console.Security("host approvals and refusals cleared");
    }

    private void OnOpenWorkspace(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = _workspace.RootPath,
            UseShellExecute = true,
        });
    }

    private async void OnRestartEnvironment(object sender, RoutedEventArgs e)
    {
        if (_host.IsRunning)
        {
            MessageBox.Show(this, "Stop the running script first.", "Restart environment",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _host.RunCompleted -= OnRunCompleted;
        _http.ExchangeRecorded -= OnExchangeRecorded;
        _http.ExchangeCompleted -= OnExchangeCompleted;

        _host.Dispose();
        _http.Dispose();

        await Task.Yield();

        BuildEnvironment();

        _notes.Clear();
        OnClearHttp(this, new RoutedEventArgs());
        ClearEmulatedClipboard();

        _console.Info("environment restarted; globals and the instance tree were reset");
        ExplorerTree.ItemsSource = null;
        UpdateHttpNotice();
    }

    // ============================================ library / history

    private void RefreshLibrary()
    {
        _library = _store.GetLibrary();
        LibraryList.ItemsSource = _library.Select(s => s.Name).ToList();
    }

    private void RefreshHistory()
    {
        _runs = _store.GetRuns(100);
        HistoryList.ItemsSource = _runs
            .Select(r => $"{r.RanAt:HH:mm:ss}  {r.Outcome}  ({r.DurationSeconds * 1000:F0} ms)")
            .ToList();
    }

    private void OnSaveToLibrary(object sender, RoutedEventArgs e)
    {
        var dialog = new PromptWindow("Save to library", "Name for this script:", $"Script {DateTime.Now:yyyy-MM-dd HHmm}")
        {
            Owner = this,
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Answer))
            return;

        _store.SaveToLibrary(dialog.Answer.Trim(), Editor.Text);
        RefreshLibrary();
        _console.Info($"saved '{dialog.Answer.Trim()}' to the library");
    }

    private void OnLibraryOpen(object sender, RoutedEventArgs e)
    {
        int index = LibraryList.SelectedIndex;
        if (index < 0 || index >= _library.Count)
            return;

        Editor.Text = _library[index].Source;
        MainTabs.SelectedIndex = 0;
    }

    private void OnLibraryDelete(object sender, RoutedEventArgs e)
    {
        int index = LibraryList.SelectedIndex;
        if (index < 0 || index >= _library.Count)
            return;

        LibraryScript script = _library[index];

        if (MessageBox.Show(this, $"Delete '{script.Name}' from the library?", "Delete script",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _store.DeleteFromLibrary(script.Name);
        RefreshLibrary();
    }

    private void OnHistoryOpen(object sender, MouseButtonEventArgs e)
    {
        int index = HistoryList.SelectedIndex;
        if (index < 0 || index >= _runs.Count)
            return;

        Editor.Text = _runs[index].Source;
        MainTabs.SelectedIndex = 0;
    }

    // ================================================ file open/save

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Luau scripts (*.lua;*.luau;*.txt)|*.lua;*.luau;*.txt|All files (*.*)|*.*",
            Title = "Open a script",
        };

        if (dialog.ShowDialog(this) != true)
            return;

        Editor.Text = HttpExchange.DecodeText(File.ReadAllBytes(dialog.FileName));
        MainTabs.SelectedIndex = 0;
        _console.Info($"opened {dialog.FileName}");
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Luau script (*.luau)|*.luau|Lua script (*.lua)|*.lua|All files (*.*)|*.*",
            Title = "Save the script",
            FileName = "script.luau",
        };

        if (dialog.ShowDialog(this) != true)
            return;

        File.WriteAllText(dialog.FileName, Editor.Text);
        _console.Info($"saved {dialog.FileName}");
    }

    // ============================================ environment explorer

    private async void OnRefreshExplorer(object sender, RoutedEventArgs e)
    {
        // Snapshot the tree on the VM thread: the managed model is owned by it.
        ExplorerNode root = await _host.QueryAsync(env => ExplorerNode.From(env.Roblox.DataModel));

        ExplorerTree.ItemsSource = new[] { root };
        ExplorerDetail.Text = "";
    }

    private void OnExplorerSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not ExplorerNode node)
            return;

        ExplorerDetail.Text = node.Detail;
    }

    // ====================================================== shutdown

    protected override void OnClosing(CancelEventArgs e)
    {
        _consoleTimer.Stop();
        _store.SaveSettings(_settings, _identity);

        _host.RunCompleted -= OnRunCompleted;
        _host.Dispose();
        _http.Dispose();
        _store.Dispose();

        base.OnClosing(e);
    }

    // ==================================================== view rows

    /// <summary>One console line, in the four columns the row template draws.</summary>
    /// <remarks>
    /// Severity is carried three ways on purpose: a coloured gutter bar, a word, and the
    /// text colour. Colour alone is the one that fails - for a colour-blind reader, and in
    /// a screenshot pasted into an issue - and severity is the thing this console exists to
    /// report, so it should not rest on hue.
    /// <para>
    /// <see cref="Display"/> is the whole line as one string and is what Copy puts on the
    /// clipboard, so copied output keeps its timestamp and its tag whatever the row looks
    /// like.
    /// </para>
    /// </remarks>
    private sealed class ConsoleRow(ConsoleEntry entry, FrameworkElement resources)
    {
        public string Display { get; } =
            $"{entry.Timestamp:HH:mm:ss.fff}  {Prefix(entry.Severity)}{entry.Text}";

        public string Time { get; } = entry.Timestamp.ToString("HH:mm:ss");

        public string Tag { get; } = entry.Severity switch
        {
            ConsoleSeverity.Warning => "WARN",
            ConsoleSeverity.Error => "ERROR",
            ConsoleSeverity.Security => "SECURITY",
            ConsoleSeverity.Info => "EMULATOR",
            _ => "",
        };

        public string Text { get; } = entry.Text;

        public Brush Brush { get; } = (Brush)resources.FindResource(entry.Severity switch
        {
            ConsoleSeverity.Warning => "WarningBrush",
            ConsoleSeverity.Error => "ErrorBrush",
            ConsoleSeverity.Security => "SecurityBrush",
            ConsoleSeverity.Info => "InfoBrush",
            _ => "Foreground",
        });

        /// <summary>
        /// The gutter bar. Plain output gets the border colour rather than nothing, so
        /// every row has a left edge and the column of bars stays straight.
        /// </summary>
        public Brush MarkBrush { get; } = (Brush)resources.FindResource(entry.Severity switch
        {
            ConsoleSeverity.Warning => "WarningBrush",
            ConsoleSeverity.Error => "ErrorBrush",
            ConsoleSeverity.Security => "SecurityBrush",
            ConsoleSeverity.Info => "InfoBrush",
            _ => "BorderBrushColor",
        });

        private static string Prefix(ConsoleSeverity severity) => severity switch
        {
            ConsoleSeverity.Warning => "[warn] ",
            ConsoleSeverity.Error => "[error] ",
            ConsoleSeverity.Security => "[security] ",
            ConsoleSeverity.Info => "[emulator] ",
            _ => "",
        };
    }

    /// <summary>One row in the HTTP inspector. Mutable because an exchange completes later.</summary>
    private sealed class HttpRow(HttpExchange exchange, FrameworkElement resources) : INotifyPropertyChanged
    {
        public HttpExchange Exchange { get; } = exchange;

        public string Method => Exchange.Method;

        public string Url => Exchange.Url;

        public string ShortUrl
        {
            get
            {
                if (!Uri.TryCreate(Exchange.Url, UriKind.Absolute, out Uri? uri))
                    return Exchange.Url;

                string path = uri.AbsolutePath.Length > 1 ? uri.AbsolutePath : "";
                return uri.Host + path;
            }
        }

        public string StatusLabel => Exchange.State switch
        {
            HttpExchangeState.Pending => "···",
            HttpExchangeState.Denied => "BLK",
            HttpExchangeState.Failed => "ERR",
            _ => Exchange.StatusCode.ToString(),
        };

        public Brush StatusBrush => (Brush)resources.FindResource(Exchange.State switch
        {
            HttpExchangeState.Pending => "Muted",
            HttpExchangeState.Denied => "SecurityBrush",
            HttpExchangeState.Failed => "ErrorBrush",
            _ => Exchange.IsSuccessStatus ? "SuccessBrush" : "WarningBrush",
        });

        public string Detail => Exchange.State switch
        {
            HttpExchangeState.Pending => "sending…",
            HttpExchangeState.Denied => Exchange.Error ?? "blocked",
            HttpExchangeState.Failed => Exchange.Error ?? "failed",
            _ => $"{Exchange.ResponseBytes:N0} bytes · {Exchange.Elapsed.TotalMilliseconds:F0} ms"
                 + (Exchange.Truncated ? " · truncated" : ""),
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Refresh()
        {
            // Every displayed value is derived from the exchange, so refresh them all.
            foreach (string name in (string[])
                     ["StatusLabel", "StatusBrush", "Detail", "Method", "Url", "ShortUrl"])
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            }
        }
    }

    /// <summary>
    /// A snapshot of one instance for the explorer tree.
    /// </summary>
    /// <remarks>
    /// A snapshot rather than a live binding: the model lives on the VM thread, and
    /// binding WPF directly to it would read it from the UI thread while a script mutates
    /// it. Refresh takes a new snapshot instead.
    /// </remarks>
    private sealed class ExplorerNode
    {
        public required string Name { get; init; }

        public required string ClassName { get; init; }

        public string ClassSuffix => ClassName;

        public required string Detail { get; init; }

        public List<ExplorerNode> Children { get; } = [];

        public static ExplorerNode From(RobloxInstance instance, int depth = 0)
        {
            var detail = new System.Text.StringBuilder();
            detail.AppendLine($"Name       {instance.Name}");
            detail.AppendLine($"ClassName  {instance.ClassName}");
            detail.AppendLine($"Parent     {instance.Parent?.Name ?? "(none)"}");
            detail.AppendLine($"FullName   {instance.GetFullName()}");
            detail.AppendLine($"Children   {instance.Children.Count}");

            if (instance.Properties.Count > 0)
            {
                detail.AppendLine();
                detail.AppendLine("-- properties --");
                foreach (KeyValuePair<string, object?> property in instance.Properties.OrderBy(p => p.Key))
                    detail.AppendLine($"{property.Key} = {Describe(property.Value)}");
            }

            if (instance.Attributes.Count > 0)
            {
                detail.AppendLine();
                detail.AppendLine("-- attributes --");
                foreach (KeyValuePair<string, object?> attribute in instance.Attributes.OrderBy(a => a.Key))
                    detail.AppendLine($"{attribute.Key} = {Describe(attribute.Value)}");
            }

            IEnumerable<KeyValuePair<string, RobloxSignal>> connected =
                instance.Signals.Where(s => s.Value.ConnectionCount > 0);

            if (connected.Any())
            {
                detail.AppendLine();
                detail.AppendLine("-- connected events --");
                foreach (KeyValuePair<string, RobloxSignal> signal in connected.OrderBy(s => s.Key))
                    detail.AppendLine($"{signal.Key} ({signal.Value.ConnectionCount} handler(s))");
            }

            var node = new ExplorerNode
            {
                Name = instance.Name,
                ClassName = instance.ClassName,
                Detail = detail.ToString(),
            };

            // A script can build a deep tree; stop well before WPF's own nesting limits
            // rather than letting the explorer be what breaks.
            if (depth < 24)
            {
                foreach (RobloxInstance child in instance.Children)
                    node.Children.Add(From(child, depth + 1));
            }

            return node;
        }

        private static string Describe(object? value) => value switch
        {
            null => "nil",
            bool b => b ? "true" : "false",
            string s => $"\"{s}\"",
            RobloxInstance instance => $"{instance.ClassName} \"{instance.Name}\"",
            LuaValueRef => "(Roblox value type)",
            _ => value.ToString() ?? "",
        };
    }
}

/// <summary>Minimal ICommand so keyboard shortcuts can reuse the click handlers.</summary>
internal sealed class RelayCommand(Action execute) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter) => execute();
}
