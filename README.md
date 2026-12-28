# MIDI Grabber v0.1.0

**Free Windows desktop app that turns audio recordings into multi-track General MIDI with built-in SoundFont preview and per-track export.**

MIDI Grabber runs locally on Windows 10/11 (64-bit) using **Dettato 2.0.1**—no cloud account, no subscription, and no separate Python or .NET installation required.

## Demo Video

[![Watch MIDI Grabber Demo on YouTube](https://i.ytimg.com/vi/m2ILvje-bLo/maxresdefault.jpg)](https://www.youtube.com/watch?v=m2ILvje-bLo)

[Watch the MIDI Grabber demo on YouTube](https://www.youtube.com/watch?v=m2ILvje-bLo)

## Download

- **Windows Installer (64-bit, ~332 MB):** [MIDI-Grabber-0.1.0-Setup.exe](https://github.com/Jonjonz71/MIDI-Grabber/releases/download/v0.1.0/MIDI-Grabber-0.1.0-Setup.exe)
- **Checksums:** See `SHA256SUMS.txt` on the [v0.1.0 Release page](https://github.com/Jonjonz71/MIDI-Grabber/releases/tag/v0.1.0)

## Features

- **Vintage studio console mixer:** Clean graphite mixer layout with seekable waveform, color-coded MIDI note previews, and 16-segment LED level meters.
- **Drop-in audio transcription:** Supports WAV, MP3, FLAC, OGG, and M4A recordings, separated locally into multi-track General MIDI using Dettato 2.0.1.
- **Synced Original / MIDI A/B playback:** Switch seamlessly between the original audio and the synthesized MIDI band on one shared clock using the bundled **GeneralUser GS v2.0.3** SoundFont—or click **Browse** to load any custom `.sf2` SoundFont.
- **Per-track controls:** Plain-English instrument preset dropdowns, independent Mute, Solo, and volume controls, audio output device selector (WASAPI shared mode), and expandable Channel 10 drum lanes (Kick, Snare, Hats, Other).
- **Flexible MIDI export:** Independent export checkboxes separate from Mute/Solo, single-track or batch Type 1 MIDI export (combined or separate files with shared timing), and an opt-in option to write your preview instrument changes into exported MIDI.
- **Optional NVIDIA GPU acceleration:** Works out of the box on any Windows CPU, with a built-in **Enable GPU** button in the top bar for NVIDIA RTX/GTX GPUs.

## Install Instructions

1. Download **`MIDI-Grabber-0.1.0-Setup.exe`** from the [v0.1.0 Release](https://github.com/Jonjonz71/MIDI-Grabber/releases/tag/v0.1.0).
2. Run the installer. Because this is free unsigned indie software, Windows SmartScreen may show *"Windows protected your PC"*—click **More info** → **Run anyway**.
3. Launch **MIDI Grabber** from your Start Menu or Desktop shortcut. Everything required (the WinUI 3 app, private Python 3.12 + Dettato 2.0.1 CPU runtime, and GeneralUser GS v2.0.3 SoundFont) is bundled offline.
4. *(Optional — NVIDIA GPU users)* Click **Enable GPU** in the top settings bar to download the CUDA PyTorch add-on (~2.8 GB into `%LOCALAPPDATA%\MidiGrabber\gpu-runtime`) for much faster transcription. The built-in CPU engine remains available as a fallback.
5. Drop in an audio file to transcribe, audition tracks, or export individual parts or the full multi-track MIDI file into your DAW.

## Project Structure

- `MidiGrabber/` — WinUI 3 (.NET 8) desktop console UI, custom mixer controls, and instrument artwork
- `MidiGrabber.Core/` — MIDI reader/writer, timing converter, synchronized WASAPI + MeltySynth audio engine, Dettato worker client, and NVIDIA GPU add-on manager
- `MidiGrabber.Tests/` — Automated unit and engine tests
- `worker/dettato_worker.py` — Local Python transcription worker wrapping Dettato 2.0.1
- `Installer/MidiGrabber.iss` — Inno Setup 6 installer script

## Third-Party Credits & Licenses

MIDI Grabber is provided as freeware for personal and studio use. Third-party license texts are included in [`ThirdPartyLicenses/`](./ThirdPartyLicenses/):

- **Dettato 2.0.1** (code and model weights) — Apache License 2.0 (KobiMusic)
- **GeneralUser GS v2.0.3** SoundFont (bundled in the release installer) — GeneralUser GS License v2.0 (S. Christian Collins)
- **PyTorch** — BSD 3-Clause License (Meta Platforms, Inc. and contributors)
- **Python 3.12** Embeddable Runtime — Python Software Foundation License 2.0
- **MeltySynth 2.4.1** — MIT License (Nobuaki Tanaka)
- **NAudio 2.2.1** — MIT License (Mark Heath)
- **.NET 8 Runtime & Windows App SDK** — MIT License (Microsoft Corporation)
