using System;
using System.Threading;
using System.Threading.Tasks;

namespace Shiny.BluetoothLE;

static class RxExtensions
{
    /// <summary>
    /// A handy way for replying and completing an observer - common for single valued observables
    /// </summary>
    public static void Respond<T>(this IObserver<T> ob, T value)
    {
        ob.OnNext(value);
        ob.OnCompleted();
    }


    /// <summary>
    /// Converts an IObservable to a Task, completing on the first value or error
    /// </summary>
    /// <remarks>
    /// Unlike Rx's own ToTask this completes on the FIRST value (the BLE operations are single valued, and a
    /// notification stream never completes). A sequence that completes without a value faults the task with an
    /// <see cref="InvalidOperationException"/>, as Rx does - before, the task never finished, so an operation a
    /// platform answers with an empty sequence (Windows ReadRssi) hung its caller forever. The subscription and
    /// the token registration are both released when the task completes, and nothing is subscribed when the
    /// token is already cancelled.
    /// </remarks>
    public static Task<T> ToTask<T>(this IObservable<T> observable, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        var state = new ToTaskState<T>();
        if (cancellationToken.CanBeCanceled)
            state.Registration = cancellationToken.Register(static s => ((ToTaskState<T>)s!).Cancel(), state);

        try
        {
            var sub = observable.Subscribe(
                state.SetResult,
                state.SetException,
                state.SetCompleted
            );
            state.SetSubscription(sub);
        }
        catch (Exception ex)
        {
            state.SetException(ex);
        }

        return state.Task;
    }


    sealed class ToTaskState<T>
    {
        readonly TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly object sync = new();
        IDisposable? subscription;
        bool done;

        public Task<T> Task => this.tcs.Task;
        public CancellationTokenRegistration Registration { get; set; }


        public void SetResult(T value) => this.Finish(() => this.tcs.TrySetResult(value));
        public void SetException(Exception ex) => this.Finish(() => this.tcs.TrySetException(ex));
        public void Cancel() => this.Finish(() => this.tcs.TrySetCanceled());
        public void SetCompleted() => this.Finish(() => this.tcs.TrySetException(
            new InvalidOperationException("The operation completed without returning a value")
        ));


        public void SetSubscription(IDisposable sub)
        {
            bool dispose;
            lock (this.sync)
            {
                dispose = this.done;
                if (!dispose)
                    this.subscription = sub;
            }
            // the sequence finished (or was cancelled) during Subscribe - nothing else will release it
            if (dispose)
                sub.Dispose();
        }


        void Finish(Action complete)
        {
            IDisposable? sub;
            lock (this.sync)
            {
                if (this.done)
                    return;

                this.done = true;
                sub = this.subscription;
                this.subscription = null;
            }
            complete();
            sub?.Dispose();
            this.Registration.Dispose();
        }
    }
}
