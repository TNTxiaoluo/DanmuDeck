using System;
using System.Collections.Generic;
using Windows.UI.Xaml.Controls;

namespace BiliXbox.Controls
{
    // Several choices side by side that count as one row of the vertical
    // settings list: left/right moves inside it, up/down leaves it.
    internal sealed class OptionRow
    {
        internal readonly List<Button> Buttons = new List<Button>();
        internal TextBlock Title;
        internal int Selected;

        // Null when the direction is not handled inside this row.
        internal Button Move(Control current, PlayerDirection direction)
        {
            int index = current is Button button ? Buttons.IndexOf(button) : -1;
            if (index < 0 || (direction != PlayerDirection.Left && direction != PlayerDirection.Right)) return null;
            index += direction == PlayerDirection.Right ? 1 : -1;
            return Buttons[Math.Max(0, Math.Min(Buttons.Count - 1, index))];
        }

        // The one button that stands for the row in the vertical list: the
        // focused one, otherwise the selected one.
        internal bool IsStop(Button option, Control current) =>
            current is Button focused && Buttons.Contains(focused) ? option == focused : option == Buttons[Selected];
    }
}
