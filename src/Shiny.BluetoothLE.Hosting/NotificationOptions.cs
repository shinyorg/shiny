using System;

namespace Shiny.BluetoothLE.Hosting;


/// <summary>
/// Notification modes supported by a hosted GATT characteristic. Combine them with <c>|</c>.
/// </summary>
/// <remarks>
/// <see cref="EncryptionRequired"/> is a modifier: on its own it means <see cref="Notify"/> with encryption required.
/// </remarks>
[Flags]
public enum NotificationOptions
{
    /// <summary>Sends unacknowledged notifications.</summary>
    Notify = 1,

    /// <summary>Sends acknowledged indications.</summary>
    Indicate = 2,

    /// <summary>Requires the link to be encrypted before sending notifications/indications.</summary>
    EncryptionRequired = 4
}
