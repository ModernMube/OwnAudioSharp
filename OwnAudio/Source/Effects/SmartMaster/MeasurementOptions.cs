using System;
using System.Threading;
using System.Threading.Tasks;

namespace OwnaudioNET.Effects.SmartMaster
{
    /// <summary>
    /// What the room gets tuned to.
    /// </summary>
    public enum MeasurementTarget
    {
        /// <summary>
        /// Warm at the bottom, rolled off on top. What most people like to listen to.
        /// </summary>
        RecommendedCurve = 0,

        /// <summary>
        /// Flat at the mic. Reads bright on most systems.
        /// </summary>
        Flat = 1
    }

    /// <summary>
    /// How StartMeasurementAsync goes about it. The defaults measure from one spot.
    /// </summary>
    public sealed class MeasurementOptions
    {
        public const int MaxPositions = 4;

        /// <summary>
        /// Mic positions to average, 1 to 4. One spot is full of its own reflections, from three
        /// or four what the system does stands out. Start centred between the speakers.
        /// </summary>
        public int Positions { get; set; } = 1;

        /// <summary>
        /// Awaited before the 2nd, 3rd and 4th position with its number. Ask the user to move the
        /// mic here and return when it stands. Needed as soon as Positions is over 1.
        /// </summary>
        public Func<int, CancellationToken, Task>? MoveMicrophone { get; set; }

        public MeasurementTarget Target { get; set; } = MeasurementTarget.RecommendedCurve;

        /// <summary>
        /// The mic's own error in dB at the 30 EQ band centres, off its calibration sheet.
        /// Null takes the mic for flat.
        /// </summary>
        public float[]? MicResponse { get; set; }

        /// <summary>
        /// Puts the correction on top of the settings in use, only the parametric EQ and the left
        /// and right gains change. Off, the result starts from a clean configuration.
        /// </summary>
        public bool KeepCurrentSettings { get; set; }

        internal void _validate()
        {
            if (Positions < 1 || Positions > MaxPositions)
                throw new ArgumentOutOfRangeException(nameof(Positions), $"The room can be measured from 1 to {MaxPositions} positions.");

            if (Positions > 1 && MoveMicrophone == null)
                throw new ArgumentException("More than one position needs a MoveMicrophone callback, or the mic never moves.", nameof(MoveMicrophone));

            if (MicResponse != null && MicResponse.Length != SmartMasterConfig.EqBands)
                throw new ArgumentException($"MicResponse needs a value for each of the {SmartMasterConfig.EqBands} EQ bands.", nameof(MicResponse));
        }
    }
}
