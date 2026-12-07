# Android sample

A four-track player for Android: drums, bass, vocals and the rest of the band, all started together. The vocal has a compressor, a delay and a reverb on it, and the master has an equalizer, a compressor and a leveler. The master equalizer and compressor come on 30 seconds into the song so you can hear the difference.

The code is in [SimpleMainActivity.cs](SimpleMainActivity.cs). The WAV files come from the desktop sample.

## Building

You need the .NET 10 SDK with the Android workload (`dotnet workload install android`) and a phone or an emulator with Android 8.0 (API 26) or newer.

```bash
dotnet build OwnAudio/Examples/Ownaudio.Example.Android/Ownaudio.Example.Android.csproj -c Debug -p:BuildMobile=true

adb install -r OwnAudio/Examples/Ownaudio.Example.Android/bin/Debug/net10.0-android/com.ownaudio.androidtest-Signed.apk
adb shell monkey -p com.ownaudio.androidtest 1
```

Don't leave out `-p:BuildMobile=true`. The engine projects only build for Android when it is set. Without it the app is linked to their desktop version: it installs and starts, but Initialize fails with

```
internal panic in native audio engine: android context was not initialized
```

`XA0010: No available device` means that no phone or emulator is connected. `adb devices` lists what it can see.

## Using the app

Tap **Initialize AAudio**, then **Play**. Position and peak levels are shown while it plays. If you switch to another app it pauses, and it carries on when you come back.

When something goes wrong, look at the log:

```bash
adb logcat -s OwnaudioAndroidTest
```

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
