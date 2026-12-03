namespace Hypera.Maui;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(new MainPage())
        {
            Title = "Hypera",
        };

#if WINDOWS || MACCATALYST
        window.Width = 1280;
        window.Height = 820;
        window.MinimumWidth = 720;
        window.MinimumHeight = 520;
#endif

#if WINDOWS
        window.HandlerChanged += OnWindowsWindowHandlerChanged;
#endif

        return window;
    }

#if WINDOWS
    private static void OnWindowsWindowHandlerChanged(object? sender, EventArgs e)
    {
        if (sender is not Window mauiWindow ||
            mauiWindow.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
        {
            return;
        }

        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (!File.Exists(iconPath))
            {
                return;
            }

            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow);
            if (hwnd == 0)
            {
                return;
            }

            Microsoft.UI.WindowId windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            Microsoft.UI.Windowing.AppWindow appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            appWindow.SetIcon(iconPath);
        }
        catch
        {
            // Ignore native icon assignment failures in non-interactive or headless environments.
        }
    }
#endif
}
