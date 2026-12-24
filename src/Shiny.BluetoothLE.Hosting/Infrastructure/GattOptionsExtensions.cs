namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>
/// Fills in the default mode when the options only carry a modifier, so every platform reads them the same way.
/// </summary>
/// <remarks>
/// The enums used to have the implicit values 0, 1, 2, 3, so <c>Write</c> and <c>Notify</c> were 0 and always
/// "set", and <c>EncryptionRequired</c> on its own was really a write with response (or a notification) with
/// encryption. Options with no mode (only <c>EncryptionRequired</c>, or 0) keep meaning that.
/// </remarks>
static class GattOptionsExtensions
{
    const WriteOptions WriteModes = WriteOptions.Write | WriteOptions.WriteWithoutResponse | WriteOptions.AuthenticatedSignedWrites;
    const NotificationOptions NotificationModes = NotificationOptions.Notify | NotificationOptions.Indicate;


    public static WriteOptions Normalize(this WriteOptions options)
        => (options & WriteModes) == 0 ? options | WriteOptions.Write : options;


    public static NotificationOptions Normalize(this NotificationOptions options)
        => (options & NotificationModes) == 0 ? options | NotificationOptions.Notify : options;
}
