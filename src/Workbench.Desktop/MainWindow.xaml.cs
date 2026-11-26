using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Workbench.Desktop;

public partial class MainWindow : Window
{
    private readonly WorkbenchViewModel viewModel = new();
    private ScrollViewer? outputScroll;
    private bool followOutput = true;
    private bool scrollScheduled;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = viewModel;
        ((INotifyCollectionChanged)viewModel.LogLines).CollectionChanged += OnLogChanged;
        viewModel.PropertyChanged += OnViewModelChanged;
        Loaded += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(viewModel.ProjectDirectory))
                viewModel.OpenCommand.Execute(null);
        };
        Closed += (_, _) =>
        {
            ((INotifyCollectionChanged)viewModel.LogLines).CollectionChanged -= OnLogChanged;
            viewModel.PropertyChanged -= OnViewModelChanged;
            viewModel.Close();
        };
    }

    private void OutputScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        outputScroll = e.OriginalSource as ScrollViewer;
        if (e.VerticalChange != 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            followOutput = e.VerticalOffset >= e.ExtentHeight - e.ViewportHeight - 0.5;
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.Action != NotifyCollectionChangedAction.Add || !followOutput || scrollScheduled)
            return;
        scrollScheduled = true;
        Dispatcher.InvokeAsync(() =>
        {
            scrollScheduled = false;
            if (followOutput)
                outputScroll?.ScrollToBottom();
        }, DispatcherPriority.Loaded);
    }

    private void CommitPresetEdits(object sender, RoutedEventArgs e)
    {
        CacheVariablesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        EnvironmentVariablesGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkbenchViewModel.Status) &&
            AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            Dispatcher.InvokeAsync(() => UIElementAutomationPeer.CreatePeerForElement(StatusText)?
                .RaiseAutomationEvent(AutomationEvents.LiveRegionChanged), DispatcherPriority.Loaded);
        }
    }

    private void CanCopyOutput(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = OutputLog.SelectedItem is string;

    private void CopyOutput(object sender, ExecutedRoutedEventArgs e)
    {
        if (OutputLog.SelectedItem is string line)
            Clipboard.SetText(line);
    }
}
