using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace WinGlance.App.Controls;

internal sealed class ChartAutomationPeer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
{
    protected override string GetClassNameCore() => "ResourceChart";
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    protected override bool IsControlElementCore() => true;
    protected override bool IsContentElementCore() => true;
}
