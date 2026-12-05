using Avalonia.Controls;
using Avalonia.Input;
using EncryptItVC.App.ViewModels;

namespace EncryptItVC.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && DataContext is ShellViewModel { Dialog: { } d })
            {
                d.Cancel();
                e.Handled = true;
            }
        };
    }
}
