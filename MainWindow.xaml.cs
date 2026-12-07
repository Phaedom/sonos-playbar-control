using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SonosCtl;

public partial class MainWindow : Window
{
    static readonly string SavedIp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SonosCtl.lastip");

    Sonos? sonos;
    AudioStreamer? streamer;
    readonly Dictionary<string, Latest> senders = [];
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    bool syncing, polling, playing;
    long lastVolumeTouch;
    string? artUri;

    FrameworkElement[] EqControls => [Bass, Treble, Sub, Surround, MusicSurround, Delay, Loudness, Night, Speech, SurroundOn, SubOn];

    public MainWindow()
    {
        InitializeComponent();
        timer.Tick += async (_, _) => await Poll();
        Closed += (_, _) => StopStreaming();
        Loaded += async (_, _) =>
        {
            // Reconnect to the last speaker straight away; discovery runs after so startup isn't blocked on SSDP.
            if (File.Exists(SavedIp) && await Sonos.DescribeAsync(File.ReadAllText(SavedIp).Trim()) is { } s)
            {
                Speakers.Items.Add(s);
                Speakers.SelectedItem = s;
            }
            await Discover();
        };
    }

    async Task Discover()
    {
        Status.Text = "Searching for speakers…";
        var found = await Sonos.DiscoverAsync();
        foreach (var s in found)
            if (!Speakers.Items.OfType<Speaker>().Any(x => x.Ip == s.Ip)) Speakers.Items.Add(s);
        Status.Text = found.Count == 0 ? "No speakers found. Type the Playbar's IP address above and press Enter." : $"Found {found.Count} Sonos device(s).";
        if (sonos is null && (found.FirstOrDefault(s => s.Model.Contains("Playbar", StringComparison.OrdinalIgnoreCase)) ?? found.FirstOrDefault()) is { } pick)
            Speakers.SelectedItem = pick;
    }

    async Task Connect(Speaker s)
    {
        timer.Stop();
        StopStreaming();
        PcAudio.IsChecked = false;
        sonos = new Sonos(s);
        senders.Clear();
        artUri = null;
        File.WriteAllText(SavedIp, s.Ip);
        Status.Text = $"Connected to {s.Name} ({s.Model}).";
        await LoadEq();
        Main.IsEnabled = true;
        await Poll();
        timer.Start();
    }

    async Task LoadEq()
    {
        if (sonos is not { } s) return;
        var values = await Task.WhenAll(EqControls.Select(async c =>
        {
            try { return (int?)await s.Get((string)c.Tag); }
            catch { return null; } // not supported on this speaker/setup
        }));
        syncing = true;
        foreach (var (c, v) in EqControls.Zip(values))
        {
            ((c.Parent as DockPanel) ?? c).Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
            if (v is int x) SetControl(c, x);
        }
        syncing = false;
    }

    async Task Poll()
    {
        if (polling || sonos is not { } s) return;
        polling = true;
        try
        {
            var state = s.State();
            var track = s.Track();
            var vol = s.Get("Volume");
            var mute = s.Get("Mute");
            await Task.WhenAll(state, track, vol, mute);
            if (s != sonos) return; // switched speaker meanwhile

            syncing = true;
            playing = state.Result is "PLAYING" or "TRANSITIONING";
            PlayBtn.Content = playing ? "" : "";
            StateText.Text = state.Result.Replace('_', ' ').ToLowerInvariant();
            // Don't fight the user: skip volume while they're dragging or just changed it.
            if (!Volume.IsMouseCaptureWithin && Environment.TickCount64 - lastVolumeTouch > 2000) Volume.Value = vol.Result;
            SetControl(Mute, mute.Result);
            var (title, sub, art) = track.Result;
            TrackTitle.Text = title;
            TrackSub.Text = sub;
            if (art != artUri)
            {
                artUri = art;
                Art.Source = art is not null && Uri.TryCreate(art, UriKind.Absolute, out var u) ? new BitmapImage(u) : null;
            }
        }
        catch (Exception e) { Status.Text = e.Message; }
        finally { syncing = false; polling = false; }
    }

    void SetControl(FrameworkElement c, int v)
    {
        if (c is RangeBase r) r.Value = v;
        else if (c is ToggleButton t) t.IsChecked = v != 0;
        if (c == Mute) Mute.Content = v != 0 ? "" : "";
    }

    void Send(string what, int v)
    {
        if (sonos is not { } s) return;
        if (what == "Volume") lastVolumeTouch = Environment.TickCount64;
        if (!senders.TryGetValue(what, out var l))
            senders[what] = l = new Latest(x => s.Set(what, x), e => Status.Text = e.Message);
        l.Push(v);
    }

    async void Do(Func<Sonos, Task> action)
    {
        if (sonos is not { } s) return;
        try { await action(s); await Poll(); }
        catch (Exception e) { Status.Text = e.Message; }
    }

