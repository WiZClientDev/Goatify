using System.Windows;
using System.Windows.Controls;
using Goatify.Infrastructure;
using Goatify.ViewModels;

namespace Goatify.Views;

public partial class SettingsView : UserControl
{
    private readonly SettingsViewModel? _viewModel;

    public SettingsView()
    {
        InitializeComponent();

        var services = (Application.Current as App)?.Services;
        if (services != null)
        {
            _viewModel = new SettingsViewModel(services);
            DataContext = _viewModel;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null) return;
        try
        {
            await _viewModel.OnViewLoadedAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Settings view failed to load", ex);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel?.OnViewUnloaded();
    }
}
