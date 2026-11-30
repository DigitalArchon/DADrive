// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Controls.Templates;
using DADrive.App.ViewModels;

namespace DADrive.App;

/// <summary>Shows a view model with the view of the same name: FoldersViewModel with FoldersView.</summary>
public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        var name = param?.GetType().FullName?.Replace(".ViewModels.", ".Views.", StringComparison.Ordinal).Replace("ViewModel", "View", StringComparison.Ordinal);
        var type = name is null ? null : Type.GetType(name);

        return type is null ? new TextBlock { Text = $"No view for {param?.GetType().Name}" } : (Control)Activator.CreateInstance(type)!;
    }

    public bool Match(object? data) => data is PageViewModel or WelcomeViewModel;
}

/// <summary>Turns an icon's name, as the view models give it, into its shape from the app's resources.</summary>
public sealed class IconConverter : Avalonia.Data.Converters.IValueConverter
{
    public static IconConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        value is string key && Avalonia.Application.Current!.TryGetResource(key, null, out var geometry) ? geometry : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}
