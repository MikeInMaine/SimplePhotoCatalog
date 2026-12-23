using System.Windows;

namespace SimplePhoto.Services;

/// <summary>Keeps dialog windows no taller than the screen's usable area (above the taskbar).</summary>
public static class WindowFit
{
    public static void Apply(Window w)
    {
        var area = SystemParameters.WorkArea;
        w.MaxHeight = Math.Max(300, area.Height - 20);
        if (!double.IsNaN(w.Height) && w.Height > w.MaxHeight) w.Height = w.MaxHeight;
        // Once shown, make sure no part of the window is below the bottom of the screen.
        w.Loaded += (_, _) =>
        {
            if (w.Top + w.ActualHeight > area.Bottom) w.Top = Math.Max(area.Top, area.Bottom - w.ActualHeight);
            if (w.Top < area.Top) w.Top = area.Top;
        };
    }
}
