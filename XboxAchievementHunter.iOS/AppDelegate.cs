using Foundation;
using UIKit;

namespace XboxAchievementHunter.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : UIApplicationDelegate
{
    public override UIWindow? Window { get; set; }

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        Window = new UIWindow(UIScreen.MainScreen.Bounds)
        {
            BackgroundColor = UIColor.FromRGB(11, 16, 14),
            RootViewController = new MainViewController()
        };
        Window.MakeKeyAndVisible();
        return true;
    }
}
