// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using Stowage.App.Services;
using Stowage.Ipc;

namespace Stowage.App.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
}

/// <summary>A screen reached from the sidebar.</summary>
public abstract partial class PageViewModel : ViewModelBase
{
    protected PageViewModel(IServiceClient service, Action<string> report)
    {
        Service = service;
        Report = report;
    }

    public abstract string Title { get; }

    /// <summary>The name of the icon in the app's resources.</summary>
    public abstract string Icon { get; }

    protected IServiceClient Service { get; }

    /// <summary>Shows a message to the user (an error from the service, mostly).</summary>
    protected Action<string> Report { get; }

    /// <summary>The service's state changed.</summary>
    public virtual void Update(ServiceState state)
    {
    }

    /// <summary>The page became the one shown.</summary>
    public virtual Task ShownAsync() => Task.CompletedTask;

    /// <summary>Calls the service and turns a refusal or a lost connection into a message, so a button never throws.</summary>
    protected async Task<bool> TryAsync(Func<Task> call)
    {
        try
        {
            await call();

            return true;
        }
        catch (ServiceException ex)
        {
            Report(ex.Message);
        }
        catch (ServiceUnavailableException ex)
        {
            Report(ex.Message);
        }

        return false;
    }
}
