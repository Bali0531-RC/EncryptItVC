using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using EncryptItVC.App.Services;

namespace EncryptItVC.Android;

[Application]
public class Application : AvaloniaAndroidApplication<App.App>
{
    protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        PlatformServices.Current = new AndroidPlatform(this);
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }
}
