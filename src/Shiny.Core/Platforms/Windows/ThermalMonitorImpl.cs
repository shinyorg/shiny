using System;

namespace Shiny.Power;


/// <summary>
/// Windows has no public thermal-state API, so this always reports <see cref="ThermalState.Unknown"/>.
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
