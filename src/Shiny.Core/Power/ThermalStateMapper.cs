namespace Shiny.Power;


/// <summary>
/// Maps the platforms' raw thermal values onto <see cref="ThermalState"/>. Kept in shared code (as raw integers) so
/// the mapping is unit tested on net11.0.
/// </summary>
static class ThermalStateMapper
{
    /// <summary>
    /// Android <c>PowerManager.THERMAL_STATUS_*</c>: NONE 0, LIGHT 1, MODERATE 2, SEVERE 3, CRITICAL 4, EMERGENCY 5,
    /// SHUTDOWN 6.
    /// </summary>
    internal static ThermalState FromAndroidStatus(int status) => status switch
    {
        0 => ThermalState.Nominal,
        1 => ThermalState.Fair,
        2 or 3 => ThermalState.Serious,
        >= 4 => ThermalState.Critical,
        _ => ThermalState.Unknown
    };


    /// <summary>
    /// Apple <c>NSProcessInfoThermalState</c>: Nominal 0, Fair 1, Serious 2, Critical 3.
    /// </summary>
    internal static ThermalState FromAppleState(long state) => state switch
    {
        0 => ThermalState.Nominal,
        1 => ThermalState.Fair,
        2 => ThermalState.Serious,
        3 => ThermalState.Critical,
        _ => ThermalState.Unknown
    };
}
