using System;
using System.Collections.Generic;
using System.Linq;

namespace Shiny.Jobs.Infrastructure;


/// <summary>What the app's <c>BGTaskSchedulerPermittedIdentifiers</c> says about user-initiated jobs.</summary>
enum UserInitiatedPermission
{
    /// <summary>The <c>&lt;bundle id&gt;.userjob.*</c> entry is there.</summary>
    Permitted,

    /// <summary>Only the <c>com.shiny.userjob.*</c> entry Shiny 7.4.0 documented, which iOS never accepts.</summary>
    LegacyOnly,

    /// <summary>Neither entry.</summary>
    Missing
}


/// <summary>How a refused <c>BGContinuedProcessingTaskRequest</c> submission is handled.</summary>
enum UserInitiatedSubmitFailure
{
    /// <summary>Report it to the caller - the request itself was refused.</summary>
    Throw,

    /// <summary>
    /// Continued processing isn't available on this device right now (the simulator, Background App Refresh
    /// turned off) - run the job in process instead, as on older iOS.
    /// </summary>
    RunInProcess
}


/// <summary>
/// The BGTaskScheduler identifier rules for iOS 26 <c>BGContinuedProcessingTask</c>, kept off the platform code so
/// they are unit tested. iOS only accepts identifiers that start with the app's bundle ID (BGTaskRequest.h), the
/// Info.plist lists the wildcard (<c>&lt;bundle id&gt;.userjob.*</c>), and a launch handler can only be registered
/// for a concrete identifier - registering the wildcard itself returns false.
/// </summary>
static class UserInitiatedTaskIdentifiers
{
    /// <summary>The entry Shiny 7.4.0 documented. iOS refuses it because it doesn't carry the bundle ID.</summary>
    internal const string LegacyWildcard = "com.shiny.userjob.*";

    const string Context = ".userjob.";

    // BGTaskSchedulerErrorCode
    internal const long ErrorUnavailable = 1;
    internal const long ErrorTooManyPendingTaskRequests = 2;
    internal const long ErrorNotPermitted = 3;


    /// <summary><c>&lt;bundle id&gt;.userjob.</c> - every submitted identifier starts with it.</summary>
    internal static string GetPrefix(string bundleIdentifier)
    {
        if (String.IsNullOrWhiteSpace(bundleIdentifier))
            throw new InvalidOperationException("The app has no bundle identifier - BGTaskScheduler needs one to prefix user-initiated job identifiers");

        return bundleIdentifier + Context;
    }


    /// <summary>The <c>BGTaskSchedulerPermittedIdentifiers</c> entry: <c>&lt;bundle id&gt;.userjob.*</c>.</summary>
    internal static string GetWildcard(string bundleIdentifier) => GetPrefix(bundleIdentifier) + "*";


    /// <summary>The concrete identifier a job is registered and submitted under.</summary>
    internal static string GetTaskIdentifier(string bundleIdentifier, string jobIdentifier) => GetPrefix(bundleIdentifier) + jobIdentifier;


    internal static UserInitiatedPermission GetPermission(string bundleIdentifier, IEnumerable<string> permittedIdentifiers)
    {
        var wildcard = GetWildcard(bundleIdentifier);
        var list = permittedIdentifiers.ToList();
        if (list.Contains(wildcard, StringComparer.Ordinal))
            return UserInitiatedPermission.Permitted;

        return list.Contains(LegacyWildcard, StringComparer.Ordinal)
            ? UserInitiatedPermission.LegacyOnly
            : UserInitiatedPermission.Missing;
    }


    internal static UserInitiatedSubmitFailure GetSubmitFailure(string errorDomain, long errorCode)
        => errorDomain == "BGTaskSchedulerErrorDomain" && errorCode == ErrorUnavailable
            ? UserInitiatedSubmitFailure.RunInProcess
            : UserInitiatedSubmitFailure.Throw;
}
