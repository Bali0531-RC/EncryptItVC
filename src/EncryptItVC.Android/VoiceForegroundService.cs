using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;

namespace EncryptItVC.Android;

/// <summary>
/// Keeps the process (and its microphone/network access) alive while voice chat is running with the app in the background.
/// Android 14+ requires a foreground service of type "microphone" for that.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public class VoiceForegroundService : Service
{
    public const string ChannelId = "voice";
    public const int NotificationId = 1;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            nm.CreateNotificationChannel(new NotificationChannel(ChannelId, "Voice chat", NotificationImportance.Low) { Description = "Shown while you are connected to a voice server" });

        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var notification = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle("EncryptItVC")!
            .SetContentText("Voice chat is active")!
            .SetSmallIcon(Resource.Drawable.ic_notification)!
            .SetOngoing(true)!
            .SetContentIntent(open)!
            .Build()!;

        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(NotificationId, notification, ForegroundService.TypeMicrophone);
        else
            StartForeground(NotificationId, notification);
        return StartCommandResult.Sticky;
    }
}
