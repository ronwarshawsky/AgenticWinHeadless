using System.Windows.Automation;

namespace BgDesk;

// Calculator uses UWP controls that do not respond to posted window messages.
internal static class CalculatorWindowInput
{
    internal static void Click(IntPtr window, Point screenPoint)
    {
        var root = AutomationElement.FromHandle(window) ?? throw new InvalidOperationException("Calculator automation is unavailable");
        var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        AutomationElement? match = null;
        double area = double.MaxValue;
        foreach (AutomationElement button in buttons)
        {
            var bounds = button.Current.BoundingRectangle;
            if (bounds.IsEmpty || !bounds.Contains(screenPoint.X, screenPoint.Y) || !button.Current.IsEnabled) continue;
            var size = bounds.Width * bounds.Height;
            if (size >= area || !button.TryGetCurrentPattern(InvokePattern.Pattern, out _)) continue;
            match = button; area = size;
        }
        if (match is null) throw new InvalidOperationException("Calculator control cannot be invoked in the background");
        if (!match.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) throw new InvalidOperationException("Calculator control changed");
        ((InvokePattern)pattern).Invoke();
    }
}
