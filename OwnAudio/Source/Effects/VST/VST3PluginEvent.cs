namespace OwnaudioNET.Effects.VST
{
    /// <summary>
    /// What a VST3PluginEvent is about.
    /// </summary>
    public enum VST3PluginEventType
    {
        /// <summary>
        /// The user grabbed a control in the plugin's window, GestureEnd is when they let go.
        /// </summary>
        GestureBegin = 1,

        /// <summary>
        /// They moved it, Value is where it stands now. What you set yourself is not reported.
        /// </summary>
        ParameterEdited = 2,

        GestureEnd = 3,

        /// <summary>
        /// Value is the new latency in samples. The mixer follows on its own, this is just to know.
        /// </summary>
        LatencyChanged = 4,

        /// <summary>
        /// The channel layout may be another one.
        /// </summary>
        BusesChanged = 5,

        /// <summary>
        /// Names, count or values of the params: read the list again.
        /// </summary>
        ParametersChanged = 6,

        /// <summary>
        /// Something worth saving changed that is no param.
        /// </summary>
        StateDirty = 7,

        /// <summary>
        /// The user closed the editor window.
        /// </summary>
        EditorClosed = 8
    }

    /// <summary>
    /// Something the plugin did on its own. ParameterId is the one SetParameter takes, -1 for
    /// everything but gestures and edits.
    /// </summary>
    public readonly record struct VST3PluginEvent(VST3PluginEventType Type, int ParameterId, double Value);
}
