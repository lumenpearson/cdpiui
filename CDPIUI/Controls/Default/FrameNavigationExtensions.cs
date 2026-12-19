using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace CDPIUI.Controls.Default;

internal static class FrameNavigationExtensions
{
    // WinUIEx checks the base type of typeof(TPage) but does not inspect generic constraints.
    // Enforce the Page requirement at each call site before passing the type to WinUI.
    internal static bool Navigate<TPage>(this Frame frame, object parameter, NavigationTransitionInfo transition = null)
        where TPage : Page
    {
        var pageType = typeof(TPage);
        return transition == null
            ? frame.Navigate(pageType, parameter)
            : frame.Navigate(pageType, parameter, transition);
    }
}
