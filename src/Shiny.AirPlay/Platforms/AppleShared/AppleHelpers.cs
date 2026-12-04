using System.Runtime.Versioning;
using AVFoundation;
using CoreFoundation;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.AirPlay.Infrastructure;

namespace Shiny.AirPlay;


/// <summary>Runs work on the main thread from any thread.</summary>
internal static class AppleMainThread
{
    public static Task<T> Run<T>(Func<T> func)
    {
        if (NSThread.Current.IsMainThread)
        {
            try
            {
                return Task.FromResult(func());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            try
            {
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }


    public static Task Run(Action action) => Run(() =>
    {
        action();
        return true;
    });


    /// <summary>Synchronously reads a value on the main thread. Only for cheap property reads.</summary>
    public static T Get<T>(Func<T> func)
    {
        if (NSThread.Current.IsMainThread)
            return func();

        var result = default(T)!;
        DispatchQueue.MainQueue.DispatchSync(() => result = func());
        return result;
    }
}


/// <summary>
/// The 27 SDKs obsoleted the void <c>AVAudioPlayerNode.Play()</c> and <c>AVAudioEngine.Connect(...)</c> in favour
/// of NSError-returning overloads that only exist on 27+. These pick the right one.
/// </summary>
internal static class AvAudioCompat
{
    [SupportedOSPlatformGuard("ios27.0")]
    [SupportedOSPlatformGuard("maccatalyst27.0")]
    [SupportedOSPlatformGuard("macos27.0")]
    static bool Is27 =>
#if MACOS
        OperatingSystem.IsMacOSVersionAtLeast(27);
#elif MACCATALYST
        OperatingSystem.IsMacCatalystVersionAtLeast(27);
#else
        OperatingSystem.IsIOSVersionAtLeast(27);
#endif


    public static void Play(AVAudioPlayerNode player)
    {
        if (Is27)
        {
            if (!player.Play(out var error))
                throw new AirPlayException($"The audio player node would not start - {error?.LocalizedDescription ?? "unknown error"}");
        }
        else
        {
            player.Play();
        }
    }


    public static void Connect(AVAudioEngine engine, AVAudioNode source, AVAudioNode destination, AVAudioFormat format)
    {
        if (Is27)
        {
            if (!engine.Connect(source, destination, format, out var error))
                throw new AirPlayException($"The audio engine refused the connection - {error?.LocalizedDescription ?? "unknown error"}");
        }
        else
        {
            engine.Connect(source, destination, format);
        }
    }
}


/// <summary>
/// A reference-counted resource: the first <see cref="Acquire"/> runs <c>begin</c>, the last handle disposed
/// runs <c>end</c>. Each handle releases once, however often it is disposed.
/// </summary>
internal sealed class RefCountedWork(Action begin, Action end, ILogger logger)
{
    readonly object sync = new();
    int count;


    public IDisposable Acquire(AirPlayBackgroundWork work)
    {
        lock (this.sync)
        {
            if (this.count == 0)
                begin();

            this.count++;
            logger.BackgroundWorkStarted(work, this.count);
        }
        return new Handle(this);
    }


    void Release()
    {
        lock (this.sync)
        {
            this.count--;
            logger.BackgroundWorkReleased(this.count);

            if (this.count == 0)
                end();
        }
    }


    sealed class Handle(RefCountedWork owner) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                owner.Release();
        }
    }
}


#if IOS || MACCATALYST
/// <summary>
/// The Playback audio session, shared by <see cref="AvAudioEngineOutput"/> and background work: active while
/// anything holds it, deactivated when the last holder lets go.
/// </summary>
internal static class AppleAudioSession
{
    static readonly object sync = new();
    static int count;


    public static IDisposable Acquire(ILogger logger)
    {
        lock (sync)
        {
            if (count == 0)
                Activate(logger);

            count++;
        }
        return new Handle(logger);
    }


    static void Activate(ILogger logger)
    {
        var session = AVAudioSession.SharedInstance();
        var error = session.SetCategory(AVAudioSessionCategory.Playback);
        if (error != null)
            logger.AudioSessionFailed(new NSErrorException(error));

        error = session.SetActive(true);
        if (error != null)
            logger.AudioSessionFailed(new NSErrorException(error));
    }


    static void Release(ILogger logger)
    {
        lock (sync)
        {
            count--;
            if (count == 0)
            {
                // let other apps' audio resume rather than leaving them ducked / interrupted
                var error = AVAudioSession.SharedInstance().SetActive(false, AVAudioSessionSetActiveOptions.NotifyOthersOnDeactivation);
                if (error != null)
                    logger.AudioSessionFailed(new NSErrorException(error));
            }
        }
    }


    sealed class Handle(ILogger logger) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                Release(logger);
        }
    }
}
#endif
