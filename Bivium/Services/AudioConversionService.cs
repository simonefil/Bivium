using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bivium.Models;

namespace Bivium.Services
{
    /// <summary>
    /// Converts the audio of videos with ffmpeg while they are watched
    /// </summary>
    public class AudioConversionService : IAudioConversionService
    {
        #region Constants

        /// <summary>
        /// Properties of the file that choose the track and measure the timeline
        /// </summary>
        private const string PROBE_ENTRIES = "format=start_time,duration:stream=index,codec_type,codec_name:stream_disposition=default";

        #endregion

        #region Class Variables

        /// <summary>
        /// Runner of ffmpeg and ffprobe
        /// </summary>
        private readonly FfmpegRunner _ffmpegRunner;

        #endregion

        #region Constructor

        /// <summary>
        /// Creates a new AudioConversionService
        /// </summary>
        /// <param name="ffmpegRunner">Runner of ffmpeg and ffprobe</param>
        public AudioConversionService(FfmpegRunner ffmpegRunner)
        {
            this._ffmpegRunner = ffmpegRunner;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Finds the audio track of a video that the server must convert
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Track, or null when the video element plays the audio, there is none or the file cannot be read</returns>
        public async Task<ConvertedAudioTrack> GetTrackAsync(string path, CancellationToken cancellationToken)
        {
            byte[] properties = await this._ffmpegRunner.ProbeAsync(path, PROBE_ENTRIES, cancellationToken);
            return properties == null ? null : ReadTrack(properties);
        }

        /// <summary>
        /// Finds the position from which a stream really starts, the first frame that can be decoded alone before the requested one
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="track">Audio track of the video</param>
        /// <param name="start">Requested position in seconds</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Position in seconds</returns>
        public async Task<double> GetStreamStartAsync(string path, ConvertedAudioTrack track, double start, CancellationToken cancellationToken)
        {
            // The same seek of the stream, stopped at the first packet: "0, dts, pts, ..." after a line with the time base, "#tb 0: 1/1000"
            string[] outputOptions = new[] { "-map", "0:V:0", "-c", "copy", "-frames:v", "1", "-f", "framecrc" };
            byte[] packet = await this._ffmpegRunner.ConvertAsync(path, GetSeekOptions(start).Append("-copyts"), outputOptions, cancellationToken);
            Match match = Regex.Match(packet == null ? "" : Encoding.UTF8.GetString(packet), @"^#tb 0: (\d+)/(\d+)$.*?^0,\s*-?\d+,\s*(-?\d+),", RegexOptions.Multiline | RegexOptions.Singleline);
            return match.Success ? Math.Max(0, double.Parse(match.Groups[3].Value) * int.Parse(match.Groups[1].Value) / int.Parse(match.Groups[2].Value) - track.Origin) : start;
        }

        /// <summary>
        /// Streams a video with its own images, untouched, and the audio converted to AAC while it flows
        /// </summary>
        /// <param name="path">Full path to an existing video</param>
        /// <param name="trackIndex">Position of the audio stream in the file</param>
        /// <param name="start">Requested position in seconds</param>
        /// <param name="output">Destination of the Matroska content</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>True when the video has been converted up to its end</returns>
        public Task<bool> StreamAsync(string path, int trackIndex, double start, Stream output, CancellationToken cancellationToken)
        {
            // Holes in the audio become silence: the encoder would close them, moving forward everything that follows
            string[] outputOptions = new[] { "-map", "0:V:0", "-map", "0:" + trackIndex, "-map_metadata", "-1", "-map_chapters", "-1", "-c:v", "copy",
                "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-af", "aresample=async=1", "-f", "matroska" };
            return this._ffmpegRunner.StreamAsync(path, GetSeekOptions(start), outputOptions, output, cancellationToken);
        }

        /// <summary>
        /// Chooses the track that players take by default and reads the timeline of the file
        /// </summary>
        /// <param name="properties">JSON document of ffprobe</param>
        /// <returns>Track to convert, or null when the video element plays it or there is none</returns>
        internal static ConvertedAudioTrack ReadTrack(byte[] properties)
        {
            using JsonDocument document = JsonDocument.Parse(properties);
            JsonElement[] streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            JsonElement[] tracks = streams.Where(stream => GetText(stream, "codec_type") == "audio").ToArray();
            if (tracks.Length == 0)
                return null;
            JsonElement track = tracks.FirstOrDefault(stream => IsDefault(stream), tracks[0]);
            if (!ViewerMediaTypes.NeedsAudioConversion(GetText(track, "codec_name")))
                return null;

            JsonElement format = document.RootElement.GetProperty("format");
            return new ConvertedAudioTrack(track.GetProperty("index").GetInt32(), GetSeconds(format, "start_time") ?? 0, GetSeconds(format, "duration") ?? 0);
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Builds the input options that move to a position. Images are copied and can only start from a frame that decodes alone:
        /// the audio starts there too, instead of at the exact position
        /// </summary>
        /// <param name="start">Position in seconds</param>
        /// <returns>ffmpeg options</returns>
        private static string[] GetSeekOptions(double start)
        {
            return new[] { "-noaccurate_seek", "-ss", start.ToString("0.######", CultureInfo.InvariantCulture) };
        }

        /// <summary>
        /// Reads a text property
        /// </summary>
        /// <param name="element">Object, or an undefined element</param>
        /// <param name="name">Property name</param>
        /// <returns>Text, or an empty string</returns>
        private static string GetText(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) ? value.GetString() : "";
        }

        /// <summary>
        /// Reads a time, which ffprobe writes as text
        /// </summary>
        /// <param name="element">Object, or an undefined element</param>
        /// <param name="name">Property name</param>
        /// <returns>Seconds, or null when unknown</returns>
        private static double? GetSeconds(JsonElement element, string name)
        {
            return double.TryParse(GetText(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ? seconds : null;
        }

        /// <summary>
        /// Checks whether players take a track by default
        /// </summary>
        /// <param name="stream">Stream</param>
        /// <returns>True when marked</returns>
        private static bool IsDefault(JsonElement stream)
        {
            return stream.TryGetProperty("disposition", out JsonElement disposition) && disposition.TryGetProperty("default", out JsonElement flag) && flag.GetInt32() == 1;
        }

        #endregion
    }
}
