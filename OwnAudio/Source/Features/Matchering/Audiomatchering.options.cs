using System;

namespace OwnaudioNET.Features.Matchering;

/// <summary>
/// How far a rendered match goes. By default it takes the character of the reference and leaves
/// some of the song's own.
/// </summary>
public sealed record MatchOptions
{
    /// <summary>
    /// Share of the EQ curve that gets applied, 0 to 1. Left at null it is 0.65 against a
    /// reference, and all of it for a preset.
    /// </summary>
    public float? EqAmount { get; init; }

    /// <summary>
    /// Nothing under this gets matched, Hz.
    /// </summary>
    public float LowLimitHz { get; init; } = 20f;

    /// <summary>
    /// Nothing over this either.
    /// </summary>
    public float HighLimitHz { get; init; } = 20000f;

    /// <summary>
    /// Follows only the broad contour of the reference, about an octave wide. Turn it off to go
    /// after every band, that picks up its key and arrangement too. Presets are always smooth.
    /// </summary>
    public bool Smooth { get; init; } = true;

    /// <summary>
    /// Tilt on top of the match, dB at 10 kHz (the opposite at 100 Hz). Positive is brighter, -6 to 6.
    /// </summary>
    public float Balance { get; init; }

    /// <summary>
    /// Share of the compression, 0 to 1. At 0 only the limiter is left.
    /// </summary>
    public float DynamicsAmount { get; init; } = 1f;

    /// <summary>
    /// Share of the stereo width match, 0 to 1. A preset has no width of its own, it leaves yours alone.
    /// </summary>
    public float WidthAmount { get; init; } = 1f;

    internal static readonly MatchOptions Default = new MatchOptions();

    internal MatchOptions Checked() => this with
    {
        EqAmount = EqAmount is float eq ? Math.Clamp(eq, 0f, 1f) : null,
        DynamicsAmount = Math.Clamp(DynamicsAmount, 0f, 1f),
        WidthAmount = Math.Clamp(WidthAmount, 0f, 1f),
        Balance = Math.Clamp(Balance, -6f, 6f)
    };
}
