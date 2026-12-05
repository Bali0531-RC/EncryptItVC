using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.App.ViewModels;

public sealed record DeviceChoice(string? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class SettingsViewModel : DialogViewModel
{
    private readonly ShellViewModel _shell;
    private readonly VoiceSettings _s;
    private IAudioCapture? _tester;
    private bool _loading = true;

    public SettingsViewModel(ShellViewModel shell)
    {
        _shell = shell; _s = shell.Client.VoiceSettings;
        var audio = shell.Platform.Audio;
        SupportsDeviceSelection = audio.SupportsDeviceSelection;
        Inputs = [new DeviceChoice(null, "System default"), .. SafeList(audio.GetInputDevices).Select(d => new DeviceChoice(d.Id, d.Name))];
        Outputs = [new DeviceChoice(null, "System default"), .. SafeList(audio.GetOutputDevices).Select(d => new DeviceChoice(d.Id, d.Name))];
        _selectedInput = Inputs.FirstOrDefault(d => d.Id == _s.InputDeviceId) ?? Inputs[0];
        _selectedOutput = Outputs.FirstOrDefault(d => d.Id == _s.OutputDeviceId) ?? Outputs[0];
        _inputGainPercent = (int)Math.Round(_s.InputGain * 100);
        _masterVolumePercent = (int)Math.Round(_s.MasterVolume * 100);
        _gateDb = _s.GateThresholdDb;
        _pushToTalk = _s.PushToTalk;
        _speakerphone = _s.Speakerphone;
        _loading = false;

        shell.Client.InputLevel += OnLevel;
        if (shell.Client.Voice?.IsRunning != true) StartTester();
    }

    private static IReadOnlyList<AudioDevice> SafeList(Func<IReadOnlyList<AudioDevice>> f)
    {
        try { return f(); } catch { return Array.Empty<AudioDevice>(); }
    }

    public override string Title => "Audio settings";
    public bool SupportsDeviceSelection { get; }
    public IReadOnlyList<DeviceChoice> Inputs { get; }
    public IReadOnlyList<DeviceChoice> Outputs { get; }

    [ObservableProperty] private DeviceChoice _selectedInput;
    [ObservableProperty] private DeviceChoice _selectedOutput;
    [ObservableProperty] private int _inputGainPercent;
    [ObservableProperty] private int _masterVolumePercent;
    [ObservableProperty] private float _gateDb;
    [ObservableProperty] private bool _pushToTalk;
    [ObservableProperty] private bool _speakerphone;
    public bool ShowSpeakerphone => _shell.Platform.IsMobile;
    [ObservableProperty] private double _level;

    public string GateText => $"{GateDb:0} dB";
    public double GateMeterPosition => Math.Clamp((GateDb + 60) / 60.0, 0, 1);

    partial void OnSelectedInputChanged(DeviceChoice value)
    {
        if (_loading) return;
        _s.InputDeviceId = value.Id;
        RestartAudio();
    }

    partial void OnSelectedOutputChanged(DeviceChoice value)
    {
        if (_loading) return;
        _s.OutputDeviceId = value.Id;
        RestartAudio();
    }

    partial void OnInputGainPercentChanged(int value) { if (!_loading) _s.InputGain = value / 100f; }
    partial void OnMasterVolumePercentChanged(int value) { if (_loading) return; _s.MasterVolume = value / 100f; _shell.Client.Voice?.ApplySettings(); }
    partial void OnGateDbChanged(float value) { if (!_loading) _s.GateThresholdDb = value; OnPropertyChanged(nameof(GateText)); OnPropertyChanged(nameof(GateMeterPosition)); }
    partial void OnPushToTalkChanged(bool value) { if (!_loading) _s.PushToTalk = value; }
    partial void OnSpeakerphoneChanged(bool value) { if (_loading) return; _s.Speakerphone = value; _shell.Platform.VoiceHooks?.OnSettingsChanged(_s); }

    private void OnLevel(float l) => Dispatcher.UIThread.Post(() => Level = l);

    private void RestartAudio()
    {
        if (_shell.Client.Voice?.IsRunning == true) _shell.Client.Voice.StartAudio();
        else { StopTester(); StartTester(); }
    }

    private void StartTester()
    {
        try
        {
            _tester = _shell.Platform.Audio.CreateCapture(_s.InputDeviceId, frame =>
            {
                var l = AudioLevel.Compute(frame, _s.InputGain, out _);
                OnLevel(l);
            });
            _tester.Start();
        }
        catch (Exception ex) { Error = "Cannot open the microphone: " + ex.Message; _tester = null; }
    }

    private void StopTester()
    {
        try { _tester?.Stop(); _tester?.Dispose(); } catch { }
        _tester = null;
    }

    [RelayCommand]
    private async Task TestSpeakers()
    {
        try
        {
            using var playback = _shell.Platform.Audio.CreatePlayback(_s.OutputDeviceId, new ToneSource());
            playback.Start();
            await Task.Delay(1000);
            playback.Stop();
        }
        catch (Exception ex) { Error = "Cannot open the speakers: " + ex.Message; }
    }

    [RelayCommand]
    private void Done()
    {
        _shell.Client.Voice?.ApplySettings();
        _shell.Store.Save();
        _shell.Client.InputLevel -= OnLevel;
        StopTester();
        Finish(true);
    }

    public override void Cancel() => Done();
}
