namespace Bivium.Models
{
    /// <summary>
    /// Audio track of a video that the server converts; times are in seconds
    /// </summary>
    /// <param name="Index">Position of the stream in the file</param>
    /// <param name="Origin">First timestamp of the file</param>
    /// <param name="Duration">Duration of the file</param>
    public sealed record ConvertedAudioTrack(int Index, double Origin, double Duration);
}
