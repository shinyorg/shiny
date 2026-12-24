using System;
using System.Threading.Tasks;
using P = Android.Manifest.Permission;

namespace Shiny.Beacons;


/// <summary>
/// Beacons need location on Android 12+, where Shiny.BluetoothLE asks only for BLUETOOTH_SCAN / BLUETOOTH_CONNECT.
/// </summary>
/// <remarks>
/// Android filters beacon advertisements out of a scan whose BLUETOOTH_SCAN is declared <c>neverForLocation</c>, so a
/// beacon app declares it without the flag - and then Android withholds scan results unless fine location is granted.
/// It is requested only when the app declares it, so an app that doesn't is unchanged.
/// </remarks>
static class AndroidBeaconAccess
{
    public static async Task<AccessState> RequestLocationIfDeclared(AndroidPlatform platform, AccessState bleAccess)
    {
        if (bleAccess != AccessState.Available || !OperatingSystem.IsAndroidVersionAtLeast(31) || !platform.IsInManifest(P.AccessFineLocation))
            return bleAccess;

        var result = await platform.RequestPermissions(P.AccessFineLocation).ConfigureAwait(false);
        return result.IsSuccess() ? AccessState.Available : AccessState.Denied;
    }
}
