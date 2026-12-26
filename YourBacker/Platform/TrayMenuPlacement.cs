using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace YourBacker.Platform;

/// <summary>
/// Keeps the menu of the tray icon at the mouse pointer on Windows.
///
/// Avalonia (11.3.24, and 12.2.2 still) opens the menu as a small window, and
/// places it anew each time its content is arranged. It starts from where the
/// window is instead of from the pointer, and takes the scaling of the primary
/// display for that of the window. On a display with a scaling of 175 % the menu
/// was seen far above the taskbar (BAK-116).
/// </summary>
internal static class TrayMenuPlacement
{
    /// <summary>How Avalonia calls the window of the menu, followed by the tooltip of the icon.</summary>
    private const string _menuWindowName = "AvaloniaTrayPopupRoot_";

    /// <summary>To be called once, before the tray icon is shown.</summary>
    public static void Install()
    {
        if (OperatingSystem.IsWindows())
        {
            Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => _onWindowOpened(window));
        }
    }

    private static void _onWindowOpened(Window window)
    {
        if (window.Name?.StartsWith(_menuWindowName) != true || !GetCursorPos(out var pointer))
        {
            return;
        }

        if (window.TryGetPlatformHandle()?.Handle is not { } handle)
        {
            return;
        }

        var click = new PixelPoint(pointer.X, pointer.Y);

        void place()
        {
            // Not the size that Avalonia knows: while the scaling changes, that is not the one on the display.
            if ((window.Screens.ScreenFromPoint(click) ?? window.Screens.Primary) is { } screen
                && GetWindowRect(handle, out var menu))
            {
                window.Position = _place(
                    click, new PixelSize(menu.Right - menu.Left, menu.Bottom - menu.Top), screen.Bounds);
            }
        }

        window.PositionChanged += (_, _) => place();
        window.Resized += (_, _) => place();
        place();
    }

    /// <summary>
    /// Below and to the right of the pointer, or on the other side of it where there is
    /// no room. All in pixels of the display.
    /// </summary>
    private static PixelPoint _place(PixelPoint click, PixelSize menu, PixelRect screen)
    {
        return new PixelPoint(
            place(click.X, menu.Width, screen.X, screen.Right),
            place(click.Y, menu.Height, screen.Y, screen.Bottom));

        static int place(int click, int size, int start, int end)
            => Math.Max(start, click + size <= end ? click : Math.Min(click, end) - size);
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
