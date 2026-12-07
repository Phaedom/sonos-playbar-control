using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace SonosCtl;

public record Speaker(string Ip, string Name, string Model, string Uuid)
{
    public override string ToString() => $"{Name} · {Model} · {Ip}";
}

/// <summary>Talks to a Sonos player over its local UPnP/SOAP API (port 1400).</summary>
public sealed class Sonos(Speaker speaker)
{
    // One pooled keep-alive client: avoids a TCP handshake per command, which is most of the latency.
    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        UseProxy = false,
    }) { Timeout = TimeSpan.FromSeconds(15) }; // Play on a new stream waits until the speaker has fetched and buffered it

    const string Av = "AVTransport", Rc = "RenderingControl";
    static readonly (string, object) I0 = ("InstanceID", 0), Master = ("Channel", "Master");

    public Speaker Speaker { get; } = speaker;

    // shortcut: SSDP goes out on the default network interface only; on multi-NIC PCs type the IP instead.
    public static async Task<List<Speaker>> DiscoverAsync(int ms = 1500)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        var msg = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n");
        var group = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
        await udp.SendAsync(msg, group);
        await udp.SendAsync(msg, group); // UDP is lossy; a second probe is cheap
        var ips = new HashSet<string>();
        using var cts = new CancellationTokenSource(ms);
        try { while (true) ips.Add((await udp.ReceiveAsync(cts.Token)).RemoteEndPoint.Address.ToString()); }
        catch (OperationCanceledException) { }
        var found = await Task.WhenAll(ips.Select(DescribeAsync));
        return [.. found.OfType<Speaker>().OrderBy(s => s.Name)];
    }

    public static async Task<Speaker?> DescribeAsync(string ip)
    {
        if (!IPAddress.TryParse(ip, out _)) return null;
        try
        {
            var x = XDocument.Parse(await Http.GetStringAsync($"http://{ip}:1400/xml/device_description.xml"));
            string V(string n) => x.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "";
            return new Speaker(ip, V("roomName"), V("modelName"), V("UDN").Replace("uuid:", ""));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { return null; }
    }

    // ---- standard controls ----
    public Task Play() => Call(Av, "Play", I0, ("Speed", 1));
    public Task Pause() => Call(Av, "Pause", I0);
    public Task Next() => Call(Av, "Next", I0);
    public Task Previous() => Call(Av, "Previous", I0);
    public Task SwitchToTv() => Call(Av, "SetAVTransportURI", I0, ("CurrentURI", $"x-sonos-htastream:{Speaker.Uuid}:spdif"), ("CurrentURIMetaData", ""));
    public async Task PlayUrl(string url)
    {
        await Call(Av, "SetAVTransportURI", I0, ("CurrentURI", url), ("CurrentURIMetaData", ""));
        await Play();
    }
    /// <summary>Whole seconds played of the current track (Sonos only reports 1 s resolution).</summary>
    public async Task<int> PositionSeconds() =>
        (int)TimeSpan.Parse(await Val(Av, "GetPositionInfo", "RelTime", I0), CultureInfo.InvariantCulture).TotalSeconds;
    public Task<string> State() => Val(Av, "GetTransportInfo", "CurrentTransportState", I0);

    public async Task<(string Title, string Sub, string? Art)> Track()
    {
        var r = await Call(Av, "GetPositionInfo", I0);
        return ParseTrack(r.Element("TrackURI")?.Value ?? "", r.Element("TrackMetaData")?.Value ?? "", Speaker.Ip, Speaker.Name);
    }

    // ---- volume + EQ: one name per setting, matching the control's Tag in the UI ----
    public Task Set(string what, int v) => what switch
    {
        "Volume" or "Mute" or "Loudness" => Call(Rc, "Set" + what, I0, Master, ("Desired" + what, v)),
        "Bass" or "Treble" => Call(Rc, "Set" + what, I0, ("Desired" + what, v)),
        _ => Call(Rc, "SetEQ", I0, ("EQType", what), ("DesiredValue", v)), // NightMode, DialogLevel, SubGain, AudioDelay…
    };

    public async Task<int> Get(string what) => int.Parse(what switch
    {
        "Volume" or "Mute" or "Loudness" => await Val(Rc, "Get" + what, "Current" + what, I0, Master),
        "Bass" or "Treble" => await Val(Rc, "Get" + what, "Current" + what, I0),
        _ => await Val(Rc, "GetEQ", "CurrentValue", I0, ("EQType", what)),
    }, CultureInfo.InvariantCulture);

    // ---- SOAP plumbing ----
    async Task<string> Val(string svc, string action, string output, params (string, object)[] args) =>
        (await Call(svc, action, args)).Element(output)?.Value ?? throw new InvalidOperationException($"{action}: no {output}");

    async Task<XElement> Call(string svc, string action, params (string, object)[] args)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://{Speaker.Ip}:1400/MediaRenderer/{svc}/Control")
        {
            Content = new StringContent(Envelope(action, svc, args), Encoding.UTF8, "text/xml"),
        };
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"urn:schemas-upnp-org:service:{svc}:1#{action}\"");
        using var res = await Http.SendAsync(req);
        var body = await res.Content.ReadAsStringAsync();
        var doc = XDocument.Parse(body);
        if (!res.IsSuccessStatusCode)
        {
            var code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value;
            throw new InvalidOperationException($"{action} failed (UPnP error {code ?? ((int)res.StatusCode).ToString()})");
        }
        return doc.Descendants().First(e => e.Name.LocalName == action + "Response");
    }

    static string Envelope(string action, string svc, (string, object)[] args) =>
        "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>"
        + $"<u:{action} xmlns:u=\"urn:schemas-upnp-org:service:{svc}:1\">"
        + string.Concat(args.Select(a => $"<{a.Item1}>{SecurityElement.Escape(Convert.ToString(a.Item2, CultureInfo.InvariantCulture))}</{a.Item1}>"))
        + $"</u:{action}></s:Body></s:Envelope>";

    static (string Title, string Sub, string? Art) ParseTrack(string uri, string meta, string ip, string room)
    {
        if (uri.StartsWith("x-sonos-htastream")) return ("TV", room, null);
        if (uri.EndsWith(AudioStreamer.StreamPath)) return ("PC audio", "Streaming from this computer", null);
        if (meta is "" or "NOT_IMPLEMENTED") return ("Nothing playing", "", null);
        var d = XDocument.Parse(meta);
        string V(string n) => d.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "";
        var art = V("albumArtURI");
        if (art.StartsWith('/')) art = $"http://{ip}:1400{art}";
        var sub = string.Join(" — ", new[] { V("creator"), V("album"), V("streamContent") }.Where(s => s != ""));
        return (V("title") is "" ? "Unknown" : V("title"), sub, art == "" ? null : art);
    }

    public static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("Self-test failed: " + what); }
        const string didl = "<DIDL-Lite xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\"><item><dc:title>Song</dc:title><dc:creator>Artist</dc:creator><upnp:album>Album</upnp:album><upnp:albumArtURI>/getaa?u=x</upnp:albumArtURI></item></DIDL-Lite>";
        Check(ParseTrack("x-file-cifs://a", didl, "1.2.3.4", "Room") == ("Song", "Artist — Album", "http://1.2.3.4:1400/getaa?u=x"), "DIDL parse");
        Check(ParseTrack("x-sonos-htastream:RINCON_1:spdif", "", "1.2.3.4", "Living").Title == "TV", "TV input");
        Check(ParseTrack("", "NOT_IMPLEMENTED", "1.2.3.4", "R").Title == "Nothing playing", "empty");
        Check(ParseTrack("http://10.0.0.2:5000" + AudioStreamer.StreamPath, "", "1.2.3.4", "R").Title == "PC audio", "PC stream");
        var wav = AudioStreamer.WavHeader(48000);
        Check(wav.Length == 44 && BitConverter.ToInt32(wav, 24) == 48000 && BitConverter.ToInt32(wav, 28) == 192000 && Encoding.ASCII.GetString(wav, 36, 4) == "data", "WAV header");
        var env = Envelope("SetEQ", Rc, [("EQType", "<&>"), ("DesiredValue", -3)]);
        Check(env.Contains("<EQType>&lt;&amp;&gt;</EQType>") && env.Contains("<DesiredValue>-3</DesiredValue>"), "envelope escape");
    }
}
