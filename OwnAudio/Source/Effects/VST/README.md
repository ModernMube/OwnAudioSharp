# VST3 and AudioUnit hosting

Loads a VST3 or AudioUnit effect, opens its editor, reads and writes its parameters, and puts it into an effect chain as an [`IEffectProcessor`](../../Interfaces/IEffectProcessor.cs). Instruments load too, but nothing sends them MIDI, so in practice this is for effects.

The native host comes from the `OwnAudioVst` package (2.2.1), built on the VST3 SDK and Apple's `AUAudioUnit`. The code in this folder wraps it. Namespace: `OwnaudioNET.Effects.VST`.

| Platform | Formats | Editor window |
| --- | --- | --- |
| Windows, Linux | VST3 | yes |
| macOS | VST3, AudioUnit v2 and v3 | yes |
| iOS / iPadOS 15+ (Mobile package) | Apple's AudioUnits and third-party AUv3 extensions | no, `OpenEditor` throws `InvalidOperationException` |
| Android | none | – |

On iOS the package embeds `ownvst3.xcframework` into your app during the build. Linux needs glibc 2.35 or newer (Ubuntu 22.04, Debian 12) for plugins, Windows needs no Visual C++ Redistributable for them.

## Loading a plugin

The order of these calls matters. `GetProcessor()` throws until `InitializeAudioAsync` has finished.

```csharp
var host = await VST3PluginHost.CreateAsync(pluginPath);
await host.InitializeAudioAsync(sampleRate: 48000, maxBlockSize: 512);

var proc = host.GetProcessor();
mixer.AddMasterEffect(proc);

// ... play, automate, open the editor ...

mixer.Stop();
proc.Dispose();
await host.DisposeAsync();
```

The host owns the plugin and the processor only borrows it. Dispose the processor first, then the host.

To unload a plugin while the mixer keeps running, remove the effect and wait for the audio thread to let go of it:

```csharp
mixer.RemoveMasterEffect(proc);
await mixer.WhenEffectReleasedAsync(proc);

proc.Dispose();
await host.DisposeAsync();
```

The audio thread calls the plugin directly, so freeing it without that wait can crash the process.

On macOS, prefer `DisposeAsync` to `Dispose`. Both pause after closing the editor to let the run loop finish with it (200 ms and 150 ms), but `Dispose` blocks the calling thread while it waits.

## Threads

| Thread | What runs there |
| --- | --- |
| Plugin thread | Loading, audio init, parameter reads, state, editor size. The `…Async` methods end up here. |
| Audio thread | The Rust engine, calling `VST3Plugin_ProcessAudio`. No managed code. |
| UI thread | Opening and closing the editor. VST3 and Cocoa both require it. |

`SetParameter`, `SetTempo`, `SetTransportPlaying` and `ResetPosition` are lock-free and return at once; the change arrives with the next block. No parameter change is lost, however many you make between two blocks; the last value wins. When you restore a project, use `SetParametersAsync` on the host or `ApplyParametersAsync` on the processor. They set the values on the plugin thread and complete when it's done.

## Bypass, mix and latency

`Enabled` and `Mix` are handled in the engine, not by the plugin. The dry signal is delayed by the plugin's own latency, so switching the bypass doesn't shift the audio and a partial mix doesn't comb. A bypassed plugin is still fed every block and picks up without a gap.

`LatencySamples` is what the plugin reports. Some plugins change it while they run, with an oversampling menu or a look-ahead switch for example. The mixer notices by itself and moves the dry signal and the other tracks along; the switch itself leaves a short gap. `AudioMixer.ApplyPluginDelayCompensation` is obsolete and does nothing.

A mono plugin on a stereo track gets the average of both sides, and its output goes to both.

`Process()` is there for running a plugin outside a mixer. It goes through the same native code, on the calling thread. A block larger than the plugin was prepared for passes through dry while the plugin is prepared again in the background.

`Reset()` stops the plugin's transport and rewinds it without reinitialising the plugin. Stopping the mixer or the source calls it for you.

## Parameters and state

| | |
| --- | --- |
| List parameters | `GetParametersAsync()` |
| Read or set one | `GetParameterAsync(id)`, `SetParameter(id, value)` |
| Set many | `SetParametersAsync(dictionary)` |
| Save and restore everything | `GetStateAsync()`, `SetStateAsync(bytes)` |
| Editor | `HasEditor`, `OpenEditor`, `OpenEditorAsync`, `CloseEditor`, `IsEditorOpen`, `GetEditorSizeAsync` |

`IsEditorOpen` also turns false when the user closes the window with its own button.

For saving a project, use the state blob. It holds everything the plugin knows, which is usually more than its parameter list.

## Plugin events

`PluginEvent` on the host tells what happens on the plugin's side, for recording automation from the plugin's own window or marking a project unsaved:

```csharp
host.PluginEvent += (_, e) =>
{
    switch (e.Type)
    {
        case VST3PluginEventType.ParameterEdited:   automation.Write(e.ParameterId, e.Value); break;
        case VST3PluginEventType.StateDirty:        project.MarkUnsaved(); break;
        case VST3PluginEventType.ParametersChanged: ReloadParameterList(); break;
    }
};
```

| Type | Meaning |
| --- | --- |
| `GestureBegin`, `GestureEnd` | The user grabbed or released a control in the plugin's window. |
| `ParameterEdited` | The user moved it, `Value` is the new value. Changes you make with `SetParameter` are not reported. |
| `LatencyChanged` | `Value` is the new latency in samples. The mixer follows without your help. |
| `BusesChanged` | The channel layout may be different. |
| `ParametersChanged` | Names, count or values changed, read the list again. |
| `StateDirty` | Something worth saving changed that isn't a parameter. |
| `EditorClosed` | The user closed the editor window. |

`ParameterId` is what `SetParameter` takes, and -1 for everything but gestures and edits. The handler runs on a background thread, about 30 times a second at most. If you unsubscribe and come back later, what happened in between arrives then. On macOS the events need a running main loop; every app with a UI has one, a console program doesn't.

## Finding plugins

`AudioPluginBrowser` covers both formats. AudioUnits are registered with the system and have no folder to search, so on macOS and iOS this is the only way to list them.

```csharp
if (!AudioPluginBrowser.IsSupported) return;

var plugins = await AudioPluginBrowser.ScanAsync(AudioPluginFormat.All);
var host    = await VST3PluginHost.CreateAsync(plugins[0]);

string cache = AudioPluginBrowser.GetCacheXml();   // RestoreCache(cache) skips the next scan
```

The default scan is quick and leaves the channel counts at -1. `ResolveAsync(info)` loads one plugin to fill them in; `deepScan: true` loads all of them, which can take minutes. `host.Identifier` is enough to load the same plugin again later.

If you only want VST3 files, `VST3PluginHost` has simpler helpers:

| Method | Loads the plugins? | Returns |
| --- | --- | --- |
| `FindPlugins` | no | paths |
| `ScanPluginsQuick` | no | paths and names |
| `ScanPlugins` | yes, slow | vendor, version, type, parameter count as well |

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
