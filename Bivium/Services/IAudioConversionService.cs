using Bivium.Models;

namespace Bivium.Services
{
    /// <summary>
    /// Interface for the conversion of the audio tracks that not every browser can play
    /// </summary>
    public interface IAudioConversionService
    {
        /// <summary>
        /// Finds the audio track of a video that the server must convert
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Track, or null when the video element plays the audio, there is none or the file cannot be read</returns>
        Task<ConvertedAudioTrack> GetTrackAsync(string path, CancellationToken cancellationToken);

        /// <summary>
        /// Finds the position from which a stream really starts, the first frame that can be decoded alone before the requested one
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="track">Audio track of the video</param>
        /// <param name="start">Requested position in seconds</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Position in seconds</returns>
        Task<double> GetStreamStartAsync(string path, ConvertedAudioTrack track, double start, CancellationToken cancellationToken);

        /// <summary>
        /// Streams a video with its own images, untouched, and the audio converted to AAC while it flows
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="trackIndex">Position of the audio stream in the file</param>
        /// <param name="start">Requested position in seconds</param>
        /// <param name="output">Destination of the Matroska content</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>True when the video has been converted up to its end</returns>
        Task<bool> StreamAsync(string path, int trackIndex, double start, Stream output, CancellationToken cancellationToken);
    }
}
