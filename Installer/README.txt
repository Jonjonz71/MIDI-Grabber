MIDI Grabber v0.1.0 - Quick Start
=================================

What it does:
  MIDI Grabber turns audio recordings (WAV, MP3, FLAC, OGG, M4A) into
  multi-track General MIDI using a bundled local Dettato 2.0.1 engine - no
  cloud account or separate Python install required.

Quick Start:
  1. Launch MIDI Grabber from your Start Menu or Desktop shortcut.
  2. Click "Browse audio" (or drag-and-drop an audio file onto the window).
  3. Wait for local transcription to finish.
  4. Switch between "Original" and "MIDI" playback to audition tracks,
     change preview instruments, or Mute / Solo individual tracks.
  5. Check the tracks you want and click "Export selected" (or per-track Export MIDI).

Notes:
  - Bundled SoundFont: GeneralUser GS v2.0.3 (GeneralUser-GS.sf2) is loaded
    automatically for MIDI preview. You can click "Load .sf2" anytime to pick
    any custom .sf2 SoundFont on your PC. MIDI export always works even
    without a SoundFont loaded.
  - Optional NVIDIA GPU Acceleration: This standalone installer bundles a
    self-contained CPU PyTorch runtime so it runs on any 64-bit Windows 10/11
    PC out of the box. If you have an NVIDIA GPU, click "Enable GPU" in the
    top studio bar to download the optional PyTorch CUDA (cu128, ~2.8 GB)
    add-on into %LOCALAPPDATA%\MidiGrabber\gpu-runtime. The built-in CPU
    engine stays intact as an automatic fallback if GPU memory runs out.
  - Windows SmartScreen: Because this is an unsigned freeware installer,
    Windows Defender SmartScreen may show "Windows protected your PC" on
    first run. Click "More info" -> "Run anyway" if you trust the download
    source.
