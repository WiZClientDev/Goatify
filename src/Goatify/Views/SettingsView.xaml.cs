using System.Windows;
using System.Windows.Controls;
using Goatify.Infrastructure;
using Goatify.ViewModels;

namespace Goatify.Views;

public partial class SettingsView : UserControl, IDisposable
{
    private readonly SettingsViewModel? _viewModel;
    private bool _loading;
    private bool _disposed;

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
            IsVisibleChanged += OnIsVisibleChanged;
        }
    }

    // Pages are kept alive but collapsed when hidden, so Unloaded may never fire for them.
    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel == null) return;
        if (IsVisible)
        {
            await LoadAsync();
        }
        else
        {
            _viewModel.OnViewUnloaded();
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_viewModel == null || _loading) return;
        _loading = true;
        try
        {
            await _viewModel.OnViewLoadedAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Settings view failed to load", ex);
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel?.OnViewUnloaded();
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _viewModel?.Dispose();
    }
}
