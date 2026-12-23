using System;

namespace Shiny.Power;


/// <summary>
/// Linux, Blazor WebAssembly and plain .NET have no thermal-state API Shiny reads, so this always reports <see cref="ThermalState.Unknown"/>.
/// </summary>
public class ThermalMonitorImpl : IThermalMonitor
{
    public event EventHandler? Changed
    {
        add { }
        remove { }
    }

    public ThermalState State => ThermalState.Unknown;
}
