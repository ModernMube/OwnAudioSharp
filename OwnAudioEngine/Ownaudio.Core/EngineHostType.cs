using System;

namespace Ownaudio.Core
{
    /// <summary>
    /// Host API (driver) pick. One that isn't there on this platform makes Initialize fail.
    /// </summary>
    public enum EngineHostType
    {
        /// <summary>
        /// Let the platform decide.
        /// </summary>
        None = 0,

        /// <summary>
        /// Windows + ASIO drivers. Lowest latency you'll get on pro interfaces.
        /// </summary>
        ASIO,

        /// <summary>
        /// macOS default. Low latency, behaves well.
        /// </summary>
        COREAUDIO,

        /// <summary>
        /// Linux, straight at the hardware.
        /// </summary>
        ALSA,

        /// <summary>
        /// Windows kernel streaming. No backend, falls to the platform default.
        /// </summary>
        [Obsolete("The Rust engine has no WDM-KS backend and opens the platform default instead.")]
        WDMKS,

        /// <summary>
        /// The pro audio server on Linux and macOS. No backend, falls to the platform default.
        /// </summary>
        [Obsolete("The Rust engine has no JACK backend and opens the platform default instead.")]
        JACK,

        /// <summary>
        /// Windows Vista and up. The sane default for modern Windows apps.
        /// </summary>
        WASAPI,

        /// <summary>
        /// Android 8.0+, the fast path.
        /// </summary>
        AAUDIO,

        /// <summary>
        /// Older Android. No backend, falls to the platform default.
        /// </summary>
        [Obsolete("The Rust engine has no OpenSL backend and opens the platform default instead.")]
        OPENSL,

        /// <summary>
        /// Browsers, via Web Audio. No backend, falls to the platform default.
        /// </summary>
        [Obsolete("The Rust engine has no Web Audio backend and opens the platform default instead.")]
        WEBAUDIO
    }
}
