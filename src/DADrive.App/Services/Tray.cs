// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using DADrive.App.ViewModels;

namespace DADrive.App.Services;

/// <summary>
/// DA Drive in the system tray: its state in the tooltip and at the top of the menu, a way back to the window, and Quit.
/// Shown only where a tray host runs (see <see cref="SessionDesktop.HasTrayHostAsync"/>).
/// </summary>
public sealed class Tray : IDisposable
{
    private readonly MainWindowViewModel _model;
    private readonly TrayIcon _icon;
    private readonly NativeMenuItem _status;

    public Tray(MainWindowViewModel model, Action open, Action askToQuit)
    {
        _model = model;
        _status = new NativeMenuItem { IsEnabled = false };
        var openItem = new NativeMenuItem { Header = "Open DA Drive" };
        openItem.Click += (_, _) => open();
        var quitItem = new NativeMenuItem { Header = "Quit DA Drive…" };
        quitItem.Click += (_, _) => askToQuit();

        _icon = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://dadrive/Assets/dadrive-64.png"))),
            Menu = new NativeMenu { Items = { _status, new NativeMenuItemSeparator(), openItem, quitItem } },
            IsVisible = true,
        };
        _icon.Clicked += (_, _) => open();
        TrayIcon.SetIcons(Application.Current!, [_icon]);

        Show();
        _model.PropertyChanged += OnModelChanged;
    }

    public void Dispose()
    {
        _model.PropertyChanged -= OnModelChanged;
        _icon.IsVisible = false;
        _icon.Dispose();
    }

    /// <summary>What the tray says: the overall state, as the window's sidebar says it.</summary>
    internal static string Describe(MainWindowViewModel model) => model.IsConnected switch
    {
        false => "Not connected to the sync service",
        true when !model.IsSignedIn => model.IsAccountStarting ? "Starting…" : "Signed out",
        _ => model.StatusText,
    };

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.StatusText) or nameof(MainWindowViewModel.IsConnected) or nameof(MainWindowViewModel.IsSignedIn)
            or nameof(MainWindowViewModel.IsAccountStarting))
        {
            Show();
        }
    }

    private void Show()
    {
        var text = Describe(_model);
        _status.Header = text;
        _icon.ToolTipText = $"DA Drive: {text}";
    }
}
