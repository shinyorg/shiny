using System;
using System.Threading.Tasks;

namespace Shiny.BluetoothLE.Hosting;


/// <summary>
/// Disposable handle to a listening L2CAP PSM. Dispose to close the listener.
/// </summary>
public struct L2CapInstance : IDisposable
{
    // a listener created without a completion signal never reports that it ended
    static readonly Task NoCompletion = new TaskCompletionSource().Task;

    readonly Action onDispose;
    readonly Task? completion;


    /// <summary>
    /// Creates a new instance bound to the supplied PSM and disposal action.
    /// </summary>
    /// <param name="psm">The assigned protocol/service multiplexer.</param>
    /// <param name="onDispose">Action invoked when the instance is disposed.</param>
    public L2CapInstance(ushort psm, Action onDispose)
    {
        this.Psm = psm;
        this.onDispose = onDispose;
    }


    /// <summary>
    /// Creates a new instance bound to the supplied PSM and disposal action, with a task that reports when the
    /// listener stops accepting channels.
    /// </summary>
    /// <param name="psm">The assigned protocol/service multiplexer.</param>
    /// <param name="onDispose">Action invoked when the instance is disposed.</param>
    /// <param name="completion">See <see cref="Completion"/>.</param>
    public L2CapInstance(ushort psm, Action onDispose, Task completion)
    {
        this.Psm = psm;
        this.onDispose = onDispose;
        this.completion = completion;
    }


    /// <summary>
    /// Gets the protocol/service multiplexer assigned by the platform.
    /// </summary>
    public ushort Psm { get; }

    /// <summary>
    /// Completes when the listener stops accepting channels: successfully once it is disposed or closed, or faulted
    /// with the last error when it gave up after repeated accept failures (Bluetooth switched off, for one). A
    /// listener that has ended no longer takes channels - open a new one, the PSM is not coming back. Never completes
    /// for a listener the platform cannot watch.
    /// </summary>
    public Task Completion => this.completion ?? NoCompletion;

    /// <summary>
    /// Closes the L2CAP listener.
    /// </summary>
    public void Dispose() => this.onDispose.Invoke();
}
