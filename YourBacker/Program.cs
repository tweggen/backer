using System.Runtime.InteropServices;
using Avalonia;

namespace YourBacker;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // On macOS, hide the dock icon (LSUIElement behavior)
        // This is needed when running outside of an app bundle (e.g., during development)
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            HideDockIconOnMac();
        }

        if (OperatingSystem.IsLinux())
        {
            LoadOwnHarfBuzz();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// From version 2.14 on, FreeType loads the HarfBuzz of the system in such a way that the one
    /// Avalonia brings along calls into it, and the program crashes. That happens whenever the
    /// font cache of the user has to be built, so for a new user at the first start. Loaded
    /// like this, the library uses its own functions. It is next to the program in the package;
    /// with "dotnet run" it is not, and nothing changes.
    /// </summary>
    private static void LoadOwnHarfBuzz()
    {
        const int RTLD_NOW = 2;
        const int RTLD_DEEPBIND = 8;
        dlopen(Path.Combine(AppContext.BaseDirectory, "libHarfBuzzSharp.so"), RTLD_NOW | RTLD_DEEPBIND);
    }

    [DllImport("libc.so.6")]
    private static extern IntPtr dlopen(string path, int flags);

    private static void HideDockIconOnMac()
    {
        try
        {
            // P/Invoke to set the activation policy to "accessory" (no dock icon)
            var nsApp = objc_getClass("NSApplication");
            var sharedApp = objc_msgSend(nsApp, sel_registerName("sharedApplication"));
            objc_msgSend(sharedApp, sel_registerName("setActivationPolicy:"), 1); // 1 = NSApplicationActivationPolicyAccessory
        }
        catch
        {
            // Ignore errors - this is a best-effort enhancement
        }
    }

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr objc_getClass(string className);

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr sel_registerName(string selectorName);

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.dylib")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector, long arg1);
}
