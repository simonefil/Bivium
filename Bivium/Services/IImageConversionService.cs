namespace Bivium.Services
{
    /// <summary>
    /// Interface for the conversion of images that not every browser can show
    /// </summary>
    public interface IImageConversionService
    {
        /// <summary>
        /// Converts an image to JPEG
        /// </summary>
        /// <param name="path">Full path to an existing image</param>
        /// <param name="cancellationToken">Cancellation token that also terminates the conversion</param>
        /// <returns>JPEG content, or null when the image cannot be converted</returns>
        Task<byte[]> ConvertToJpegAsync(string path, CancellationToken cancellationToken);
    }
}
