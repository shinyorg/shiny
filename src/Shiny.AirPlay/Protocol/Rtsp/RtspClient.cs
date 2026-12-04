using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Shiny.AirPlay.Protocol.Rtsp;


/// <summary>
/// Sends RTSP requests over a connection and matches responses by order. Handles RAOP digest
/// authentication (401 + WWW-Authenticate) when a password is supplied.
/// </summary>
internal sealed class RtspClient : IAsyncDisposable
{
    readonly SemaphoreSlim requestLock = new(1, 1);
    readonly ILogger logger;
    int cseq;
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
        try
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
        finally
        {
            this.requestLock.Release();
        }
    }


    async Task<RtspMessage> SendOnce(RtspMessage request, CancellationToken ct)
    {
        request.Headers["CSeq"] = (++this.cseq).ToString(CultureInfo.InvariantCulture);
        foreach (var (name, value) in this.DefaultHeaders.Where(h => request.Headers[h.Name] == null))
            request.Headers[name] = value;

        if (this.digestNonce != null && this.Password != null)
            request.Headers["Authorization"] = this.BuildAuthorization(request.Method, request.Uri);

        this.logger.LogTrace("RTSP > {Request}", request);
        await this.Connection.Write(request, ct).ConfigureAwait(false);

        var response = await this.Connection.Read(ct).ConfigureAwait(false)
            ?? throw new AirPlayException($"The device closed the connection during {request.Method}");

        this.logger.LogTrace("RTSP < {Response}", response);
        return response;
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
        await this.Connection.DisposeAsync().ConfigureAwait(false);
        this.requestLock.Dispose();
    }
}
