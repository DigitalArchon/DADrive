// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using DADrive.App.ViewModels;

namespace DADrive.App.Views;

public sealed partial class OverviewView : UserControl
{
    private DispatcherTimer? _times;

    public OverviewView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Once a minute, and only while the page shows: "5 min ago" is then right when the service has nothing to say.
        _times = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => (DataContext as OverviewViewModel)?.RefreshTimes());
        _times.Start();
        (DataContext as OverviewViewModel)?.RefreshTimes();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _times?.Stop();
        _times = null;
    }
}
