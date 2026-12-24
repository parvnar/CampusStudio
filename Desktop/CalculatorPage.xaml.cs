namespace CampusLink.App;

public partial class CalculatorPage : ContentPage
{
    private enum SetupStage { None, First, Repeat }

    private readonly CalculatorEngine _engine = new();
    private readonly Queue<string> _recentKeys = new();
    private readonly List<string> _recording = [];
    private readonly SemaphoreSlim _buttonLock = new(1, 1);
    private List<string> _firstSequence = [];
    private SequenceRecord? _sequenceRecord;
    private Task? _credentialsLoading;
    private WebView? _chatView;
    private bool _chatOpen;
    private bool _opening;
    private bool _rekeyRequested;
    private int _clearTaps;
    private SetupStage _setupStage;
#if WINDOWS
    private Microsoft.UI.Xaml.UIElement? _nativeRoot;
#endif

    public CalculatorPage()
    {
        InitializeComponent();
        NavigationPage.SetHasNavigationBar(this, false);
        Loaded += (_, _) =>
        {
            _credentialsLoading ??= LoadCredentialsAsync();
            InstallShortcut();
        };
        RefreshDisplay();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _engine.Press("C");
        _recentKeys.Clear();
        _clearTaps = 0;
        _rekeyRequested = false;
        RefreshDisplay();
    }

    protected override void OnDisappearing()
    {
        if (_chatOpen) HideChat();
        base.OnDisappearing();
    }

    private Task LoadCredentialsAsync() => LoadSequenceAsync();

    private async Task LoadSequenceAsync() => _sequenceRecord = await SequenceGate.LoadAsync();

