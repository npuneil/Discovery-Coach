using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using ZavaDiscoveryCoach.Crm;
using ZavaDiscoveryCoach.Runtime;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinRT.Interop;
using static ZavaDiscoveryCoach.Ui;

namespace ZavaDiscoveryCoach;

internal sealed class MainWindow : Window
{
    private readonly CoachRuntime _runtime;
    private readonly string _dataDirectory;
    private readonly ListBox _profiles = new() { SelectionMode = SelectionMode.Single, MaxHeight = 240 };
    private readonly ListBox _scenarios = new() { SelectionMode = SelectionMode.Single, MaxHeight = 180 };
    private readonly CheckBox _rehearsal = new() { Content = "Authored rehearsal / NOT AI", IsChecked = Program.Rehearsal };
    private readonly CheckBox _captions = new() { Content = "Spanish captions (extra local work)", IsChecked = false };
    private readonly CheckBox _sequential = new() { Content = "Sequential low-memory processing", IsChecked = true };
    private readonly CheckBox _audio = new() { Content = "Play synthetic call audio", IsChecked = false };
    private readonly CheckBox _prepare = new() { Content = "Allow model preparation / download", IsChecked = false };
    private readonly TextBox _reasoningModel = new() { Header = "Reasoning model ID override (optional)", PlaceholderText = "Use target recommendation" };
    private readonly TextBox _speechModel = new() { Header = "Speech model ID override (optional)", PlaceholderText = "Use target recommendation" };
    private readonly TextBox _modelCache = new() { Header = "Model cache path (optional)", PlaceholderText = "Independent runtime default" };
    private readonly TextBox _appData = new() { Header = "App data path (optional)", PlaceholderText = "Independent runtime default" };
    private readonly Button _load = Button("Load selected live models", "Models.Load", true);
    private readonly Button _play = Button("Play", "Coach.Play", true);
    private readonly Button _nextTurn = Button("Next turn", "Coach.Next");
    private readonly Button _stop = Button("Stop", "Coach.Stop");
    private readonly Button _reset = Button("Reset", "Coach.Reset");
    private readonly InfoBar _error = new() { IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Error };
    private readonly TextBlock _hardware = Text("Detecting the actual CPU, architecture and host RAM...", 13, false, Muted, "Hardware.Actual");
    private readonly TextBlock _providerInfo = Text("", 12, false, Muted, "Hardware.Providers");
    private readonly TextBlock _profileSummary = Text("", 13, false, Muted, "Target.ProfileSummary");
    private readonly TextBlock _sampleSummary = Text("", 13, false, Muted, "Coach.SampleSummary");
    private readonly TextBlock _recommendations = Text("", 13, false, Muted, "Models.Recommendations");
    private readonly TextBlock _runtimeState = Text("Rehearsal needs no models. Live mode requires an explicit load.", 13, false, Muted, "Models.State");
    private readonly TextBlock _mode = Text("", 12, true, Green, "Coach.Mode");
    private readonly TextBlock _progress = Text("Preparing synthetic samples...", 14, true, Muted, "Coach.Progress");
    private readonly TextBlock _coachState = Text("No conversation yet. Selection never starts playback.", 14, false, Muted, "Coach.State");
    private readonly TextBlock _permissionState = Text("PERMISSION OFF / not established. No introduction authorized.", 14, true, Amber, "Coach.Permission");
    private readonly StackPanel _turns = Stack(12), _analysis = Stack(12);
    private readonly TextBlock _metrics = Text("Actual timings appear after a processed turn. No benchmark or inference has run.", 13, false, Muted, "Coach.Metrics");
    private readonly TextBlock _pressure = Text("", 13, true, Amber, "Hardware.Pressure");
    private readonly CheckBox _useCrm = new() { Content = "Read mock Dynamics 365 via MCP", IsChecked = false };
    private readonly TextBlock _crmStatus = Text("", 13, true, Blue, "Crm.Status");
    private readonly TextBlock _crmBrief = Text(CrmView.Local.Prep, 14, false, null, "Crm.Brief");
    private readonly TextBlock _crmTrace = Text("", 12, false, Muted, "Crm.Trace");
    private CancellationTokenSource? _lookup;
    private readonly ScrollViewer _turnScroll;
    private readonly MediaPlayer _player = new() { AutoPlay = false };
    private CancellationTokenSource _session = new();
    private DeviceProfile? _profile;
    private CoachScenario? _scenario;
    private CoachScript? _script;
    private string? _loadedSignature;
    private int _generation, _index, _playRun;
    private bool _initializing = true, _busy, _loadingModels, _switching, _auto, _closed;

