// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using DADrive.App.ViewModels;

namespace DADrive.App.Views;

public sealed partial class AccountView : UserControl
{
    public AccountView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is AccountViewModel model)
            {
                // The clipboard belongs to the window the page is in at the time.
                model.CopyText = text => TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
                    ? clipboard.SetTextAsync(text)
                    : Task.FromException(new InvalidOperationException("No clipboard"));
            }
        };
    }
}
