using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace EncryptItVC.App.ViewModels;

/// <summary>Base for modal overlays. Dialogs are in-view overlays (not windows) so they also work on Android.</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> Completion => _done.Task;
    public abstract string Title { get; }

    [ObservableProperty] private string? _error;

    protected void Finish(bool accepted) => _done.TrySetResult(accepted);

    [RelayCommand] public virtual void Cancel() => Finish(false);
}

public sealed partial class MessageDialogViewModel : DialogViewModel
{
    private readonly string _title;
    public MessageDialogViewModel(string title, string message, string accept = "OK", string? cancel = null)
    {
        _title = title; Message = message; AcceptText = accept; CancelText = cancel;
    }
    public override string Title => _title;
    public string Message { get; }
    public string AcceptText { get; }
    public string? CancelText { get; }
    public bool HasCancel => CancelText != null;
    [RelayCommand] private void Accept() => Finish(true);
}

public sealed partial class TrustCertificateViewModel : DialogViewModel
{
    public TrustCertificateViewModel(string host, int port, string fingerprint, bool changed)
    {
        Host = $"{host}:{port}"; Changed = changed;
        Fingerprint = string.Join(' ', Enumerable.Range(0, fingerprint.Length / 4).Select(i => fingerprint.Substring(i * 4, 4)));
    }
    public override string Title => Changed ? "⚠ Server identity changed" : "Trust this server?";
    public string Host { get; }
    public string Fingerprint { get; }
    public bool Changed { get; }
    public string Explanation => Changed
        ? "The certificate of this server is DIFFERENT from the one you trusted before. This can happen after a server reinstall - or if someone is intercepting your connection. Only continue if you expect this."
        : "This server uses a self-signed certificate. Compare the fingerprint below with the one the server prints at startup. EncryptItVC remembers it and warns you if it ever changes.";
    public string AcceptText => Changed ? "Trust new certificate" : "Trust and connect";
    [RelayCommand] private void Accept() => Finish(true);
}

public sealed partial class PasswordPromptViewModel : DialogViewModel
{
    private readonly string _title;
    public PasswordPromptViewModel(string title, string prompt) { _title = title; Prompt = prompt; }
    public override string Title => _title;
    public string Prompt { get; }
    [ObservableProperty] private string _password = "";
    [RelayCommand] private void Accept() { if (Password.Length == 0) { Error = "Enter the password"; return; } Finish(true); }
}

public sealed partial class CreateChannelViewModel : DialogViewModel
{
    public override string Title => "New channel";
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private bool _isPrivate;
    [ObservableProperty] private string _password = "";
    [RelayCommand]
    private void Accept()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Error = "Enter a channel name"; return; }
        if (Name.Trim().Length > 32) { Error = "Name is too long (max 32)"; return; }
        if (IsPrivate && Password.Length == 0) { Error = "A private channel needs a password"; return; }
        Finish(true);
    }
}
