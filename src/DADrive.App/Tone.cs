// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;

namespace DADrive.App;

/// <summary>
/// How something stands, as a style class: <c>app:Tone.Of="{Binding StatusTone}"</c> gives an element the class
/// <c>tone-good</c>, <c>tone-busy</c>, <c>tone-idle</c>, <c>tone-warn</c> or <c>tone-bad</c>, and takes the one it had
/// away, so that a status is coloured the same way wherever it shows (see Styles.axaml).
/// </summary>
public sealed class Tone : AvaloniaObject
{
    public const string Good = "good";
    public const string Busy = "busy";
    public const string Idle = "idle";
    public const string Warn = "warn";
    public const string Bad = "bad";

    public static readonly AttachedProperty<string?> OfProperty = AvaloniaProperty.RegisterAttached<Tone, StyledElement, string?>("Of");

    static Tone()
    {
        OfProperty.Changed.AddClassHandler<StyledElement>((element, change) =>
        {
            if (change.OldValue is string { Length: > 0 } old)
            {
                element.Classes.Remove("tone-" + old);
            }

            if (change.NewValue is string { Length: > 0 } now)
            {
                element.Classes.Add("tone-" + now);
            }
        });
    }

    public static string? GetOf(StyledElement element) => element.GetValue(OfProperty);

    public static void SetOf(StyledElement element, string? value) => element.SetValue(OfProperty, value);
}
