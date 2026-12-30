using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Bivium.Services
{
    /// <summary>
    /// Runs ffmpeg and ffprobe on the files of the viewer, with a limit on time and on running processes
    /// </summary>
    public class FfmpegRunner
    {
        #region Constants

        /// <summary>
        /// libavcodec of ffmpeg 8.1, the first release that joins the tiles of a HEIC photo: the previous ones return a single tile.
        /// The library is numbered in the same way by releases, distribution packages and git builds.
        /// </summary>
        private static readonly Version MINIMUM_LIBAVCODEC = new Version(62, 28);

        /// <summary>
        /// Limit of a single run, start of the program included
        /// </summary>
        private static readonly TimeSpan TIME_LIMIT = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Processes running together; the others wait, and leave the queue when the browser moves to another file
        /// </summary>
        private const int MAX_PROCESSES = 2;

        /// <summary>
        /// Part of the errors kept in the log
        /// </summary>
        private const int MAX_LOGGED_ERROR_LENGTH = 500;

        #endregion

        #region Class Variables

        /// <summary>
        /// Logger
        /// </summary>
        private readonly ILogger<FfmpegRunner> _logger;

        /// <summary>
        /// ffmpeg executable, resolved through PATH when it is only a name
        /// </summary>
        private readonly string _ffmpegPath;

        /// <summary>
        /// ffprobe executable, resolved through PATH when it is only a name
        /// </summary>
        private readonly string _ffprobePath;

        /// <summary>
        /// Bounds the running processes
        /// </summary>
        private readonly SemaphoreSlim _processes = new SemaphoreSlim(MAX_PROCESSES, MAX_PROCESSES);

        /// <summary>
        /// Whether the version has been accepted; a rejected one is read again, so that an update needs no restart
        /// </summary>
        private volatile bool _isVersionAccepted;

        #endregion

        #region Constructor

        /// <summary>
        /// Creates a new FfmpegRunner
        /// </summary>
        /// <param name="logger">Logger</param>
        /// <param name="ffmpegPath">ffmpeg executable</param>
        /// <param name="ffprobePath">ffprobe executable</param>
        public FfmpegRunner(ILogger<FfmpegRunner> logger, string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
        {
            this._logger = logger;
            this._ffmpegPath = ffmpegPath;
            this._ffprobePath = ffprobePath;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Converts a file to standard output
        /// </summary>
        /// <param name="path">Full path to an existing file</param>
        /// <param name="inputOptions">Options of the input</param>
        /// <param name="outputOptions">Options of the output</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>Converted content, or null after a logged failure</returns>
        public Task<byte[]> ConvertAsync(string path, IEnumerable<string> inputOptions, IEnumerable<string> outputOptions, CancellationToken cancellationToken)
        {
            return this.RunAsync(this._ffmpegPath, path, inputOptions.Prepend("-nostdin"), outputOptions.Append("pipe:1"), cancellationToken);
        }

        /// <summary>
        /// Converts a file while its result flows to a stream. It lasts as long as the reader wants, so it has no limit of time
        /// and does not take the place of the short runs.
        /// </summary>
        /// <param name="path">Full path to an existing file</param>
        /// <param name="inputOptions">Options of the input</param>
        /// <param name="outputOptions">Options of the output</param>
        /// <param name="output">Destination of the converted content</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>True when the program succeeded</returns>
        public Task<bool> StreamAsync(string path, IEnumerable<string> inputOptions, IEnumerable<string> outputOptions, Stream output, CancellationToken cancellationToken)
        {
            return this.RunLoggedAsync(this._ffmpegPath, path, inputOptions.Prepend("-nostdin"), outputOptions.Append("pipe:1"), output, cancellationToken);
        }

        /// <summary>
        /// Reads the properties of a file
        /// </summary>
        /// <param name="path">Full path to an existing file</param>
        /// <param name="entries">Entries to read, as written for ffprobe</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the reading</param>
        /// <returns>JSON document, or null after a logged failure</returns>
        public Task<byte[]> ProbeAsync(string path, string entries, CancellationToken cancellationToken)
        {
            return this.RunAsync(this._ffprobePath, path, new[] { "-show_entries", entries, "-of", "json" }, Array.Empty<string>(), cancellationToken);
        }

        /// <summary>
        /// Checks the version printed by ffmpeg
        /// </summary>
        /// <param name="versionText">Output of "ffmpeg -version"</param>
        /// <returns>True when HEIC photos are converted whole</returns>
        internal static bool IsVersionSupported(string versionText)
        {
            // The numbers are padded with spaces, as in "libavcodec     62. 28.100"
            Match match = Regex.Match(versionText, @"^libavcodec\s+(\d{1,5})\.\s*(\d{1,5})\.", RegexOptions.Multiline);
            return match.Success && new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value)) >= MINIMUM_LIBAVCODEC;
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Runs a program on a file within the limits of time and of running processes
        /// </summary>
        /// <param name="command">ffmpeg or ffprobe</param>
        /// <param name="path">Full path to the file</param>
        /// <param name="inputOptions">Options before the file</param>
        /// <param name="outputOptions">Options after the file</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Standard output, or null after a failure</returns>
        private async Task<byte[]> RunAsync(string command, string path, IEnumerable<string> inputOptions, IEnumerable<string> outputOptions, CancellationToken cancellationToken)
        {
            await this._processes.WaitAsync(cancellationToken);
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(TIME_LIMIT);
                using MemoryStream output = new MemoryStream();
                if (await this.RunLoggedAsync(command, path, inputOptions, outputOptions, output, limit.Token) && output.Length > 0)
                    return output.ToArray();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                this._logger.LogWarning("File {Path} not converted within {Seconds} seconds", path, TIME_LIMIT.TotalSeconds);
            }
            finally
            {
                this._processes.Release();
            }
            return null;
        }

        /// <summary>
        /// Runs a program on a file and logs its failure
        /// </summary>
        /// <param name="command">ffmpeg or ffprobe</param>
        /// <param name="path">Full path to the file</param>
        /// <param name="inputOptions">Options before the file</param>
        /// <param name="outputOptions">Options after the file</param>
        /// <param name="output">Destination of the standard output</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>True when the program succeeded</returns>
        private async Task<bool> RunLoggedAsync(string command, string path, IEnumerable<string> inputOptions, IEnumerable<string> outputOptions, Stream output, CancellationToken cancellationToken)
        {
            try
            {
                if (!await this.CheckVersionAsync(cancellationToken))
                    return false;

                List<string> arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file,pipe" };
                arguments.AddRange(inputOptions);
                // The prefix keeps any path from being read as an option or as another protocol
                arguments.AddRange(new[] { "-i", "file:" + path });
                arguments.AddRange(outputOptions);
                ProcessResult result = await ProcessRunner.RunAsync(command, arguments, output, cancellationToken);
                if (result.Success)
                    return true;
                string error = result.ErrorMessage.Length > MAX_LOGGED_ERROR_LENGTH ? result.ErrorMessage.Substring(0, MAX_LOGGED_ERROR_LENGTH) : result.ErrorMessage;
                this._logger.LogWarning("File {Path} not converted: {Error}", path, error);
            }
            catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is UnauthorizedAccessException)
            {
                this._logger.LogWarning("File {Path} not converted: {Error}", path, ex.Message);
            }
            return false;
        }

        /// <summary>
        /// Checks once that the installed ffmpeg is recent enough
        /// </summary>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>True when ffmpeg can be used</returns>
        private async Task<bool> CheckVersionAsync(CancellationToken cancellationToken)
        {
            if (!this._isVersionAccepted)
            {
                string versionText = (await ProcessRunner.RunAsync(this._ffmpegPath, new[] { "-version" }, cancellationToken)).GetOutputText();
                this._isVersionAccepted = IsVersionSupported(versionText);
                if (!this._isVersionAccepted)
                    this._logger.LogWarning("Files not converted: ffmpeg 8.1 or newer is needed, found \"{Version}\"", versionText.Split('\n')[0]);
            }
            return this._isVersionAccepted;
        }

        #endregion
    }
}
