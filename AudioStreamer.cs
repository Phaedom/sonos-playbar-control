using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SonosCtl;

/// <summary>
/// Captures what Windows is playing (WASAPI loopback) and serves it live as uncompressed 16-bit 48 kHz WAV
/// over HTTP for the speaker to pull. Audio is sent at a strict real-time pace (padding silence when Windows
/// is quiet) because Sonos stalls on raw-PCM underruns, and the speaker's own buffer can be shrunk with Shift().
/// </summary>
public sealed partial class AudioStreamer : IDisposable
{
    public const string StreamPath = "/pcaudio.wav";
    public const int Rate = 48000, FrameBytes = 4, BytesPerMs = Rate * FrameBytes / 1000;
    const int JitterMs = 20;   // our smoothing buffer for capture timing jitter; 10 ms ran dry on the Playbar test, 15 ms held, 20 ms for margin
    const int MaxQueueMs = 150; // last resort if single-sample nudges can't keep up (e.g. a capture burst): drop back to JitterMs
    const int ChunkMs = 5;     // pacing granularity

    readonly WasapiRecorder recorder;
    readonly TcpListener listener = new(IPAddress.Any, 0);
    readonly List<Client> clients = [];
    readonly CancellationTokenSource cts = new();
    readonly IPAddress speaker, local;
    readonly Thread pacer;

    // Ring buffer between capture and pacer; guarded by lock(ring).
    readonly byte[] ring = new byte[Rate * FrameBytes]; // 1 s
    int ringStart, ringCount;
    bool primed;
    long shiftBytes; // pending latency change from Shift(), applied by the pacer
    long lastCapture;

    sealed class Client
    {
        public readonly Channel<byte[]> Ch = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        public long Written;
    }
    Client? latest;

    public bool SpeakerConnected => latest is not null;
    /// <summary>Times our side ran dry mid-audio, and times it dropped audio to undo clock drift (each is a tiny glitch).</summary>
    public int Underruns, DriftDrops;
    public string Url => $"http://{local}:{((IPEndPoint)listener.LocalEndpoint).Port}{StreamPath}";
    /// <summary>Seconds of audio actually handed to the speaker's current connection.</summary>
    public double SecondsDelivered => latest is { } c ? Interlocked.Read(ref c.Written) / (double)(Rate * FrameBytes) : 0;

    public AudioStreamer(string speakerIp)
    {
        speaker = IPAddress.Parse(speakerIp);
        local = LocalAddressFor(speaker);
        // Event-driven 10 ms packets; Windows converts any device format (rate, channels, float) to 48k/16-bit stereo for us.
        recorder = new WasapiRecorderBuilder().WithLoopbackCapture().WithEventSync().WithBufferLength(20)
            .WithFormat(new WaveFormat(Rate, 16, 2)).Build();
        if (recorder.WaveFormat is not { SampleRate: Rate, BitsPerSample: 16, Channels: 2 })
            throw new NotSupportedException($"Windows wouldn't provide 48 kHz 16-bit stereo audio (got {recorder.WaveFormat}).");
        recorder.DataAvailable += OnData;
        listener.Start();
        recorder.StartRecording();
        pacer = new Thread(Pace) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Audio pacer" };
        pacer.Start();
        _ = AcceptLoop();
    }

    /// <summary>Positive ms: drop that much audio so the speaker's buffer (and latency) shrinks. Negative: add it back.</summary>
    public void Shift(int ms) => Interlocked.Add(ref shiftBytes, (long)ms * BytesPerMs);

    double driftPpm;
    /// <summary>Send this many parts-per-million faster (+) or slower (−) than real time, to steer the speaker's buffer without skipping audio.</summary>
    public double DriftPpm { set => Volatile.Write(ref driftPpm, Math.Clamp(value, -500, 500)); }

