using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Logger;
using Ownaudio.Decoders;
using OwnaudioNET.Core;
using OwnaudioNET.Events;
using OwnaudioNET.Exceptions;
using OwnaudioNET.Interfaces;
using OwnaudioNET.Sources;

namespace OwnaudioNET.Mixing;

/// <summary>
/// Fire and forget playback. The mixer owns the one-shot source, takes it off and disposes
/// it once it ran out (or somebody stopped it), so the caller has nothing to clean up.
/// </summary>
public sealed partial class AudioMixer
{
    private readonly ConcurrentDictionary<Guid, IAudioSource> _oneShots = new ConcurrentDictionary<Guid, IAudioSource>();

    /// <summary>
    /// One-shots still sounding.
    /// </summary>
    public int ActiveOneShots => _oneShots.Count;

    /// <summary>
    /// Plays interleaved samples once, at the mixer's rate and channel count. It sounds
    /// whatever the transport does - mixer Stop/Seek leave it alone. Keep the array and fire
    /// it again as often as you like, see LoadSamples.
    /// </summary>
    /// <returns>Id of the source, RemoveSource(id) cuts it short.</returns>
    public Guid PlayOneShot(float[] samples, float volume = 1.0f)
    {
        _throwIfDisposed();

        if (!_isRunning)
            throw new InvalidOperationException("Start the mixer before playing a one-shot, a stopped mixer has no output to play it on.");

        var _source = new SampleSource(samples, _config) { FollowsTransport = false, Volume = volume };

        _oneShots[_source.Id] = _source;
        _source.StateChanged += _onOneShotStateChanged;

        try
        {
            AddSource(_source);
            _source.Play();
        }
        catch
        {
            _oneShots.TryRemove(_source.Id, out _);
            _source.StateChanged -= _onOneShotStateChanged;
            if (_sources.ContainsKey(_source.Id)) RemoveSource(_source.Id);
            _source.Dispose();
            throw;
        }

        return _source.Id;
    }

    /// <summary>
    /// Decodes the whole stream (an app asset, an embedded resource, a download...) and plays it once.
    /// The stream is read to the end and disposed, unless leaveOpen. Meant for short sounds;
    /// for something fired often, LoadSamples it once and play the array.
    /// </summary>
    public Guid PlayOneShot(Stream stream, float volume = 1.0f, bool leaveOpen = false)
        => PlayOneShot(LoadSamples(stream, leaveOpen), volume);

    /// <summary>
    /// Same as the stream one, from a file.
    /// </summary>
    public Guid PlayOneShot(string filePath, float volume = 1.0f) => PlayOneShot(LoadSamples(filePath), volume);

    /// <summary>
    /// Decodes a whole stream into interleaved samples already at the mixer's rate and
    /// channel count, ready for PlayOneShot. Format is sniffed from the content, the stream
    /// is disposed afterwards unless leaveOpen.
    /// </summary>
    public float[] LoadSamples(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);

        try { return _decodeAll(AudioDecoderFactory.Create(stream, AudioFormat.Unknown, _config.SampleRate, _config.Channels)); }
        finally
        {
            if (!leaveOpen) stream.Dispose();
        }
    }

    /// <summary>
    /// File flavour of LoadSamples.
    /// </summary>
    public float[] LoadSamples(string filePath)
        => _decodeAll(AudioDecoderFactory.Create(filePath, _config.SampleRate, _config.Channels));

    /// <summary>
    /// Reads the decoder dry and disposes it. Cold path, allocates freely.
    /// </summary>
    private float[] _decodeAll(IAudioDecoder decoder)
    {
        using (decoder)
        {
            int _channels = _config.Channels;
            var _block = new byte[4096 * _channels * sizeof(float)];
            var _samples = new List<float>((int)(decoder.StreamInfo.Duration.TotalSeconds * _config.SampleRate * _channels));

            while (true)
            {
                AudioDecoderResult _result = decoder.ReadFrames(_block);
                if (!_result.IsSucceeded || _result.FramesRead == 0) break;

                _samples.AddRange(MemoryMarshal.Cast<byte, float>(_block.AsSpan(0, _result.FramesRead * _channels * sizeof(float))));
                if (_result.IsEOF) break;
            }

            if (_samples.Count == 0)
                throw new AudioException("Nothing could be decoded from the audio data.");

            return _samples.ToArray();
        }
    }

    /// <summary>
    /// End or stop of a one-shot. Comes on the mix thread or the native EOS timer, so the
    /// removal is handed to the pool instead of running in here.
    /// </summary>
    private void _onOneShotStateChanged(object? sender, AudioStateChangedEventArgs e)
    {
        if (e.NewState is not (AudioState.EndOfStream or AudioState.Stopped)) return;
        if (sender is not IAudioSource source || !_oneShots.TryRemove(source.Id, out _)) return;

        source.StateChanged -= _onOneShotStateChanged;
        ThreadPool.QueueUserWorkItem(_ => _releaseOneShot(source));
    }

    /// <summary>
    /// Unhooks every pending one-shot so a ClearSources stop doesn't race a pool removal,
    /// the caller disposes them once they're off the mixer.
    /// </summary>
    private IAudioSource[] _takeOneShots()
    {
        if (_oneShots.IsEmpty) return Array.Empty<IAudioSource>();

        var _taken = new List<IAudioSource>();
        foreach (Guid _id in _oneShots.Keys)
        {
            if (!_oneShots.TryRemove(_id, out IAudioSource? _shot)) continue;
            _shot.StateChanged -= _onOneShotStateChanged;
            _taken.Add(_shot);
        }

        return _taken.ToArray();
    }

    private void _releaseOneShot(IAudioSource source)
    {
        try
        {
            if (!_disposed && _sources.ContainsKey(source.Id)) RemoveSource(source.Id);
            source.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"[Mixer] One-shot '{source.Id}' could not be released", ex);
        }
    }
}
