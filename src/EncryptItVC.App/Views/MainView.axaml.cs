using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using EncryptItVC.App.ViewModels;

namespace EncryptItVC.App.Views;

public partial class MainView : UserControl
{
    private const double NarrowBelow = 760;
    private MainViewModel? _vm;

    public MainView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyLayout(e.NewSize.Width);
        DataContextChanged += OnDataContextChanged;

        // hold-to-talk: handledEventsToo because Button marks pointer events as handled
        var ptt = this.FindControl<Button>("PttButton")!;
        ptt.AddHandler(PointerPressedEvent, (_, _) => _vm?.SetPushToTalkHeld(true), handledEventsToo: true);
        ptt.AddHandler(PointerReleasedEvent, (_, _) => _vm?.SetPushToTalkHeld(false), handledEventsToo: true);
        ptt.AddHandler(PointerCaptureLostEvent, (_, _) => _vm?.SetPushToTalkHeld(false), handledEventsToo: true);

        // desktop convenience: hold Space to talk when not typing
        KeyDown += (_, e) => { if (IsPttKey(e)) { _vm?.SetPushToTalkHeld(true); e.Handled = true; } };
        KeyUp += (_, e) => { if (e.Key == Key.Space) _vm?.SetPushToTalkHeld(false); };
    }

    private bool IsPttKey(KeyEventArgs e) =>
        e.Key == Key.Space && _vm is { PushToTalk: true } && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null) _vm.Messages.CollectionChanged -= OnMessagesChanged;
        _vm = DataContext as MainViewModel;
        if (_vm != null) _vm.Messages.CollectionChanged += OnMessagesChanged;
        ApplyLayout(Bounds.Width);
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() => this.FindControl<ScrollViewer>("ChatScroll")?.ScrollToEnd(), DispatcherPriority.Background);

    private void ApplyLayout(double width)
    {
        if (_vm == null || width <= 0) return;
        var narrow = width < NarrowBelow;
        _vm.IsNarrow = narrow;
        var grid = this.FindControl<Grid>("ContentGrid")!;
        var chat = this.FindControl<Border>("ChatPanel")!;
        grid.ColumnDefinitions = narrow
            ? new ColumnDefinitions("*")
            : new ColumnDefinitions("300,*");
        // in narrow mode sidebar and chat share the single column (only one is visible at a time)
        Grid.SetColumn(chat, narrow ? 0 : 1);
        if (grid.Children.FirstOrDefault(c => c is UniformGrid) is { } side) Grid.SetColumn(side, 0);
    }
}