    void OnData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        lock (ring)
        {
            Write(buffer, flags.HasFlag(AudioClientBufferFlags.Silent));
            lastCapture = Environment.TickCount64;
            if (ringCount > MaxQueueMs * BytesPerMs) { Discard(ringCount - JitterMs * BytesPerMs); DriftDrops++; }
        }
    }

    void Pace()
    {
        timeBeginPeriod(1); // 1 ms sleep resolution instead of 15.6 ms
        try
        {
            long prevTicks = Stopwatch.GetTimestamp(), lastNudge = 0;
            double dueFrames = 0;
            long sentFrames = 0;
            while (!cts.IsCancellationRequested)
            {
                Thread.Sleep(1);
                long shift = Interlocked.Exchange(ref shiftBytes, 0) / FrameBytes;
                sentFrames += shift; // skipping ahead starves the speaker's buffer by that much; going back refills it
                if (shift > 0) lock (ring) Discard((int)Math.Min(shift * FrameBytes, ringCount));

                // Real time, sped up or slowed by a few hundred ppm to track the speaker's clock (inaudible).
                long now = Stopwatch.GetTimestamp();
                dueFrames += (now - prevTicks) * (double)Rate / Stopwatch.Frequency * (1 + Volatile.Read(ref driftPpm) / 1e6);
                prevTicks = now;
                long n = (long)dueFrames - sentFrames;
                if (n < Rate / 1000 * ChunkMs) continue;
                n = Math.Min(n, Rate); // never more than 1 s in one go
                var chunk = new byte[n * FrameBytes]; // zeros = silence
                lock (ring)
                {
                    if (!primed && ringCount >= JitterMs * BytesPerMs) primed = true;
                    if (primed)
                    {
                        // Keep our buffer near JitterMs by dropping or repeating ONE sample at most every 20 ms
                        // (≤ 0.1 % speed change, inaudible) instead of skipping whole chunks.
                        int want = chunk.Length;
                        bool repeat = false;
                        if (Environment.TickCount64 - lastNudge >= 20)
                        {
                            if (ringCount > (JitterMs + 8) * BytesPerMs) { Discard(FrameBytes); lastNudge = Environment.TickCount64; }
                            else if (ringCount < (JitterMs - 8) * BytesPerMs && want > FrameBytes) { want -= FrameBytes; repeat = true; lastNudge = Environment.TickCount64; }
                        }
                        int got = Read(chunk.AsSpan(0, want));
                        if (got < want) { primed = false; if (Environment.TickCount64 - lastCapture < 50 && latest is not null) Underruns++; } // ran dry while Windows was playing and the speaker was listening
                        else if (repeat) chunk.AsSpan(want - FrameBytes, FrameBytes).CopyTo(chunk.AsSpan(want));
                    }
                }
                sentFrames += n;
                lock (clients) foreach (var c in clients) c.Ch.Writer.TryWrite(chunk);
            }
        }
        finally { timeEndPeriod(1); }
    }

    // ---- ring buffer (call under lock(ring)); sizes are always whole frames ----
    void Write(ReadOnlySpan<byte> src, bool silent)
    {
        if (src.Length > ring.Length) src = src[^ring.Length..];
        if (ringCount + src.Length > ring.Length) Discard(ringCount + src.Length - ring.Length);
        int pos = (ringStart + ringCount) % ring.Length, first = Math.Min(src.Length, ring.Length - pos);
        if (silent) { ring.AsSpan(pos, first).Clear(); ring.AsSpan(0, src.Length - first).Clear(); }
        else { src[..first].CopyTo(ring.AsSpan(pos)); src[first..].CopyTo(ring); }
        ringCount += src.Length;
    }

    int Read(Span<byte> dst)
    {
        int n = Math.Min(dst.Length, ringCount), first = Math.Min(n, ring.Length - ringStart);
        ring.AsSpan(ringStart, first).CopyTo(dst);
        ring.AsSpan(0, n - first).CopyTo(dst[first..]);
        Discard(n);
        return n;
    }

    void Discard(int n)
    {
        ringStart = (ringStart + n) % ring.Length;
        ringCount -= n;
    }

    // ---- HTTP ----
    async Task AcceptLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(cts.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Serve(tcp);
        }
    }

    async Task Serve(TcpClient tcp)
    {
        using var _ = tcp;
        // Only the selected speaker may pull the stream: it is the PC's live audio.
        if (tcp.Client.RemoteEndPoint is not IPEndPoint ep || !ep.Address.MapToIPv4().Equals(speaker)) return;
        tcp.NoDelay = true;
        var ns = tcp.GetStream();
        var client = new Client();
        try
        {
            var buf = new byte[4096];
            int n = 0;
            while (!Encoding.ASCII.GetString(buf, 0, n).Contains("\r\n\r\n"))
            {
                if (n == buf.Length) return;
                int r = await ns.ReadAsync(buf.AsMemory(n), cts.Token);
                if (r == 0) return;
                n += r;
            }
            var head = Encoding.ASCII.GetString(buf, 0, n);
            var req = head.Split("\r\n")[0].Split(' ');
            if (req.Length < 2 || req[1] != StreamPath)
            {
                await ns.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cts.Token);
                return;
            }
            // Sonos probes the end of a "file" for tags before playing; a live stream has no end, so refuse at once.
            if (RangeStart().Match(head) is { Success: true } m && m.Groups[1].Value != "0")
            {
                await ns.WriteAsync("HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */*\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), cts.Token);
                return;
            }
            await ns.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n"u8.ToArray(), cts.Token);
            if (req[0] == "HEAD") return;

            lock (clients) clients.Add(client); // join live: no backlog, so no added delay
            latest = client;
            await ns.WriteAsync(WavHeader(Rate), cts.Token);
            await foreach (var chunk in client.Ch.Reader.ReadAllAsync(cts.Token))
            {
                await ns.WriteAsync(chunk, cts.Token);
                Interlocked.Add(ref client.Written, chunk.Length);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
        finally { lock (clients) clients.Remove(client); }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?im)^range:\s*bytes=(\d+)-")]
    private static partial System.Text.RegularExpressions.Regex RangeStart();

    /// <summary>Stereo 16-bit PCM header with "unknown" (max) length, since the stream never ends.</summary>
    public static byte[] WavHeader(int rate)
    {
        var h = new byte[44];
        using var w = new BinaryWriter(new MemoryStream(h));
        w.Write("RIFF"u8); w.Write(uint.MaxValue); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write(uint.MaxValue - 36);
        return h;
    }

    static IPAddress LocalAddressFor(IPAddress remote)
    {
        // Connecting a UDP socket sends nothing; it just asks Windows which local address routes to the speaker.
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(remote, 1400);
        return ((IPEndPoint)s.LocalEndPoint!).Address;
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    public void Dispose()
    {
        cts.Cancel();
        recorder.DataAvailable -= OnData;
        try { recorder.StopRecording(); } catch (InvalidOperationException) { }
        recorder.Dispose();
        listener.Stop();
        lock (clients) foreach (var c in clients) c.Ch.Writer.TryComplete();
    }
}
