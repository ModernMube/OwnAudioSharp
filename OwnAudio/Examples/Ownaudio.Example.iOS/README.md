# iOS sample

The [Android sample](../Ownaudio.Example.Android/README.md) on iOS: four tracks, three effects on the vocal and three on the master. The UI is made in code, so everything is in [MainViewController.cs](MainViewController.cs).

## Building

You need a Mac with Xcode, the .NET 10 SDK and the iOS workload (`dotnet workload install ios`). The sample runs on iOS 15 and newer.

```bash
# simulator on an Apple Silicon Mac
dotnet build OwnAudio/Examples/Ownaudio.Example.iOS/Ownaudio.Example.iOS.csproj \
    -c Debug -p:BuildMobile=true -p:RuntimeIdentifier=iossimulator-arm64

# device
dotnet build OwnAudio/Examples/Ownaudio.Example.iOS/Ownaudio.Example.iOS.csproj \
    -c Release -p:BuildMobile=true -p:RuntimeIdentifier=ios-arm64
```

Both properties are needed. Without `BuildMobile` the app gets the desktop build of the engine projects, and without `RuntimeIdentifier` the build doesn't know which native library to link.

If the build stops with `E0191`, your Xcode is newer than the one the iOS workload expects. Install the matching Xcode or add `-p:ValidateXcodeVersion=false`.

To run it in the simulator:

```bash
cd OwnAudio/Examples/Ownaudio.Example.iOS
xcrun simctl boot "iPhone 17 Pro"
xcrun simctl install booted bin/Debug/net10.0-ios/iossimulator-arm64/Ownaudio.Example.iOS.app
xcrun simctl launch --console-pty booted com.ownaudio.iostest
```

## The audio session

An iOS app has to set up its audio session, and the library doesn't do that for you. If you skip it, playback runs but you may hear nothing. The sample does it in `_configureAudioSession`:

```csharp
AVAudioSession session = AVAudioSession.SharedInstance();
session.SetCategory(AVAudioSessionCategory.Playback);
session.SetPreferredSampleRate(48000, out _);
session.SetPreferredIOBufferDuration(512.0 / 48000.0, out _);
session.SetActive(true, out _);
```

To keep playing in the background, the app also needs the `audio` background mode in `Info.plist`.

## If you work on the interop code

- On iOS the P/Invoke library name is `__Internal`. The engine is linked into the app, and `__Internal` is what makes the AOT compiler refer to its functions directly. If you look them up with `dlsym`, the linker removes them because nothing seems to use them.
- Callbacks from the engine have to be static `[UnmanagedCallersOnly]` methods. A delegate needs code generated at run time, which iOS doesn't allow ("Attempting to JIT compile method").
