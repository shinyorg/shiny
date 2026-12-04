using System.Globalization;
using System.Text;

namespace Shiny.AirPlay.Protocol.Rtsp;


/// <summary>
/// An RTSP (or HTTP - same wire format) request or response.
/// </summary>
internal sealed class RtspMessage
{
    public bool IsRequest { get; private init; }
    public string Method { get; private init; } = "";
    public string Uri { get; private init; } = "";
    public string Protocol { get; private init; } = "RTSP/1.0";
    public int StatusCode { get; private init; }
    public string ReasonPhrase { get; private init; } = "";
    public RtspHeaders Headers { get; } = new();
    public byte[] Body { get; set; } = Array.Empty<byte>();


    public static RtspMessage Request(string method, string uri, string protocol = "RTSP/1.0")
        => new() { IsRequest = true, Method = method, Uri = uri, Protocol = protocol };


    public static RtspMessage Response(int statusCode, string reasonPhrase, string protocol = "RTSP/1.0")
        => new() { IsRequest = false, StatusCode = statusCode, ReasonPhrase = reasonPhrase, Protocol = protocol };


    public string? ContentType => this.Headers["Content-Type"];
    public int CSeq => int.TryParse(this.Headers["CSeq"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : 0;
    public string BodyText => Encoding.UTF8.GetString(this.Body);
    public bool IsSuccess => this.StatusCode >= 200 && this.StatusCode < 300;


    public RtspMessage WithBody(byte[] body, string contentType)
    {
        this.Body = body;
        this.Headers["Content-Type"] = contentType;
        return this;
    }


    public RtspMessage WithBody(string body, string contentType)
        => this.WithBody(Encoding.UTF8.GetBytes(body), contentType);


    public byte[] Serialize()
    {
        var sb = new StringBuilder();
        if (this.IsRequest)
            sb.Append(this.Method).Append(' ').Append(this.Uri).Append(' ').Append(this.Protocol).Append("\r\n");
        else
            sb.Append(this.Protocol).Append(' ').Append(this.StatusCode.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(this.ReasonPhrase).Append("\r\n");

        foreach (var (name, value) in this.Headers.Where(x => !x.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            sb.Append(name).Append(": ").Append(value).Append("\r\n");

        if (this.Body.Length > 0 || !this.IsRequest)
            sb.Append("Content-Length: ").Append(this.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");

        sb.Append("\r\n");

        var head = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[head.Length + this.Body.Length];
        head.CopyTo(result, 0);
        this.Body.CopyTo(result, head.Length);
        return result;
    }


    /// <summary>Parses the start line. Returns null for a malformed line.</summary>
    internal static RtspMessage? FromStartLine(string line)
    {
        var parts = line.Split(' ', 3);
        if (parts.Length < 2)
            return null;

        if (parts[0].StartsWith("RTSP/", StringComparison.Ordinal) || parts[0].StartsWith("HTTP/", StringComparison.Ordinal))
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
                return null;

            return Response(code, parts.Length > 2 ? parts[2] : "", parts[0]);
        }

        return parts.Length == 3 ? Request(parts[0], parts[1], parts[2]) : null;
    }


    public override string ToString() => this.IsRequest
        ? $"{this.Method} {this.Uri} (CSeq {this.CSeq}, {this.Body.Length} bytes)"
        : $"{this.StatusCode} {this.ReasonPhrase} (CSeq {this.CSeq}, {this.Body.Length} bytes)";
}


/// <summary>Ordered, case-insensitive headers.</summary>
internal sealed class RtspHeaders : IEnumerable<(string Name, string Value)>
{
    readonly List<(string Name, string Value)> items = new();

    public string? this[string name]
    {
        get
        {
            var idx = this.items.FindIndex(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return idx < 0 ? null : this.items[idx].Value;
        }
        set
        {
            var idx = this.items.FindIndex(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (value == null)
            {
                if (idx >= 0)
                    this.items.RemoveAt(idx);
            }
            else if (idx >= 0)
            {
                this.items[idx] = (this.items[idx].Name, value);
            }
            else
            {
                this.items.Add((name, value));
            }
        }
    }

    public void Add(string name, string value) => this.items.Add((name, value));
    public IEnumerator<(string Name, string Value)> GetEnumerator() => this.items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this.GetEnumerator();
}
