using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Shiny.AirPlay.Protocol.Rtsp;


/// <summary>
/// Sends RTSP requests over a connection, one at a time, and matches each response to its request by CSeq.
/// Handles RAOP digest authentication (401 + WWW-Authenticate) when a password is supplied.
/// </summary>
/// <remarks>
/// Once a request is on the wire its exchange runs to the end even if the caller cancels: abandoning it would leave
/// its response - or half of an encrypted HAP frame - for the next request to read. The caller just stops waiting.
/// </remarks>
internal sealed class RtspClient : IAsyncDisposable
{
    /// <summary>How long one request/response exchange may take before the connection is given up on.</summary>
    internal static TimeSpan ExchangeTimeout { get; set; } = TimeSpan.FromSeconds(30);

    readonly SemaphoreSlim requestLock = new(1, 1);
    readonly CancellationTokenSource lifetime = new();
    readonly ILogger logger;
    int cseq;
    bool broken;
    string? digestRealm;
    string? digestNonce;


    public RtspClient(RtspConnection connection, ILogger logger)
    {
        this.Connection = connection;
        this.logger = logger;
    }


    public RtspConnection Connection { get; }

    /// <summary>Headers added to every request (DACP-ID, Active-Remote, Client-Instance, User-Agent...).</summary>
    public RtspHeaders DefaultHeaders { get; } = new();

    public string? Password { get; set; }
    public string DigestUser { get; set; } = "iTunes";


    public async Task<RtspMessage> Send(RtspMessage request, CancellationToken ct, bool throwOnError = true)
    {
        await this.requestLock.WaitAsync(ct).ConfigureAwait(false);

        // Exchange owns the lock from here and releases it when the device has answered
        var exchange = this.Exchange(request, throwOnError);
        try
        {
            return await exchange.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !exchange.IsCompleted)
        {
            // nobody awaits it any more - observe a later failure so it is not reported as unobserved
            _ = exchange.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            throw;
        }
    }


    async Task<RtspMessage> Exchange(RtspMessage request, bool throwOnError)
    {
        try
        {
            if (this.broken)
                throw new AirPlayException("The connection to the device is no longer usable - an earlier request timed out");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(this.lifetime.Token);
            timeout.CancelAfter(ExchangeTimeout);
            try
            {
                return await this.Authenticate(request, throwOnError, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!this.lifetime.IsCancellationRequested)
            {
                // we may have stopped in the middle of a message - nothing after this can be read reliably
                this.broken = true;
                throw new AirPlayException($"The device did not answer {request.Method} {request.Uri} in time");
            }
        }
        finally
        {
            this.requestLock.Release();
        }
    }


    async Task<RtspMessage> Authenticate(RtspMessage request, bool throwOnError, CancellationToken ct)
    {
        var response = await this.SendOnce(request, ct).ConfigureAwait(false);
        if (response.StatusCode == 401 && this.Password != null && this.digestNonce == null)
        {
            this.ParseChallenge(response.Headers["WWW-Authenticate"]);
            if (this.digestNonce != null)
                response = await this.SendOnce(request, ct).ConfigureAwait(false);
        }

        if (response.StatusCode == 401)
            throw new AirPlayAuthenticationException(this.Password == null
                ? "The device requires a password - set AirPlayConnectOptions.Password"
                : "The device rejected the password");

        if (throwOnError && !response.IsSuccess)
            throw new AirPlayException($"{request.Method} {request.Uri} failed - {response.StatusCode} {response.ReasonPhrase}");

        return response;
    }


    async Task<RtspMessage> SendOnce(RtspMessage request, CancellationToken ct)
    {
        var expected = ++this.cseq;
        request.Headers["CSeq"] = expected.ToString(CultureInfo.InvariantCulture);
        foreach (var (name, value) in this.DefaultHeaders.Where(h => request.Headers[h.Name] == null))
            request.Headers[name] = value;

        if (this.digestNonce != null && this.Password != null)
            request.Headers["Authorization"] = this.BuildAuthorization(request.Method, request.Uri);

        this.logger.LogTrace("RTSP > {Request}", request);
        await this.Connection.Write(request, ct).ConfigureAwait(false);

        RtspMessage? response = null;
        while (response == null)
        {
            var message = await this.Connection.Read(ct).ConfigureAwait(false)
                ?? throw new AirPlayException($"The device closed the connection during {request.Method}");

            this.logger.LogTrace("RTSP < {Response}", message);
            response = MatchResponse(message, expected);
            if (response == null)
                this.logger.LogDebug("Discarding a stale RTSP response (CSeq {CSeq}, expecting {Expected})", message.Headers["CSeq"], expected);
        }
        return response;
    }


    /// <summary>
    /// The response to request <paramref name="expected"/>, or null for a stale one left by an earlier request. A
    /// response without a (numeric) CSeq is taken as ours; one from the future means the conversation is out of step.
    /// </summary>
    internal static RtspMessage? MatchResponse(RtspMessage message, int expected)
    {
        var header = message.Headers["CSeq"];
        if (header == null || !int.TryParse(header, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cseq) || cseq == expected)
            return message;

        if (cseq < expected)
            return null;

        throw new AirPlayException($"The device answered request {cseq} while request {expected} was outstanding");
    }


    void ParseChallenge(string? header)
    {
        if (header == null || !header.StartsWith("Digest", StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var part in header[6..].Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2)
            {
                var key = kv[0].Trim();
                var value = kv[1].Trim().Trim('"');
                if (key.Equals("realm", StringComparison.OrdinalIgnoreCase))
                    this.digestRealm = value;
                else if (key.Equals("nonce", StringComparison.OrdinalIgnoreCase))
                    this.digestNonce = value;
            }
        }
    }


    string BuildAuthorization(string method, string uri)
    {
        var ha1 = Md5Hex($"{this.DigestUser}:{this.digestRealm}:{this.Password}");
        var ha2 = Md5Hex($"{method}:{uri}");
        var response = Md5Hex($"{ha1}:{this.digestNonce}:{ha2}");
        return $"Digest username=\"{this.DigestUser}\", realm=\"{this.digestRealm}\", nonce=\"{this.digestNonce}\", uri=\"{uri}\", response=\"{response}\"";
    }


    /// <summary>Lowercase hex MD5, as RFC 2617 specifies (receivers compare case-insensitively).</summary>
    internal static string Md5Hex(string value)
        => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));


    public async ValueTask DisposeAsync()
    {
        // ends any exchange still running; the semaphore is not disposed because that exchange releases it on the way out
        this.lifetime.Cancel();
        await this.Connection.DisposeAsync().ConfigureAwait(false);
    }
}
