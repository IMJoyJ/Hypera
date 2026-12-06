using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Activity;
using Hypera.Platform.Services;
using Microsoft.Extensions.DependencyInjection;
using AndroidWebView = Android.Webkit.WebView;

namespace Hypera.Maui;

[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.ScreenSize
        | ConfigChanges.Orientation
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    private PlaySessionBackPressedCallback? _backPressedCallback;
    private long _lastButtonBEventTimeMs = -1;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        _backPressedCallback = new PlaySessionBackPressedCallback(this);
        OnBackPressedDispatcher.AddCallback(this, _backPressedCallback);
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is not null && IsPlaySessionActive())
        {
            if (e.KeyCode == Keycode.ButtonB)
            {
                _lastButtonBEventTimeMs = e.EventTime;
                // Deliver directly to the Blazor WebView so Chromium's Gamepad API receives B press/release,
                // then consume so Android never synthesizes a default Back navigation that exits the app.
                AndroidWebView? webView = FindWebView(Window?.DecorView);
                webView?.DispatchKeyEvent(e);
                return true;
            }

            if (e.KeyCode == Keycode.Back && IsControllerSource(e.Source))
            {
                // Ignore synthetic Back generated alongside a controller ButtonB press, and keep PlayStage open.
                bool isFreshBack = e.Action == KeyEventActions.Down
                    && e.RepeatCount == 0
                    && (_lastButtonBEventTimeMs < 0 || Math.Abs(e.EventTime - _lastButtonBEventTimeMs) > 80);
                if (isFreshBack)
                {
                    ForwardBackToWebView();
                }

                return true;
            }
        }

        return base.DispatchKeyEvent(e);
    }

    private bool IsPlaySessionActive()
    {
        IPlaySessionActiveTracker? tracker = IPlatformApplication.Current?.Services.GetService<IPlaySessionActiveTracker>();
        return tracker is { IsPlaySessionActive: true };
    }

    private void ForwardBackToWebView()
    {
        AndroidWebView? webView = FindWebView(Window?.DecorView);
        webView?.EvaluateJavascript("window.hyperaInput && window.hyperaInput.onHostBackButton && window.hyperaInput.onHostBackButton();", null);
    }

    private static bool IsControllerSource(InputSourceType source) =>
        (source & InputSourceType.Gamepad) == InputSourceType.Gamepad
        || (source & InputSourceType.Joystick) == InputSourceType.Joystick
        || (source & InputSourceType.Dpad) == InputSourceType.Dpad;

    private static AndroidWebView? FindWebView(Android.Views.View? root)
    {
        if (root is null)
        {
            return null;
        }

        if (root is AndroidWebView webView)
        {
            return webView;
        }

        if (root is ViewGroup group)
        {
            for (int i = 0; i < group.ChildCount; i++)
            {
                AndroidWebView? found = FindWebView(group.GetChildAt(i));
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private sealed class PlaySessionBackPressedCallback(MainActivity activity)
        : OnBackPressedCallback(enabled: true)
    {
        public override void HandleOnBackPressed()
        {
            if (activity.IsPlaySessionActive())
            {
                activity.ForwardBackToWebView();
                return;
            }

            Enabled = false;
            try
            {
                activity.OnBackPressedDispatcher.OnBackPressed();
            }
            finally
            {
                Enabled = true;
            }
        }
    }
}