    private void InstallShortcut()
    {
#if WINDOWS
        if (_nativeRoot is not null || CalculatorRoot.Handler?.PlatformView is not Microsoft.UI.Xaml.UIElement root) return;
        _nativeRoot = root;
        var closeKey = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.Z,
            Modifiers = Windows.System.VirtualKeyModifiers.Menu
        };
        closeKey.Invoked += (_, args) =>
        {
            if (!_chatOpen) return;
            HideChat();
            args.Handled = true;
        };
        root.KeyboardAccelerators.Add(closeKey);
#endif
    }

    private async void CalculatorButtonClicked(object? sender, EventArgs e)
    {
        if (_opening || _chatOpen || sender is not Button { CommandParameter: string key }) return;
        await _buttonLock.WaitAsync();
        try
        {
            if (_opening || _chatOpen) return;
            await (_credentialsLoading ??= LoadCredentialsAsync());
            if (_setupStage != SetupStage.None) { RecordKey(key); return; }
            _engine.Press(key);
            RefreshDisplay();
            if (_sequenceRecord is { } record)
            {
                _recentKeys.Enqueue(key);
                while (_recentKeys.Count > record.Count) _recentKeys.Dequeue();
                if (_recentKeys.Count == record.Count &&
                    await Task.Run(() => SequenceGate.Matches(record, _recentKeys.ToArray())))
                {
                    if (_rekeyRequested) StartSetup();
                    else await OpenChatAsync();
                    return;
                }
            }
            HandleClear(key);
        }
        catch (Exception ex) { await DisplayAlertAsync("Calculator", ex.Message, "OK"); }
        finally { _buttonLock.Release(); }
    }

    private void HandleClear(string key)
    {
        _clearTaps = key == "C" ? _clearTaps + 1 : 0;
        if (_clearTaps < 5) return;
        _clearTaps = 0;
        if (_sequenceRecord is null) { StartSetup(); return; }
        _rekeyRequested = true;
        _recentKeys.Clear();
        _engine.Press("C");
        RefreshDisplay();
    }

    private void StartSetup()
    {
        _rekeyRequested = false;
        _setupStage = SetupStage.First;
        _recording.Clear(); _firstSequence.Clear(); _recentKeys.Clear(); _clearTaps = 0;
        CalculatorReadout.IsVisible = false;
        ChatHost.IsVisible = false;
        SetupHost.IsVisible = true;
        CalculatorRoot.RowDefinitions[1].Height = new GridLength(3, GridUnitType.Star);
        CalculatorRoot.RowDefinitions[3].Height = new GridLength(4, GridUnitType.Star);
        SetupTitle.Text = "Choose a key combination";
        SetupProgress.Text = "Tap 5–12 buttons, then Done";
    }

    private void RecordKey(string key)
    {
        if (_recording.Count == 12) return;
        _recording.Add(key);
        SetupProgress.Text = new string('●', _recording.Count) + $"  {_recording.Count}/12";
    }

    private async void FinishSequenceClicked(object? sender, EventArgs e)
    {
        if (_setupStage == SetupStage.None || _opening) return;
        if (_recording.Count < 5) { SetupProgress.Text = "Choose at least 5 buttons"; return; }
        if (_setupStage == SetupStage.First)
        {
            _firstSequence = [.. _recording]; _recording.Clear();
            _setupStage = SetupStage.Repeat;
            SetupTitle.Text = "Repeat the combination";
            SetupProgress.Text = "Tap the same buttons, then Done";
            return;
        }
        if (!_firstSequence.SequenceEqual(_recording))
        {
            _recording.Clear(); _firstSequence.Clear();
            _setupStage = SetupStage.First;
            SetupTitle.Text = "Try again";
            SetupProgress.Text = "Combinations differed. Start over.";
            return;
        }
        _opening = true;
        try
        {
            _sequenceRecord = await SequenceGate.SaveAsync(_recording);
            CancelSetup();
        }
        catch (Exception ex) { SetupProgress.Text = "Could not save: " + ex.Message; return; }
        finally { _opening = false; }
        await OpenChatAsync();
    }

    private void CancelSequenceClicked(object? sender, EventArgs e) => CancelSetup();

    private void CancelSetup()
    {
        _setupStage = SetupStage.None;
        _recording.Clear(); _firstSequence.Clear();
        SetupHost.IsVisible = false;
        CalculatorReadout.IsVisible = true;
        CalculatorRoot.RowDefinitions[1].Height = new GridLength(2, GridUnitType.Star);
        CalculatorRoot.RowDefinitions[3].Height = new GridLength(5, GridUnitType.Star);
        _engine.Press("C");
        RefreshDisplay();
    }

    private async Task OpenChatAsync()
    {
        if (_opening || _chatOpen) return;
        _opening = true;
        try
        {
            var url = await BackendLauncher.OpenUrlAsync("desktop");
            if (_chatView is null)
            {
                _chatView = new WebView();
                _chatView.Navigating += (_, args) =>
                {
                    if (!args.Url.EndsWith("/native-close", StringComparison.Ordinal)) return;
                    args.Cancel = true;
                    HideChat();
                };
                ChatHost.Children.Add(_chatView);
            }
            _chatView.Source = url;
            _chatOpen = true;
            ChatHost.IsVisible = true;
            CalculatorReadout.IsVisible = false;
            SetupHost.IsVisible = false;
            CalculatorRoot.RowDefinitions[1].Height = new GridLength(3, GridUnitType.Star);
            CalculatorRoot.RowDefinitions[3].Height = new GridLength(4, GridUnitType.Star);
        }
        finally { _opening = false; }
    }

    private void HideChat()
    {
        _chatOpen = false;
        if (_chatView is not null) _chatView.Source = "about:blank";
        ChatHost.IsVisible = false;
        CalculatorReadout.IsVisible = true;
        CalculatorRoot.RowDefinitions[1].Height = new GridLength(2, GridUnitType.Star);
        CalculatorRoot.RowDefinitions[3].Height = new GridLength(5, GridUnitType.Star);
        _engine.Press("C"); _recentKeys.Clear(); _clearTaps = 0;
        RefreshDisplay();
    }

    private void RefreshDisplay()
    {
        DisplayLabel.Text = _engine.Display;
        DisplayLabel.FontSize = _engine.Display.Length > 14 ? 38 : _engine.Display.Length > 10 ? 52 : 72;
        ExpressionLabel.Text = _rekeyRequested ? "Enter current combination" : _engine.Expression;
    }

    private async void HistoryClicked(object? sender, EventArgs e)
    {
        if (_chatOpen || _setupStage != SetupStage.None) return;
        if (_engine.History.Count == 0) await DisplayAlertAsync("History", "There is no history yet.", "OK");
        else await DisplayActionSheetAsync("History", "Close", null, _engine.History.ToArray());
    }
    private async void MemoryViewClicked(object? sender, EventArgs e)
    {
        if (!_chatOpen && _setupStage == SetupStage.None)
            await DisplayAlertAsync("Memory", _engine.MemoryDisplay, "OK");
    }
    private async void MenuClicked(object? sender, EventArgs e)
    {
        if (!_chatOpen && _setupStage == SetupStage.None)
            await DisplayActionSheetAsync("Calculator", "Close", null, "Standard");
    }
}