    public MainWindow()
    {
        Title = "Zava | Discovery Coach " + (Program.Smoke ? "(Smoke)" : Program.Rehearsal ? "(Rehearsal)" : "(Live)");
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var scale = GetDpiForWindow(WindowNative.GetWindowHandle(this)) / 96.0;
        var width = Math.Min((int)(1700 * scale), area.Width - 40);
        var height = Math.Min((int)(1080 * scale), area.Height - 40);
        AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        _dataDirectory = FindDataDirectory();
        _runtime = new CoachRuntime(_dataDirectory) { Rehearsal = Program.Rehearsal };
        var root = new Grid { Background = Ui.Page, RequestedTheme = ElementTheme.Light, RowSpacing = 10 };
        foreach (var size in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            root.RowDefinitions.Add(new() { Height = size });
        root.Children.Add(BuildHeader());
        var notice = Text("FICTIONAL ZAVA TRAINING / OPTIONAL LOCAL D365 MOCK / NO LIVE TENANT, MICROPHONE OR REFERRAL", 11, true, Muted);
        notice.Margin = new Thickness(24, 0, 24, 0);
        root.Children.Add(At(notice, 0, 1));
        var hardware = Stack(4);
        hardware.Margin = new Thickness(24, 0, 24, 0);
        hardware.Children.Add(_hardware); hardware.Children.Add(_providerInfo);
        root.Children.Add(At(hardware, 0, 2));
        AutomationProperties.SetAutomationId(_error, "DemoError");
        _error.Margin = new Thickness(24, 0, 24, 0);
        root.Children.Add(At(_error, 0, 3));

        var body = new Grid { ColumnSpacing = 18, Margin = new Thickness(24, 0, 24, 10) };
        body.ColumnDefinitions.Add(new() { Width = new GridLength(340) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1.15, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(Scroll(BuildConfiguration()));
        var conversation = new Grid { RowSpacing = 12 };
        conversation.RowDefinitions.Add(new() { Height = GridLength.Auto });
        conversation.RowDefinitions.Add(new() { Height = GridLength.Auto });
        conversation.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var top = Stack(8);
        top.Children.Add(Text("Listen before introducing.", 27, true));
        top.Children.Add(_mode); top.Children.Add(_progress);
        conversation.Children.Add(top);
        var actions = new Grid { ColumnSpacing = 6 };
        foreach (var button in new[] { _play, _nextTurn, _stop, _reset })
        {
            actions.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            actions.Children.Add(At(button, actions.ColumnDefinitions.Count - 1));
        }
        conversation.Children.Add(At(actions, 0, 1));
        _turnScroll = Scroll(_turns);
        conversation.Children.Add(At(_turnScroll, 0, 2));
        body.Children.Add(At(Card(conversation), 1));
        var banker = Stack(14);
        banker.Children.Add(Text("BANKER VIEW / HUMAN JUDGMENT", 11, true, Blue));
        banker.Children.Add(Text("Discover. Ask. Confirm.", 25, true));
        AutomationProperties.SetAutomationId(_useCrm, "Crm.Mock");
        var crm = Stack(6);
        crm.Children.Add(_useCrm); crm.Children.Add(_crmStatus); crm.Children.Add(_crmBrief); crm.Children.Add(_crmTrace);
        banker.Children.Add(Card(crm, 14));
        banker.Children.Add(_coachState); banker.Children.Add(_permissionState); banker.Children.Add(_analysis);
        banker.Children.Add(Text("ACTUAL LOCAL EXECUTION", 11, true, Blue));
        banker.Children.Add(_runtimeState); banker.Children.Add(_metrics); banker.Children.Add(_pressure);
        banker.Children.Add(Text("Rehearsal is authored, not AI. Live outputs may be withheld by source checks; errors never become authored AI claims. Product availability, eligibility, licensing and specialist routing require confirmation. Life insurance is not blanket insurance or bank-guaranteed cover. Estate, trust, legal and tax work requires qualified professionals. No compulsory bundling or credit decisions.", 12, false, Muted));
        body.Children.Add(At(Card(Scroll(banker)), 2));
        root.Children.Add(At(body, 0, 4));
        var footer = Text("IN-PROCESS .NET / FOUNDRY LOCAL 2.1 / DEVICE PROFILE = CONFIGURATION, NOT HARDWARE EMULATION / DEMO MARK, NOT OFFICIAL LOGO", 10, true, Muted);
        footer.Margin = new Thickness(24, 0, 24, 12);
        root.Children.Add(At(footer, 0, 5));
        Content = root;
        HookEvents();
        SetControls();
        Closed += async (_, _) =>
        {
            _closed = true; _lookup?.Cancel(); _session.Cancel(); StopAudio();
            try { await _runtime.DisposeAsync(); }
            catch (Exception e) { Program.Log(e.ToString()); }
            _player.Dispose(); _session.Dispose();
        };
        _ = InitializeAsync();
    }

    private Grid BuildHeader()
    {
        var grid = new Grid { Background = Ink, Padding = new Thickness(24, 15, 24, 15), ColumnSpacing = 18 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var mark = new Image { Width = 54, Height = 54, Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AppMark.png"))) };
        AutomationProperties.SetName(mark, "Discovery Coach demo monogram, not official Zava logo");
        grid.Children.Add(mark);
        var brand = Stack(3);
        brand.Children.Add(Text("ZAVA / DISCOVERY COACH", 24, true, White));
        brand.Children.Add(Text("TWO-WAY RELATIONSHIP DISCOVERY / SALES REFERENCE ARCHITECTURE", 11, true, Lime));
        grid.Children.Add(At(brand, 1));
        return grid;
    }

    private StackPanel BuildConfiguration()
    {
        AutomationProperties.SetAutomationId(_profiles, "Target.Profile");
        AutomationProperties.SetName(_profiles, "Target device and RAM configuration");
        AutomationProperties.SetAutomationId(_scenarios, "Coach.Sample");
        AutomationProperties.SetName(_scenarios, "Synthetic discovery scenario");
        AutomationProperties.SetAutomationId(_rehearsal, "Models.Rehearsal");
        AutomationProperties.SetAutomationId(_captions, "Coach.Captions");
        AutomationProperties.SetAutomationId(_sequential, "Models.Sequential");
        AutomationProperties.SetAutomationId(_audio, "Coach.Audio");
        AutomationProperties.SetAutomationId(_prepare, "Models.Prepare");
        AutomationProperties.SetAutomationId(_reasoningModel, "Models.ReasoningOverride");
        AutomationProperties.SetAutomationId(_speechModel, "Models.SpeechOverride");
        var page = Stack(16);
        var target = Stack(10);
        target.Children.Add(Text("01 / DEVICE TARGET", 11, true, Blue));
        target.Children.Add(_profiles); target.Children.Add(_profileSummary);
        target.Children.Add(_rehearsal);
        page.Children.Add(Card(target, 18));
        var scenario = Stack(10);
        scenario.Children.Add(Text("02 / SYNTHETIC CONVERSATION", 11, true, Blue));
        scenario.Children.Add(_scenarios); scenario.Children.Add(_sampleSummary);
        page.Children.Add(Card(scenario, 18));
        var models = Stack(10);
        models.Children.Add(Text("03 / EXPLICIT MODEL CONFIGURATION", 11, true, Blue));
        models.Children.Add(_recommendations); models.Children.Add(_sequential);
        models.Children.Add(_captions); models.Children.Add(_audio);
        var advanced = Stack(10);
        advanced.Children.Add(Text("Optional overrides are explicit selections, never silent fallback. Qwen 0.5B + Whisper tiny is an experimental low-memory option, not the recommended default or a consent authority. Confirm exact catalog IDs before preparing. Human review remains mandatory for every model.", 12, false, Muted));
        advanced.Children.Add(_reasoningModel); advanced.Children.Add(_speechModel);
        advanced.Children.Add(_modelCache); advanced.Children.Add(_appData);
        models.Children.Add(new Expander { Header = "Explicit model / cache overrides", Content = advanced,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch });
        models.Children.Add(_prepare); models.Children.Add(_load);
        models.Children.Add(Text("Live mode loads only the selected prepared models. Preparation/download requires this separate opt-in and may access the model catalog. No network service or Python backend is used by this app.", 12, false, Muted));
        page.Children.Add(Card(models, 18));
        return page;
    }

    private void HookEvents()
    {
        _profiles.SelectionChanged += async (_, _) =>
        {
            if (_initializing) return;
            _profile = (_profiles.SelectedItem as ListBoxItem)?.Tag as DeviceProfile;
            _loadedSignature = null;
            _reasoningModel.Text = _speechModel.Text = "";
            _captions.IsChecked = _profile?.CaptionsDefault ?? false;
            _sequential.IsChecked = _profile?.SequentialRecommended ?? true;
            DescribeSelection();
            await ResetSessionAsync();
        };
        _scenarios.SelectionChanged += async (_, _) =>
        {
            if (_initializing) return;
            _scenario = (_scenarios.SelectedItem as ListBoxItem)?.Tag as CoachScenario;
            _script = _scenario is null ? null : _runtime.GetScript(_scenario.Id);
            DescribeSelection();
            await ResetSessionAsync();
        };
        _rehearsal.Checked += async (_, _) => await ChangeModeAsync();
        _rehearsal.Unchecked += async (_, _) => await ChangeModeAsync();
        _load.Click += async (_, _) => await LoadModelsAsync();
        _nextTurn.Click += async (_, _) => await NextAsync();
        _play.Click += async (_, _) => await PlayAsync();
        _stop.Click += async (_, _) => await ResetSessionAsync();
        _reset.Click += async (_, _) => await ResetSessionAsync();
        _audio.Unchecked += (_, _) => StopAudio();
        _useCrm.Checked += async (_, _) => await ChangeCrmAsync();
        _useCrm.Unchecked += async (_, _) => await ChangeCrmAsync();
        foreach (var field in new[] { _reasoningModel, _speechModel, _modelCache, _appData })
            field.TextChanged += (_, _) => SetControls();
    }

    private async Task InitializeAsync()
    {
        try
        {
            var hardware = await _runtime.DetectHardwareAsync();
            if (_closed) return;
            PaintHardware();
            foreach (var profile in _runtime.Profiles)
            {
                var compatible = IsCompatible(profile);
                var item = new ListBoxItem { Content = profile.Title + (compatible ? "" : " / rehearsal only"), Tag = profile };
                AutomationProperties.SetAutomationId(item, "Target.Profile." + profile.Id);
                AutomationProperties.SetName(item, profile.Title);
                AutomationProperties.SetHelpText(item, $"{profile.Compatibility} Requires {profile.RequiredArchitecture} / {profile.RequiredProvider}. Target configuration is not hardware emulation.");
                _profiles.Items.Add(item);
            }
            foreach (var scenario in _runtime.Scenarios)
            {
                var item = new ListBoxItem { Content = scenario.Title, Tag = scenario };
                AutomationProperties.SetAutomationId(item, "Coach.Sample." + scenario.Id);
                AutomationProperties.SetName(item, scenario.Title);
                _scenarios.Items.Add(item);
            }
            var suggested = Program.Profile ?? DevicePlans.Recommended(hardware)?.Id ?? _runtime.Profiles.First().Id;
            _profiles.SelectedItem = _profiles.Items.Cast<ListBoxItem>().FirstOrDefault(item =>
                item.IsEnabled && item.Tag is DeviceProfile profile && profile.Id == suggested);
            var invalidRequestedProfile = _profiles.SelectedItem is null && Program.Profile is not null;
            if (_profiles.SelectedItem is null && !invalidRequestedProfile)
                _profiles.SelectedItem = _profiles.Items.Cast<ListBoxItem>().FirstOrDefault(item => item.IsEnabled);
            _scenarios.SelectedIndex = _scenarios.Items.Count > 0 ? 0 : -1;
            _profile = (_profiles.SelectedItem as ListBoxItem)?.Tag as DeviceProfile;
            _scenario = (_scenarios.SelectedItem as ListBoxItem)?.Tag as CoachScenario;
            _script = _scenario is null ? null : _runtime.GetScript(_scenario.Id);
            _sequential.IsChecked = _profile?.SequentialRecommended ?? true;
            _captions.IsChecked = _profile?.CaptionsDefault ?? false;
            _initializing = false;
            DescribeSelection();
            await ResetSessionAsync();
            if (invalidRequestedProfile)
                ShowError($"Unknown target '{Program.Profile}'. No model fallback was chosen.");
        }
        catch (Exception e) { _initializing = false; ShowError("Initialization failed: " + e.Message); }
        SetControls();
    }

    private bool IsCompatible(DeviceProfile profile) => DevicePlans.Incompatibility(profile, _runtime.Hardware) is null;

    private void DescribeSelection()
    {
        if (_profile is { } profile)
        {
            _profileSummary.Text = $"{profile.Title} / {profile.RamGb} GB target / {profile.TranscriptWindow}-turn bounded window\nTarget profile is configuration, not hardware emulation.\n{DevicePlans.Incompatibility(profile, _runtime.Hardware) ?? profile.Compatibility}";
            _recommendations.Text = $"Reasoning: {profile.ReasoningModelId}\nSpeech: {profile.SpeechModelId}\nTotal context: {profile.ContextLimitTokens:N0} tokens. Actual host memory and model bounds are checked before inference; no silent fallback.";
        }
        if (_scenario is { } scenario)
            _sampleSummary.Text = $"{scenario.Direction.Replace("_", " ")} / {scenario.TurnCount} turns\n{scenario.Summary}\nTopics: {string.Join(", ", scenario.Topics)}";
        _mode.Text = _rehearsal.IsChecked == true ? "REHEARSAL / AUTHORED EXAMPLES, NOT AI" : "LIVE MODE / EXPLICIT PREPARED MODELS REQUIRED";
    }

    private async Task ChangeModeAsync()
    {
        if (_initializing) return;
        _loadedSignature = null;
        DescribeSelection();
        await ResetSessionAsync();
        _runtime.Rehearsal = _rehearsal.IsChecked == true;
        SetControls();
    }

    private async Task ResetSessionAsync()
    {
        _generation++; _playRun++; _auto = false;
        _session.Cancel(); _session.Dispose(); _session = new CancellationTokenSource();
        StopAudio(); _busy = _loadingModels = false; _switching = true;
        ClearOutput(); SetControls();
        var generation = _generation;
        try
        {
            await _runtime.ResetAsync(_session.Token);
            if (!IsCurrent(generation)) return;
            _runtime.Rehearsal = _rehearsal.IsChecked == true;
            if (_runtime.Rehearsal && _profile is { } profile)
            {
                var state = await _runtime.LoadAsync(new LoadOptions { ProfileId = profile.Id, Prepare = false,
                    Sequential = _sequential.IsChecked == true }, _session.Token);
                if (IsCurrent(generation)) _runtimeState.Text = StateLine(state);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (IsCurrent(generation)) ShowError("Could not clear previous work: " + e.Message); }
        finally { if (IsCurrent(generation)) { _switching = false; SetControls(); } }
    }

    private void ClearOutput()
    {
        _lookup?.Cancel();
        _lookup = null;
        _useCrm.IsChecked = false;
        DisplayCrm(CrmView.Local);
        _index = 0; _turns.Children.Clear(); _analysis.Children.Clear();
        _coachState.Text = "No conversation yet. Selection never starts playback.";
        _permissionState.Text = "PERMISSION OFF / not established. No introduction authorized.";
        _metrics.Text = "Actual timings appear after a processed turn. No inference or performance measurement is claimed in rehearsal.";
        _pressure.Text = "";
        _error.IsOpen = false;
        _runtimeState.Text = _rehearsal.IsChecked == true ? "Authored rehearsal. Models are not required." : StateLine(_runtime.State);
    }

    private void DisplayCrm(CrmView view)
    {
        _crmStatus.Text = view.Card is null ? "Conversation only / 0 MCP tool calls in this view" :
            $"Mock D365 / {view.ToolCalls} read-only MCP tool call / {view.LookupMs:F0} ms including local startup";
        _crmBrief.Text = view.Card is { } card ? $"{card.AccountName} ({card.AccountId})\n{view.Prep}" : view.Prep;
        _crmTrace.Text = string.Join("\n", view.Trace);
    }

    private async Task ChangeCrmAsync()
    {
        _lookup?.Cancel();
        _lookup = null;
        if (_closed) return;
        DisplayCrm(CrmView.Local);
        if (_useCrm.IsChecked != true || _scenario is not { } scenario) return;
        using var request = new CancellationTokenSource();
        _lookup = request;
        _crmStatus.Text = "Reading this scenario from the local mock...";
        _crmBrief.Text = "";
        try
        {
            var view = await RelationshipLookup.ReadAsync(true, scenario.Id, request.Token);
            if (!_closed && _lookup == request) DisplayCrm(view);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (LookupFailure error)
        {
            if (!_closed && _lookup == request)
            {
                _crmStatus.Text = $"Mock read failed / {error.View.ToolCalls} tool calls attempted";
                _crmBrief.Text = error.Message + " Switch off and on to retry.";
                _crmTrace.Text = string.Join("\n", error.View.Trace);
            }
        }
        finally { if (_lookup == request) _lookup = null; }
    }

    private string ConfigurationSignature() => string.Join("|", _profile?.Id, _reasoningModel.Text, _speechModel.Text, _modelCache.Text, _appData.Text);

    private async Task LoadModelsAsync()
    {
        if (_profile is not { } profile || !IsCompatible(profile) || _rehearsal.IsChecked == true) return;
        var previousGeneration = _generation;
        await ResetSessionAsync();
        if (_closed || _switching || _profile?.Id != profile.Id || _generation != previousGeneration + 1) return;
        _runtime.Rehearsal = false;
        var signature = ConfigurationSignature();
        var generation = _generation;
        _loadingModels = true; _loadedSignature = null; SetControls();
        _runtimeState.Text = "Loading explicitly selected models. No silent fallback or authored live replacement.";
        try
        {
            var state = await _runtime.LoadAsync(new LoadOptions { ProfileId = profile.Id, Prepare = _prepare.IsChecked == true,
                Sequential = _sequential.IsChecked == true, ReasoningModelId = Optional(_reasoningModel.Text), SpeechModelId = Optional(_speechModel.Text),
                ModelCachePath = Optional(_modelCache.Text), AppDataPath = Optional(_appData.Text) }, _session.Token);
            if (!IsCurrent(generation)) return;
            PaintHardware();
            _runtimeState.Text = StateLine(state);
            if (!state.Ready || state.Error is not null) throw new InvalidOperationException(state.Error ?? state.Note);
            _loadedSignature = signature;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (IsCurrent(generation)) ShowError("Model load failed; no fallback was used. " + e.Message); }
        finally { if (IsCurrent(generation)) { _loadingModels = false; SetControls(); } }
    }

    private async Task PlayAsync()
    {
        if (_auto) { _auto = false; SetControls(); return; }
        if (!CanRun()) return;
        _auto = true; var run = ++_playRun;
        SetControls();
        while (_auto && run == _playRun && !_closed && _script is { } script && _index < script.Turns.Count)
        {
            await NextAsync();
            if (_auto && run == _playRun) await Task.Delay(250);
        }
        if (run == _playRun) _auto = false;
        SetControls();
    }

    private async Task NextAsync()
    {
        if (!CanRun() || _script is not { } script || _scenario is not { } scenario || _busy) return;
        var generation = _generation; var index = _index;
        var token = _session.Token; var rehearsal = _rehearsal.IsChecked == true;
        _runtime.Rehearsal = rehearsal;
        _busy = true; SetControls();
        var body = Stack(7);
        var turn = script.Turns[index];
        body.Children.Add(Text(turn.SpeakerLabel, 12, true, Blue));
        var text = Text(rehearsal ? "Loading authored synthetic turn, NOT AI..." : "Processing this synthetic turn locally...", 17, false, Muted, $"Coach.Turn.{index}");
        body.Children.Add(text);
        var card = Card(body, 16); _turns.Children.Add(card);
        try
        {
            var audio = PlayAudioAsync(script, turn, token);
            var result = await _runtime.ProcessTurnAsync(scenario.Id, index, _captions.IsChecked == true, _sequential.IsChecked == true, token);
            await audio;
            if (!IsCurrent(generation)) return;
            if (result.ScenarioId != scenario.Id || result.Index != index) throw new InvalidOperationException("The runtime returned another sample's turn; output was discarded.");
            _index++;
            text.Text = result.Transcript; text.Foreground = Ink;
            var authored = rehearsal || result.Source.Contains("authored", StringComparison.OrdinalIgnoreCase) || result.Source.Contains("rehearsal", StringComparison.OrdinalIgnoreCase);
            body.Children.Add(Text(authored ? "AUTHORED / NOT AI" : "LIVE LOCAL INFERENCE / HUMAN REVIEW REQUIRED", 11, true, Green));
            if (!string.IsNullOrWhiteSpace(result.Caption)) body.Children.Add(Text("ES / " + result.Caption, 14, false, Muted, $"Coach.Caption.{index}"));
            RenderResult(result, authored);
            _turnScroll.UpdateLayout(); _turnScroll.ChangeView(null, _turnScroll.ScrollableHeight, null, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (IsCurrent(generation))
            {
                _turns.Children.Remove(card); _auto = false; StopAudio();
                ShowError("Turn processing failed. No authored live fallback was used. " + e.Message);
            }
        }
        finally { if (IsCurrent(generation)) { _busy = false; SetControls(); } }
    }

    private void RenderResult(CoachTurnResult result, bool authored)
    {
        _analysis.Children.Clear();
        _coachState.Text = result.Blocked ? "Suggestion withheld by source / safety checks." : "Review the spoken evidence before taking any action.";
        if (!result.Blocked && result.Analysis is { } analysis)
        {
            _analysis.Children.Add(Text("SOURCE-DERIVED CLIENT NEED / DETERMINISTIC", 11, true, Blue));
            _analysis.Children.Add(Text(analysis.Need, 16, false, null, "Coach.Need"));
            _analysis.Children.Add(Text(!authored && !result.BridgePermission
                ? "DRAFT / OBTAIN PERMISSION BEFORE CHANGING TOPICS" : "ASK NEXT / HUMAN REVIEW", 11, true, Blue));
            _analysis.Children.Add(Text(analysis.NextQuestion, 21, true, Green, "Coach.NextQuestion"));
            _analysis.Children.Add(Text(analysis.Tip, 14));
            _analysis.Children.Add(Text("Still open: " + string.Join("; ", analysis.OpenItems), 13, false, Muted));
        }
        _permissionState.Text = result.Blocked ? "PERMISSION OFF / not established by accepted source checks. Model output is not consent."
            : $"DETERMINISTIC SOURCE CHECKS\nExploration permission in training evidence: {result.BridgePermission}\nSeparate introduction permission in training evidence: {result.IntroductionPermission}\nHuman confirmation required; neither sends an introduction.";
        _analysis.Children.Add(Text("DETERMINISTIC EVIDENCE / SOURCE IDS", 11, true, Blue));
        _analysis.Children.Add(Text(result.Blocked ? "No accepted source IDs for this withheld suggestion."
            : result.EvidenceIds.Count == 0 ? "No supporting source IDs yet." : string.Join(", ", result.EvidenceIds), 14, false, null, "Coach.Evidence"));
        foreach (var signal in result.Signals) _analysis.Children.Add(Text($"{signal.SourceId} / {signal.Label}", 13, false, Muted));
        _analysis.Children.Add(Text(result.Blocked ? "Specialist confirmation required; no introduction authorized."
            : "Specialist category (confirmation required): " + result.Specialist, 15, true, null, "Coach.Specialist"));
        foreach (var check in result.Checks) _analysis.Children.Add(Text((check.Passed ? "PASS / " : "WITHHELD / ") + check.Label, 12, false, check.Passed ? Green : Amber));
        _analysis.Children.Add(Text(result.Note, 12, false, Muted));
        var metrics = result.Metrics;
        _metrics.Text = authored ? "AUTHORED / NOT AI. No inference or performance measurement."
            : $"STT: {Ms(metrics.AsrMs)} / Reasoning: {Ms(metrics.ReasoningMs)} / Captions: {Ms(metrics.CaptionMs)}\nLoad: {Ms(metrics.LoadMs)} / End-to-end: {Ms(metrics.ElapsedMs)}\nTTFT: {Ms(metrics.FirstTextMs)} / Output tokens: {metrics.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}\n{metrics.Model} / {metrics.Provider} / {metrics.Device}\nProcess working set: {Memory(metrics.WorkingSetBytes)} / Private: {Memory(metrics.PrivateBytes)}\nPeak process RAM: {Memory(Process.GetCurrentProcess().PeakWorkingSet64)} (not VRAM)\nHost RAM available: {metrics.AvailableRamGb:F2} GB";
        var available = metrics.AvailableRamGb > 0 ? metrics.AvailableRamGb : _runtime.Hardware.AvailableRamGb;
        _pressure.Text = available <= 0 ? "Available host RAM was not reported. Check operating-system memory pressure before live use."
            : available < 3 ? $"MEMORY PRESSURE / {available:F2} GB available. Stop the call, close other workloads, or explicitly choose a smaller prepared model. No automatic fallback."
            : _profile?.RamGb <= 16 ? "16 GB target: keep captions optional and use sequential processing. Target selection does not impose a physical RAM limit." : "";
        _runtimeState.Text = StateLine(_runtime.State);
        PaintHardware();
    }

    private void PaintHardware()
    {
        var hardware = _runtime.Hardware;
        string installed = hardware.InstalledRamGb is { } gib ? $"{gib:F0} GiB installed" : "installed capacity unknown";
        _hardware.Text = $"ACTUAL DEVICE / {hardware.CpuName} / process {hardware.Architecture} / OS {RuntimeInformation.OSArchitecture} / {installed} / {hardware.TotalRamGb:F2} GiB host RAM / {hardware.AvailableRamGb:F2} GiB available";
        _providerInfo.Text = $"NVIDIA detected: {hardware.NvidiaDetected} / CUDA registered: {hardware.CudaRegistered} / Runtime providers: {string.Join(", ", hardware.RegisteredProviders)}\n{hardware.Note}";
    }

    private bool IsCurrent(int generation) => !_closed && generation == _generation;
    private bool CanRun() => !_initializing && !_closed && !_switching && !_loadingModels && _profile is not null && _script is { } script && _index < script.Turns.Count
        && (_rehearsal.IsChecked == true || IsCompatible(_profile) && _runtime.State.Ready && _loadedSignature == ConfigurationSignature());

    private void SetControls()
    {
        if (_closed) return;
        var ready = CanRun();
        _play.Content = _auto ? "Pause" : "Play";
        _play.IsEnabled = ready && (!_busy || _auto);
        _nextTurn.IsEnabled = ready && !_busy && !_auto;
        _stop.IsEnabled = !_initializing && (_busy || _loadingModels || _index > 0 || _auto);
        _reset.IsEnabled = !_initializing && !_switching && _script is not null;
        _profiles.IsEnabled = _scenarios.IsEnabled = !_initializing;
        _useCrm.IsEnabled = !_initializing && !_switching && _scenario is not null;
        _load.IsEnabled = !_initializing && !_busy && !_switching && !_loadingModels && !_auto && _profile is not null && IsCompatible(_profile) && _rehearsal.IsChecked != true;
        foreach (var control in new Control[] { _captions, _sequential, _audio, _prepare, _reasoningModel, _speechModel, _modelCache, _appData })
            control.IsEnabled = !_busy && !_loadingModels && !_auto;
        _progress.Text = _initializing ? "Preparing synthetic samples..." : _switching ? "Canceling previous work..."
            : _script is null ? "Choose a synthetic sample." : $"{_index} of {_script.Turns.Count} turns heard";
    }

    private async Task PlayAudioAsync(CoachScript script, CoachTurn turn, CancellationToken token)
    {
        if (_audio.IsChecked != true) return;
        var root = Path.GetFullPath(_dataDirectory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, script.Folder, turn.File));
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) throw new IOException("Synthetic call audio is missing or outside the data folder.");
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TypedEventHandler<MediaPlayer, object> done = (_, _) => ended.TrySetResult();
        TypedEventHandler<MediaPlayer, MediaPlayerFailedEventArgs> failed = (_, _) => ended.TrySetResult();
        _player.MediaEnded += done; _player.MediaFailed += failed;
        try
        {
            _player.Source = MediaSource.CreateFromUri(new Uri(path)); _player.Play();
            await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(turn.Seconds + 2), token));
        }
        finally { _player.MediaEnded -= done; _player.MediaFailed -= failed; }
    }

    private void StopAudio()
    {
        try { _player.Pause(); _player.Source = null; }
        catch (COMException e) { Program.Log(e.Message); }
    }

    public void ShowError(string message)
    {
        if (_closed) return;
        _error.Message = message; _error.IsOpen = true; Program.Log(message);
    }

    private static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string Ms(double? value) => value is { } ms ? ms.ToString("F0", CultureInfo.InvariantCulture) + " ms" : "n/a";
    private static string Memory(long? bytes) => bytes is { } value ? (value / 1048576d).ToString("F0", CultureInfo.InvariantCulture) + " MB" : "n/a";
    private static string StateLine(RuntimeState state) => $"{state.Status} / reasoning: {state.ReasoningModelId ?? "not loaded"} ({state.ReasoningProvider ?? "n/a"})\nspeech: {state.SpeechModelId ?? "not loaded"} ({state.SpeechProvider ?? "n/a"})\nApp-owned config limit: {state.ContextLimitTokens?.ToString(CultureInfo.InvariantCulture) ?? "not verified"} total tokens / {state.ContextConfigurations.Count} checksummed configurations. Config is not a measured memory guarantee.\n{state.Note}";
    private static string FindDataDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var data = Path.Combine(directory.FullName, "data", "call");
            if (File.Exists(Path.Combine(data, "script.json"))) return data;
        }
        return Path.Combine(AppContext.BaseDirectory, "data", "call");
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);
}
