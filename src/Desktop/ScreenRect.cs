using System.Runtime.InteropServices;

namespace DK.Vm.Desktop;

// Win32 work areas use physical pixels. A monitor can also be above or left of the primary.
[StructLayout(LayoutKind.Sequential)]
internal struct ScreenRect
{
    public int Left, Top, Right, Bottom;

    public readonly bool Fit(ScreenRect area, out ScreenRect result)
    {
        result = default;
        int width = Math.Min(Right - Left, area.Right - area.Left);
        int height = Math.Min(Bottom - Top, area.Bottom - area.Top);
        if (width <= 0 || height <= 0) return false;
        int x = Math.Clamp(Left, area.Left, area.Right - width);
        int y = Math.Clamp(Top, area.Top, area.Bottom - height);
        result = new() { Left = x, Top = y, Right = x + width, Bottom = y + height };
        return true;
    }
}
