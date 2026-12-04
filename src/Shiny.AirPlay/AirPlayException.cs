namespace Shiny.AirPlay;


/// <summary>The base for every failure this library raises.</summary>
public class AirPlayException : Exception
{
    /// <summary>Creates the exception.</summary>
    public AirPlayException(string message) : base(message) { }
    /// <summary>Creates the exception.</summary>
    public AirPlayException(string message, Exception innerException) : base(message, innerException) { }
}


/// <summary>
/// The operation cannot be done on this platform at all - retrying will never help. Check the matching
/// capability flag first if you would rather branch than catch.
/// </summary>
public class AirPlayNotSupportedException : AirPlayException
{
    /// <summary>Creates the exception.</summary>
    public AirPlayNotSupportedException(string message) : base(message) { }
}


/// <summary>A permission, entitlement or manifest entry is missing, or the user declined.</summary>
public class AirPlayPermissionException : AirPlayException
{
    /// <summary>Creates the exception.</summary>
    public AirPlayPermissionException(string message) : base(message) { }
    /// <summary>Creates the exception.</summary>
    public AirPlayPermissionException(string message, Exception innerException) : base(message, innerException) { }
}


/// <summary>A password or PIN was missing or wrong, or the device refused to pair.</summary>
public class AirPlayAuthenticationException : AirPlayException
{
    /// <summary>Creates the exception.</summary>
    public AirPlayAuthenticationException(string message) : base(message) { }
    /// <summary>Creates the exception.</summary>
    public AirPlayAuthenticationException(string message, Exception innerException) : base(message, innerException) { }
}


/// <summary>The device needs <see cref="IAirPlaySender.Pair"/> with a PIN before it accepts a session.</summary>
public class AirPlayPairingRequiredException : AirPlayAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public AirPlayPairingRequiredException(AirPlayDevice device)
        : base($"'{device.Name}' needs to be paired with a PIN first - call IAirPlaySender.Pair") => this.Device = device;

    /// <summary>The device that needs pairing.</summary>
    public AirPlayDevice Device { get; }
}


/// <summary>
/// The device refuses this sender outright - typically a Mac set to "Allow AirPlay for: Current User", or an Apple TV /
/// HomePod limited to people sharing its home. Pairing will not help; the device's AirPlay access setting has to change.
/// </summary>
public class AirPlayAccessDeniedException : AirPlayAuthenticationException
{
    /// <summary>Creates the exception.</summary>
    public AirPlayAccessDeniedException(string message) : base(message) { }
}
