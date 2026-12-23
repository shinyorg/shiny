using System;
using System.Threading.Tasks;
using Android.App;
using Firebase.Messaging;

namespace Shiny.Push;


[Android.App.Service(Exported = true)]
[IntentFilter(new[] { IntentAction })]
public class ShinyFirebaseService : FirebaseMessagingService
{
    public const string IntentAction = "com.google.firebase.MESSAGING_EVENT";

    // completes once the IPushMessageHandlers are done with the message (the push delegates run on after it).
    // OnMessageReceived runs on FCM's worker thread and the process may be let go as soon as it returns, so a handler
    // that claims the message (e.g. a location query) is waited for - within FCM's budget for a high-priority message.
    internal static Func<RemoteMessage, Task>? MessageReceived { get; set; }
    public override void OnMessageReceived(RemoteMessage message)
    {
        var task = MessageReceived?.Invoke(message);
        try
        {
            task?.Wait(IPushMessageHandler.AndroidHandlerBudget);
        }
        catch (Exception)
        {
            // logged by the push manager - nothing may escape onto FCM's thread
        }
    }

    internal static Action<string>? NewToken { get; set; }
    public override void OnNewToken(string token)
        => NewToken?.Invoke(token);
}
