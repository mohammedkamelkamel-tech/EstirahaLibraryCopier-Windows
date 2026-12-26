using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EstirahaLibraryCopier.App.ViewModels;
using EstirahaLibraryCopier.Core.Models;

namespace EstirahaLibraryCopier.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(Dispatcher);
        DataContext = _viewModel;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) => _viewModel.Dispose();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadAllCatalogAsync();
    }

    private async void ExplorerGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ExplorerGrid.SelectedItem is MediaItemViewModel item && item.IsContainer)
        {
            await _viewModel.OpenItemAsync(item);
        }
    }

    private async void SidebarLibrary_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox listBox && listBox.SelectedItem is MediaItemViewModel item)
        {
            await _viewModel.OpenItemAsync(item);
        }
    }

    private async void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is NavigationBreadcrumb crumb)
        {
            await _viewModel.NavigateToBreadcrumbAsync(crumb);
        }
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel.SearchCommand.CanExecute(null))
        {
            _viewModel.SearchCommand.Execute(null);
        }
    }

    private async void OpenProfileSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ProfileSettingsWindow(_viewModel, _viewModel.ActiveProfile)
        {
            Owner = this
        };

        if (dialog.ShowDialog() == true)
        {
            await _viewModel.LoadAllCatalogAsync();
        }
    }

    private void OpenPortalInspector_Click(object sender, RoutedEventArgs e)
    {
        var inspectorWindow = new PortalInspectorWindow(_viewModel, _viewModel.ActiveProfile)
        {
            Owner = this
        };
        inspectorWindow.Show();
    }
}