    // ---- UI events ----
    void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!syncing && sender is FrameworkElement c) Send((string)c.Tag, (int)Math.Round(e.NewValue));
    }

    void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton t) return;
        var v = t.IsChecked == true ? 1 : 0;
        SetControl(t, v);
        Send((string)t.Tag, v);
    }

    void Play_Click(object sender, RoutedEventArgs e) => Do(s => playing ? s.Pause() : s.Play());
    void Prev_Click(object sender, RoutedEventArgs e) => Do(s => s.Previous());
    void Next_Click(object sender, RoutedEventArgs e) => Do(s => s.Next());
    void Tv_Click(object sender, RoutedEventArgs e) => Do(s => s.SwitchToTv());

    async void PcAudio_Click(object sender, RoutedEventArgs e)
    {
        StopStreaming();
        if (PcAudio.IsChecked != true || sonos is not { } s) return;
        try
        {
            var st = streamer = new AudioStreamer(s.Speaker.Ip);
            await s.PlayUrl(st.Url);
            Status.Text = "Streaming PC audio. Measuring the speaker's buffer…";
            await Poll();
            await TuneLatency(s, st);
        }
        catch (Exception ex)
        {
            var blocked = streamer is { SpeakerConnected: false } && ex is TaskCanceledException or InvalidOperationException;
            StopStreaming();
            PcAudio.IsChecked = false;
            Status.Text = blocked
                ? "The speaker couldn't reach this PC. Allow Sonos Control through Windows Firewall (Private networks), then try again."
                : ex.Message;
        }
    }

    /// <summary>
    /// Keeps the speaker's buffer near the target: buffer = audio delivered − audio played.
    /// Sonos holds ~1–2 s by default; dropping the excess (once) removes that much delay.
    /// </summary>
    async Task TuneLatency(Sonos s, AudioStreamer st)
    {
        await Task.Delay(1500);
        double? prev = null;
        int hiccups = 0;
        while (streamer == st)
        {
            var buf = await MeasureBuffer(s, st);
            if (streamer != st) return;
            if (buf is double b)
            {
                int ms = (int)(b * 1000), target = (int)BufferTarget.Value, err = ms - target;
                // The buffer can only jump UP if the speaker stopped playing for a moment (ran dry): that was an
                // audible hiccup, so keep 10 ms more from now on. Speed steering alone moves it < 2 ms per pass.
                if (prev is double p && ms - p > 12 && Math.Abs(err) < 100)
                {
                    hiccups++;
                    if (target < BufferTarget.Maximum) BufferTarget.Value = target += 10;
                    err = ms - target;
                }
                if (Math.Abs(err) > 40) { st.Shift(err); st.DriftPpm = 0; prev = null; } // start-up or slider moved: one jump
                else { st.DriftPpm = -err * 30; prev = ms; } // 10 ms off → 300 ppm: corrected over ~30 s, inaudibly
                Status.Text = $"Streaming PC audio · speaker buffer {ms} ms (target {target})"
                    + (hiccups > 0 ? $" · speaker hiccups {hiccups}" : "")
                    + (st.Underruns + st.DriftDrops > 0 ? $" · PC glitches {st.Underruns + st.DriftDrops}" : "");
            }
            await Task.Delay(2000);
        }
    }

    /// <summary>
    /// Catches Sonos's 1 s position counter ticking over: at that instant played time is exact, so
    /// buffer = delivered − position. Polls fast only around the expected tick; median of 3 ticks.
    /// </summary>
    static async Task<double?> MeasureBuffer(Sonos s, AudioStreamer st)
    {
        var samples = new List<double>();
        int? last = null;
        double lastAt = 0;
        long tickAt = 0; // Environment.TickCount64 of the last tick seen
        for (var end = Environment.TickCount64 + 5000; samples.Count < 3 && Environment.TickCount64 < end;)
        {
            double before = st.SecondsDelivered;
            int pos;
            try { pos = await s.PositionSeconds(); } catch { return null; }
            double at = (before + st.SecondsDelivered) / 2;
            if (last is int l && pos == l + 1)
            {
                samples.Add((lastAt + at) / 2 - pos); // the tick fell between the two polls
                tickAt = Environment.TickCount64;
            }
            (last, lastAt) = (pos, at);
            var untilNext = tickAt == 0 ? 0 : tickAt + 960 - Environment.TickCount64;
            await Task.Delay(untilNext > 5 ? (int)untilNext : 5);
            if (untilNext > 5) last = null; // the sample before the sleep is too old to bracket a tick
        }
        if (samples.Count == 0) return null;
        samples.Sort();
        return samples[samples.Count / 2];
    }


    void StopStreaming()
    {
        streamer?.Dispose();
        streamer = null;
    }

    void Reset_Click(object sender, RoutedEventArgs e) => Do(async s =>
    {
        // Sonos app defaults. Speaker-specific extras (sub/surround) are left alone.
        foreach (var (k, v) in new[] { ("Bass", 0), ("Treble", 0), ("Loudness", 1), ("NightMode", 0), ("DialogLevel", 0) })
            try { await s.Set(k, v); } catch { /* unsupported on this model */ }
        await LoadEq();
    });

    async void Refresh_Click(object sender, RoutedEventArgs e) => await Discover();

    async void Speakers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Speakers.SelectedItem is Speaker s && s.Ip != sonos?.Speaker.Ip)
            try { await Connect(s); } catch (Exception ex) { Status.Text = ex.Message; }
    }

    async void Speakers_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var ip = Speakers.Text.Trim();
        if (await Sonos.DescribeAsync(ip) is not { } s) { Status.Text = $"No Sonos speaker answered at '{ip}'."; return; }
        if (Speakers.Items.OfType<Speaker>().FirstOrDefault(x => x.Ip == s.Ip) is { } existing) s = existing;
        else Speakers.Items.Add(s);
        Speakers.SelectedItem = s;
    }
}

/// <summary>
/// Coalesces rapid changes (slider drags) into at most one request in flight per setting,
/// always finishing on the latest value. Lowest perceived latency without flooding the speaker.
/// Runs on the UI thread, so no locking is needed.
/// </summary>
sealed class Latest(Func<int, Task> send, Action<Exception> onError)
{
    int? pending;
    bool busy;

    public async void Push(int v)
    {
        pending = v;
        if (busy) return;
        busy = true;
        try
        {
            while (pending is int p) { pending = null; await send(p); }
        }
        catch (Exception e) { pending = null; onError(e); }
        finally { busy = false; }
    }
}
