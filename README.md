<p align="center"><img src="assets/icon-256.png" width="96" alt="Sonos Control icon"></p>

# Sonos Control

A small, fast Windows 11 app for controlling a Sonos soundbar (built and tested on an original **Sonos Playbar**) over your local network — and for playing your **PC's audio** on it with as little delay as Sonos allows.

> Unofficial. Not affiliated with, endorsed by, or supported by Sonos, Inc. "Sonos" and "Playbar" are trademarks of Sonos, Inc.

## Features

- **Finds your speakers automatically** (SSDP), or connect by IP. Remembers the last speaker for instant startup.
- **Playback:** play/pause, previous, next, now-playing title/artist/album art, switch to **TV input**.
- **Volume and mute**, kept in sync with the Sonos app.
- **Equalizer:** bass, treble, loudness, night sound, speech enhancement, lip-sync delay, and — when your setup has them — sub level, surround levels, sub/surround on/off. Controls your speaker doesn't support are hidden.
- **Stream PC audio** to the speaker (everything Windows is playing), uncompressed 16-bit / 48 kHz.
- Windows 11 look (Fluent theme, follows light/dark mode). Single self-contained `.exe`, no install.

## PC audio latency

Sonos normally buffers network streams for 1–2 seconds. This app gets the speaker's buffer down to **~60 ms** (≈ 90–100 ms end to end) without stutter:

- **Live WASAPI loopback** capture in 10 ms packets; Windows converts any output format to 48 kHz/16-bit stereo.
- **Strict real-time pacing** with a 20 ms smoothing buffer, padding silence only when Windows is actually silent (Sonos stalls if raw PCM underruns).
- **Measures the speaker's buffer** by catching the instant Sonos's 1-second position counter ticks over (buffer = audio delivered − audio played), then trims it once at start.
- **Steers clock drift inaudibly** — a few hundred ppm faster/slower sending and single-sample drop/repeat — instead of skipping audio.
- **Learns the speaker's floor:** if the speaker ever runs dry, the target rises by 10 ms. The *PC audio delay* slider lets you set it (30–2000 ms).
- Answers Sonos's end-of-file range probe with `416` immediately for a faster start.

The status line shows the live speaker buffer, plus `speaker hiccups` / `PC glitches` counters if anything ever drops out.

For the lowest possible delay (~40 ms), a **TOSLINK cable from the PC into the soundbar's optical input** beats any network method — use the app's **TV** button with it. See [docs/latency-research.md](docs/latency-research.md) for the full research, ranked options and sources.

## Download

Grab `Sonos Control.exe` from the [latest release](../../releases/latest) and run it. It's self-contained (includes .NET), so it's large (~140 MB) but needs nothing installed.

The first time you stream PC audio, **Windows Firewall will ask to allow Sonos Control — click *Allow* on Private networks.** The speaker has to connect back to your PC to fetch the audio; only the selected speaker's IP is served.

## Requirements

- Windows 10/11, 64-bit
- A Sonos speaker on the same local network (S1 or S2). PC audio streaming and EQ were tested on an original Playbar (S2).

## Build from source

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run -c Release
```

Single-file release build:

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -o publish
```

`IncludeAllContentForSelfExtract` is required: WPF's `DirectWriteForwarder.dll` can't load from inside a single-file bundle.

Self-test (parsing and stream header checks):

```powershell
.\bin\Release\net11.0-windows\SonosCtl.exe --selftest; $LASTEXITCODE
```

## How it works

| File | What it does |
|---|---|
| `Sonos.cs` | Discovery and the Sonos local UPnP/SOAP API on port 1400 (AVTransport, RenderingControl incl. `GetEQ`/`SetEQ`). |
| `AudioStreamer.cs` | Loopback capture, ring buffer, real-time pacer, and the tiny HTTP server the speaker pulls the WAV stream from. |
| `MainWindow.xaml(.cs)` | UI, polling, and the latency tuner. |

## Known limits

- Grouped rooms: transport commands may need to go to the group coordinator.
- Now-playing and volume are polled every 1.5 s rather than subscribing to UPnP events.
- The PC audio delay setting resets to 60 ms on restart.
- Discovery uses the default network interface; on multi-adapter PCs type the speaker's IP instead.

## License

[MIT](LICENSE)
