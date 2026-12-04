using OwnaudioNET;
using OwnaudioNET.Core;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;

namespace OwnaudioStream
{
    /// <summary>
    /// Plays audio straight from streams - here embedded resources, nothing read from disk.
    /// One-shots fire and forget, the music is a looping FileSource built from a stream.
    /// </summary>
    internal class Program
    {
        static async Task Main(string[] args)
        {
            Console.WriteLine("=== OwnAudio Stream Example ===");

            OwnaudioNet.Initialize();
            OwnaudioNet.Start();

            var _mixer = new AudioMixer(OwnaudioNet.Engine!.UnderlyingEngine);
            _mixer.Start();

            float[] _click = _mixer.LoadSamples(_asset("sound_1.mp3"));

            var _music = new FileSource(_asset("sound_3.mp3"),
                targetSampleRate: _mixer.Config.SampleRate,
                targetChannels: _mixer.Config.Channels) { Loop = true, Volume = 0.5f };
            _mixer.AddSource(_music);
            _music.Play();

            Console.WriteLine($"Music from a stream: {_music.Duration:F1} s, {_click.Length / _mixer.Config.Channels} frames of click in memory");
            Console.WriteLine();
            Console.WriteLine("  1 - one-shot from a pre-decoded float[] (fire it fast, copies overlap)");
            Console.WriteLine("  2 - one-shot straight from a stream");
            Console.WriteLine("  3 - longer one-shot, cleans up after itself when it ends");
            Console.WriteLine("  M - music play / pause");
            Console.WriteLine("  Q - quit");
            Console.WriteLine();

            bool _running = true;
            while (_running)
            {
                if (Console.KeyAvailable)
                {
                    switch (char.ToUpperInvariant(Console.ReadKey(true).KeyChar))
                    {
                        case '1': _mixer.PlayOneShot(_click, volume: 0.8f); break;
                        case '2': _mixer.PlayOneShot(_asset("sound_2.mp3")); break;
                        case '3':
                            _mixer.PlayOneShot(_asset("sound_4.mp3"), volume: 0.7f);
                            break;
                        case 'M':
                            if (_music.State == AudioState.Playing) _music.Pause();
                            else _music.Play();
                            break;
                        case 'Q': _running = false; break;
                    }
                }

                Console.Write($"\rMusic: {_music.State,-10} {_music.Position,6:F1} s   one-shots: {_mixer.ActiveOneShots}   ");
                await Task.Delay(50);
            }

            Console.WriteLine();
            _mixer.Dispose();
            _music.Dispose();
            OwnaudioNet.Shutdown();
        }

        /// <summary>
        /// Opens one of the embedded mp3s. Any Stream works the same way: AssetLoader, Assets.Open, a download.
        /// </summary>
        static Stream _asset(string name) =>
            typeof(Program).Assembly.GetManifestResourceStream($"media/{name}")!;
    }
}
