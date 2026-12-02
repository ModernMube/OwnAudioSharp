namespace Ownaudio.Decoders;

/// <summary>
/// A decoder that reads a real file on disk, e.g. a stream spilled to temp.
/// The native engine opens files by path, so it needs to know which one.
/// </summary>
public interface IFileBackedDecoder : IAudioDecoder
{
    /// <summary>
    /// The file behind the decoder, alive as long as the decoder is.
    /// </summary>
    string FilePath { get; }
}
