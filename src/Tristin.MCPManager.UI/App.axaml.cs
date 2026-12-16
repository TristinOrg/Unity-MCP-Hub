using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Tristin.MCPManager.UI.ViewModels;
using Tristin.MCPManager.UI.Views;

namespace Tristin.MCPManager.UI;

/// <summary>
/// Application entry point and lifecycle manager.
/// </summary>
public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            desktop.MainWindow = new MainWindow
            {
                DataContext = vm,
            };
            desktop.MainWindow.Opened += OnWindowOpened;
            var window = desktop.MainWindow;
            var show = new NativeMenuItem("Show Hub");
            var exit = new NativeMenuItem("Exit");
            var tray = new TrayIcon
            {
                Icon = window.Icon,
                ToolTipText = "Unity MCP Hub",
                Menu = new NativeMenu { Items = { show, exit } },
                IsVisible = true
            };
            void ShowHub(object? sender, EventArgs args)
            {
                window.Show();
                window.WindowState = WindowState.Normal;
                window.Activate();
            }

            tray.Clicked += ShowHub;
            show.Click += ShowHub;
            exit.Click += (_, _) => desktop.TryShutdown();
            var exiting = false;
            var restored = false;
            window.Closing += (_, args) =>
            {
                if (restored)
                    return;
                args.Cancel = true;
                if (exiting)
                    return;
                if (vm.CloseToTray && args.CloseReason == WindowCloseReason.WindowClosing)
                    window.Hide();
                else
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => desktop.TryShutdown());
            };
            desktop.ShutdownRequested += OnShutdownRequested;

            async void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs args)
            {
                args.Cancel = true;
                if (exiting)
                    return;
                exiting = true;
                window.IsEnabled = false;
                try { await vm.ShutdownAsync(); }
                finally
                {
                    desktop.ShutdownRequested -= OnShutdownRequested;
                    restored = true;
                    tray.Dispose();
                    desktop.Shutdown();
                }
            }

            async void OnWindowOpened(object? sender, EventArgs args)
            {
                if (desktop.MainWindow is Window w)
                    w.Opened -= OnWindowOpened;
                try { await vm.StartAsync(); }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[App] Start failed: " + ex);
                }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
