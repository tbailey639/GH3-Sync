using System.Runtime.CompilerServices;

namespace GH3_Sync;

internal static class DisplayStartup
{
    // Loading a method that references WPF can establish system DPI awareness before
    // its first statement runs. Set the process mode before the entry point is loaded.
    [ModuleInitializer]
    internal static void Configure()
    {
        System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
    }
}
