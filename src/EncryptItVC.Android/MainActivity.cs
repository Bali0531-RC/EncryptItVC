using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using AndroidX.Core.Content;
using EncryptItVC.App.Services;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.Android;

[Activity(
    Label = "EncryptItVC",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize)]
public class MainActivity : AvaloniaMainActivity
{
    private const int PermissionRequestCode = 4711;
    internal static MainActivity? Current { get; private set; }
    private static TaskCompletionSource<bool>? _permissionTcs;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
    }

    protected override void OnDestroy()
    {
        if (Current == this) Current = null;
        base.OnDestroy();
    }

    internal static Task<bool> RequestMicrophoneAsync()
    {
        var activity = Current;
        if (activity == null) return Task.FromResult(false);
        var micGranted = ContextCompat.CheckSelfPermission(activity, Manifest.Permission.RecordAudio) == Permission.Granted;
        var needNotif = Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
                        ContextCompat.CheckSelfPermission(activity, Manifest.Permission.PostNotifications) != Permission.Granted;
        if (micGranted && !needNotif) return Task.FromResult(true);

        _permissionTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wanted = new List<string>();
        if (!micGranted) wanted.Add(Manifest.Permission.RecordAudio);
        if (needNotif) wanted.Add(Manifest.Permission.PostNotifications);
        activity.RunOnUiThread(() => activity.RequestPermissions(wanted.ToArray(), PermissionRequestCode));
        return _permissionTcs.Task.ContinueWith(_ =>
            ContextCompat.CheckSelfPermission(activity, Manifest.Permission.RecordAudio) == Permission.Granted);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PermissionRequestCode) _permissionTcs?.TrySetResult(true);
    }
}

/// <summary>Platform glue: audio backend, mic permission, foreground service and speaker routing.</summary>
internal sealed class AndroidPlatform(global::Android.Content.Context context) : IPlatformServices, IVoiceSessionHooks
{
    public IAudioBackend Audio { get; } = new AndroidAudioBackend();
    public IVoiceSessionHooks? VoiceHooks => this;
    public bool IsMobile => true;
    public string DataDirectory { get; } = context.FilesDir!.AbsolutePath;
    public Task<bool> RequestMicrophoneAsync() => MainActivity.RequestMicrophoneAsync();

    private AudioManager? Am => (AudioManager?)context.GetSystemService(Context.AudioService);

    public void OnVoiceSessionStarted(VoiceSettings settings)
    {
        try
        {
            if (Am is { } am) { am.Mode = Mode.InCommunication; SetSpeaker(am, settings.Speakerphone); }
            if (ContextCompat.CheckSelfPermission(context, Manifest.Permission.RecordAudio) == Permission.Granted)
            {
                var intent = new Intent(context, typeof(VoiceForegroundService));
                if (Build.VERSION.SdkInt >= BuildVersionCodes.O) context.StartForegroundService(intent); else context.StartService(intent);
            }
        }
        catch (Exception ex) { global::Android.Util.Log.Warn("EncryptItVC", $"voice session start hooks: {ex.Message}"); }
    }

    public void OnVoiceSessionStopped()
    {
        try
        {
            context.StopService(new Intent(context, typeof(VoiceForegroundService)));
            if (Am is { } am) { am.Mode = Mode.Normal; SetSpeaker(am, false); }
        }
        catch { }
    }

    public void OnSettingsChanged(VoiceSettings settings)
    {
        if (Am is { } am && am.Mode == Mode.InCommunication) SetSpeaker(am, settings.Speakerphone);
    }

    private static void SetSpeaker(AudioManager am, bool on)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.S)
        {
            if (!on) { am.ClearCommunicationDevice(); return; }
            var speaker = am.AvailableCommunicationDevices.FirstOrDefault(d => d.Type == AudioDeviceType.BuiltinSpeaker);
            if (speaker != null) am.SetCommunicationDevice(speaker);
        }
        else
        {
#pragma warning disable CA1422
            am.SpeakerphoneOn = on;
#pragma warning restore CA1422
        }
    }
}
