using System.ComponentModel;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Projection;
using Android.OS;

namespace Shiny.AirPlay;


/// <summary>
/// A transparent activity whose only job is to run the MediaProjection consent dialog for AirPlay system audio
/// capture and hand the answer back. Not for app use - it is declared here so it merges into the manifest.
/// </summary>
/// <remarks>
/// <para>The token that authorises AudioPlaybackCapture is the activity result of
/// <c>MediaProjectionManager.createScreenCaptureIntent</c>, and it is single-use. There is no permission to
/// pre-grant and no way to ask from a service.</para>
/// <para>Shiny.Core's <c>AndroidPlatform.StartActivityForResult</c> only completes when the host forwards
/// <c>OnActivityResult</c>, so - like Shiny.ScreenRecorder - this module carries its own one-shot activity.
/// It is <c>NoHistory</c> and <c>ExcludeFromRecents</c>, so the user sees the system dialog over their own app
/// and nothing else.</para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[Activity(
    Enabled = true,
    Exported = false,
    NoHistory = true,
    ExcludeFromRecents = true,
    LaunchMode = LaunchMode.SingleTop,
    Theme = "@android:style/Theme.Translucent.NoTitleBar",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
)]
public class AirPlayProjectionPermissionActivity : Activity
{
    const int RequestCode = 0x5A21;

    // one consent flow at a time
    static TaskCompletionSource<AirPlayProjectionConsent>? pending;


    /// <summary>Launches the consent activity from <paramref name="activity"/> and waits for the user's answer.</summary>
    internal static async Task<AirPlayProjectionConsent> Request(AndroidPlatform platform, Activity activity, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AirPlayProjectionConsent>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref pending, tcs, null) != null)
            throw new AirPlayException("A MediaProjection consent prompt is already on screen");

        using var registration = ct.Register(() =>
        {
            if (Interlocked.CompareExchange(ref pending, null, tcs) == tcs)
                tcs.TrySetCanceled(ct);
        });

        platform.InvokeOnMainThread(() =>
        {
            try
            {
                // started from the app's own activity (no NEW_TASK) so the dialog stays in the app's task
                var intent = new Intent(activity, typeof(AirPlayProjectionPermissionActivity));
                activity.StartActivity(intent);
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref pending, null, tcs) == tcs)
                    tcs.TrySetException(new AirPlayPermissionException("Could not show the MediaProjection consent dialog", ex));
            }
        });

        return await tcs.Task.ConfigureAwait(false);
    }


    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var manager = (MediaProjectionManager?)this.GetSystemService(MediaProjectionService);
        if (manager == null)
        {
            Complete(new AirPlayProjectionConsent(false, (int)Result.Canceled, null));
            this.Finish();
            return;
        }

        // Android 14 puts an app picker in front of this dialog and preselects "a single app". Asking for the
        // default display captures the whole device's playback, which is what system audio means here
        var intent = OperatingSystem.IsAndroidVersionAtLeast(34)
            ? manager.CreateScreenCaptureIntent(MediaProjectionConfig.CreateConfigForDefaultDisplay())
            : manager.CreateScreenCaptureIntent();

#pragma warning disable CA1422 // StartActivityForResult is soft-deprecated in favour of the AndroidX
        // ActivityResultLauncher, which needs a ComponentActivity registered before onStart. This activity lives
        // for exactly one result, so the older API is the right shape and avoids an AndroidX Activity dependency
        this.StartActivityForResult(intent, RequestCode);
#pragma warning restore CA1422
    }


#pragma warning disable CA1422 // paired with StartActivityForResult above
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
#pragma warning restore CA1422

        if (requestCode == RequestCode)
        {
            Complete(new AirPlayProjectionConsent(resultCode == Result.Ok && data != null, (int)resultCode, data));
            this.Finish();
        }
    }


    protected override void OnDestroy()
    {
        // the back gesture dismisses the dialog without any result - without this the caller would wait forever
        Complete(new AirPlayProjectionConsent(false, (int)Result.Canceled, null));
        base.OnDestroy();
    }


    static void Complete(AirPlayProjectionConsent consent)
        => Interlocked.Exchange(ref pending, null)?.TrySetResult(consent);
}


/// <summary>The MediaProjection consent dialog's answer.</summary>
/// <param name="Granted">Whether the user allowed the capture.</param>
/// <param name="ResultCode">The activity result code, which <c>getMediaProjection</c> needs back verbatim.</param>
/// <param name="Data">The consent token intent, which <c>getMediaProjection</c> also needs verbatim.</param>
internal sealed record AirPlayProjectionConsent(bool Granted, int ResultCode, Intent? Data);
