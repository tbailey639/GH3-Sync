using GH3_Sync.Views;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Xml.Linq;

internal static class KnobChecks
{
    public static void Verify()
    {
        var shell = XElement.Load(System.IO.Path.Combine(AppContext.BaseDirectory, "Shell.xaml"));
        int count = 0;
        foreach (var x in shell.Descendants().Where(e => e.Name.LocalName == "AmpKnobControl"))
        {
            var dial = new AmpKnobControl
            {
                Header = (string)x.Attribute("Header")!, Unit = (string)x.Attribute("Unit")!,
                Minimum = (double)x.Attribute("Minimum")!, Maximum = (double)x.Attribute("Maximum")!,
                Value = (double)x.Attribute("Value")!
            };
            var peer = UIElementAutomationPeer.CreatePeerForElement(dial);
            if (!dial.Focusable || !dial.IsTabStop || !peer.GetName().Contains(dial.Header) ||
                peer.GetPattern(PatternInterface.RangeValue) is not IRangeValueProvider range ||
                range.Minimum != dial.Minimum || range.Maximum != dial.Maximum || range.Value != dial.Value ||
                dial.Step(range.Minimum, Key.Down) != range.Minimum ||
                dial.Step(range.Maximum, Key.Up) != range.Maximum ||
                dial.Step(range.Minimum, Key.PageUp) != range.Minimum + range.LargeChange ||
                dial.Step(range.Maximum, Key.Down) != range.Maximum - range.SmallChange)
                throw new Exception(dial.Header);
            int changes = 0;
            dial.ValueChanged += (_, _) => changes++;
            range.SetValue(range.Value == range.Maximum ? range.Minimum : range.Maximum);
            if (changes != 1 || dial.Value != range.Value) throw new Exception(dial.Header);
            try { range.SetValue(double.NaN); throw new Exception(dial.Header); }
            catch (ArgumentOutOfRangeException) { }
            dial.IsEnabled = false;
            try { range.SetValue(range.Minimum); throw new Exception(dial.Header); }
            catch (ElementNotEnabledException) { }
            count++;
        }
        if (count != 7) throw new Exception($"Expected seven dials, found {count}");
        Console.WriteLine("PASS Settings dial ranges and automation");
    }
}
