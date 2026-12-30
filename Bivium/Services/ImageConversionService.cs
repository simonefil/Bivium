using System.Buffers.Binary;
using Bivium.Models;

namespace Bivium.Services
{
    /// <summary>
    /// Converts images to JPEG with ffmpeg
    /// </summary>
    public class ImageConversionService : IImageConversionService
    {
        #region Class Variables

        /// <summary>
        /// Logger
        /// </summary>
        private readonly ILogger<ImageConversionService> _logger;

        /// <summary>
        /// Runner of ffmpeg
        /// </summary>
        private readonly FfmpegRunner _ffmpegRunner;

        #endregion

        #region Constructor

        /// <summary>
        /// Creates a new ImageConversionService
        /// </summary>
        /// <param name="logger">Logger</param>
        /// <param name="ffmpegRunner">Runner of ffmpeg</param>
        public ImageConversionService(ILogger<ImageConversionService> logger, FfmpegRunner ffmpegRunner)
        {
            this._logger = logger;
            this._ffmpegRunner = ffmpegRunner;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Converts an image to JPEG
        /// </summary>
        /// <param name="path">Full path to an existing image</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>JPEG content, or null when the image cannot be converted</returns>
        public async Task<byte[]> ConvertToJpegAsync(string path, CancellationToken cancellationToken)
        {
            bool isTiff = ViewerMediaTypes.IsTiff(path);
            if (isTiff && !IsTiffDecodable(path))
            {
                this._logger.LogWarning("Image {Path} not converted: TIFF layout not supported by ffmpeg", path);
                return null;
            }
            // The reader chosen for a TIFF by default takes "%d" in the name for a numbered sequence
            string[] inputOptions = isTiff ? new[] { "-f", "tiff_pipe" } : Array.Empty<string>();
            return await this._ffmpegRunner.ConvertAsync(path, inputOptions, new[] { "-frames:v", "1", "-q:v", "3", "-f", "mjpeg" }, cancellationToken);
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Recognizes the TIFF layouts, tiles and JPEG compression, that ffmpeg reports as decoded while returning a black image
        /// </summary>
        /// <param name="path">Full path to the image</param>
        /// <returns>False for those layouts; any other defect is left to ffmpeg</returns>
        private static bool IsTiffDecodable(string path)
        {
            const int COMPRESSION_TAG = 259;
            const int TILE_WIDTH_TAG = 322;
            const int OLD_JPEG = 6;
            const int JPEG = 7;

            try
            {
                using FileStream stream = File.OpenRead(path);
                Span<byte> buffer = stackalloc byte[12];
                if (stream.ReadAtLeast(buffer.Slice(0, 8), 8, false) < 8)
                    return true;
                bool isLittleEndian = buffer[0] == 'I';
                stream.Position = isLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(4)) : BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(4));
                if (stream.ReadAtLeast(buffer.Slice(0, 2), 2, false) < 2)
                    return true;

                // Directory of the first image: entries of 12 bytes with tag, type, count and value
                int count = ReadUInt16(buffer, isLittleEndian);
                for (int i = 0; i < count && stream.ReadAtLeast(buffer, 12, false) == 12; i++)
                {
                    int tag = ReadUInt16(buffer, isLittleEndian);
                    int value = ReadUInt16(buffer.Slice(8), isLittleEndian);
                    if (tag == TILE_WIDTH_TAG || (tag == COMPRESSION_TAG && (value == OLD_JPEG || value == JPEG)))
                        return false;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // ffmpeg meets the same error and reports it
            }
            return true;
        }

        /// <summary>
        /// Reads a number in the byte order of the TIFF
        /// </summary>
        /// <param name="buffer">Bytes to read</param>
        /// <param name="isLittleEndian">Byte order</param>
        /// <returns>Value</returns>
        private static int ReadUInt16(ReadOnlySpan<byte> buffer, bool isLittleEndian)
        {
            return isLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(buffer) : BinaryPrimitives.ReadUInt16BigEndian(buffer);
        }

        #endregion
    }
}
