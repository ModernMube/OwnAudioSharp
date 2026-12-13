using System;

namespace Ownaudio.EngineTest
{
    /// <summary>
    /// Helper utilities for audio engine tests.
    /// Provides common functions for generating test audio data and validating results.
    /// </summary>
    public static class TestHelpers
    {
        /// <summary>
        /// Generates a sine wave audio signal.
        /// </summary>
        /// <param name="frequency">Frequency in Hz</param>
        /// <param name="sampleRate">Sample rate in Hz</param>
        /// <param name="channels">Number of channels (interleaved)</param>
        /// <param name="durationSeconds">Duration in seconds</param>
        /// <param name="amplitude">Amplitude (0.0 to 1.0)</param>
        /// <returns>Array of interleaved float samples</returns>
        public static float[] GenerateSineWave(
            float frequency,
            int sampleRate,
            int channels,
            double durationSeconds,
            float amplitude = 0.5f)
        {
            int frameCount = (int)(durationSeconds * sampleRate);
            int sampleCount = frameCount * channels;
            float[] samples = new float[sampleCount];

            for (int frame = 0; frame < frameCount; frame++)
            {
                float value = (float)Math.Sin(2.0 * Math.PI * frequency * frame / sampleRate) * amplitude;

                for (int channel = 0; channel < channels; channel++)
                {
                    samples[frame * channels + channel] = value;
                }
            }

            return samples;
        }
    }
}
