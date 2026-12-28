using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using KookRecorder.App.ViewModels;

namespace KookRecorder.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _syncingPassword;
    private bool _isClosingCompleted;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel();
        DataContext = _viewModel;

        if (!string.IsNullOrEmpty(_viewModel.BotToken))
        {
            _syncingPassword = true;
            TokenPasswordBox.Password = _viewModel.BotToken;
            _syncingPassword = false;
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.TryAutoConnectOnStartupAsync();
    }

    private void TokenPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
            return;
        _viewModel.BotToken = TokenPasswordBox.Password;
    }

    private void ShowTokenCheck_Changed(object sender, RoutedEventArgs e)
    {
        bool showPlain = ShowTokenCheck.IsChecked == true;
        if (showPlain)
        {
            TokenPlainBox.Visibility = Visibility.Visible;
            TokenPasswordBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            _syncingPassword = true;
            TokenPasswordBox.Password = _viewModel.BotToken;
            _syncingPassword = false;
            TokenPasswordBox.Visibility = Visibility.Visible;
            TokenPlainBox.Visibility = Visibility.Collapsed;
        }
    }

    private void LogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        LogTextBox.ScrollToEnd();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosingCompleted)
            return;

        if (_viewModel.IsRecording || _viewModel.IsInVoiceChannel || _viewModel.IsBotConnected)
        {
            e.Cancel = true;
            IsEnabled = false;
            try
            {
                await _viewModel.DisposeAsync();
            }
            finally
            {
                _isClosingCompleted = true;
                Close();
            }
        }
        else
        {
            await _viewModel.DisposeAsync();
        }
    }
}
