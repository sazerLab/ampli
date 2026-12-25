# Ampli

Volume booster and mixer for Windows. It takes the volume above 100%, up to 500%, and controls each audio output and each app separately.

## What it does

- **Main volume from 0 to 500%**, with a dial and quick buttons.
- **One fader per app**, also from 0 to 500%, with mute and a level meter.
- **One slider per output** (headphones, speakers, monitor...) and a button to choose which one to use.
- **Limiter**: holds peaks back so that boosted audio doesn't break up.
- **Loud mode** (off by default): compresses the sound to make it louder. In return it sounds flatter and slightly distorted.
- It stays next to the clock when you close the window, and gives each app its original volume back when you quit.

## How much louder it really gets

Digital audio has a hard ceiling. Commercial music is already close to it, so it gains very little beyond 200-300%. Quiet videos, calls or games do benefit all the way up to 500%.

Mind your ears and speakers: turn it up gradually.

## Requirements

64-bit Windows 10 version 2004 or later, or Windows 11. Nothing else to install.

The program is not signed, so Windows may show a warning when you open it. If Smart App Control is on, it will block it.

## Building

It uses the C# compiler that ships with Windows:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

This creates `Ampli.exe` in the same folder. If Ampli is running from there, close it first with `.\Ampli.exe --quit`.

## How it works

Ampli records each boosted app with the Windows per-process capture (WASAPI process loopback), turns the original down until it is almost inaudible, and plays the boosted copy on the same output through the limiter. A second process keeps watch and restores the volumes if Ampli ever closes unexpectedly.

Settings are stored in `%APPDATA%\Ampli\settings.txt`.
