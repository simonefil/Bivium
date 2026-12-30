using System;
using System.Collections.Generic;
using System.IO;

namespace Bivium.Models
{
    /// <summary>
    /// Formats opened by the media viewer, shared by commands, navigation and HTTP endpoint
    /// </summary>
    public static class ViewerMediaTypes
    {
        #region Constants

        /// <summary>
        /// Content type of the only format that can carry active content
        /// </summary>
        public const string SVG_CONTENT_TYPE = "image/svg+xml";

        /// <summary>
        /// Content type of TIFF images
        /// </summary>
        private const string TIFF_CONTENT_TYPE = "image/tiff";

        /// <summary>
        /// Content type by extension; ".ts" is absent because it belongs to TypeScript sources
        /// </summary>
        private static readonly Dictionary<string, string> CONTENT_TYPES = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".jpg", "image/jpeg" },
            { ".jpeg", "image/jpeg" },
            { ".png", "image/png" },
            { ".gif", "image/gif" },
            { ".webp", "image/webp" },
            { ".avif", "image/avif" },
            { ".svg", SVG_CONTENT_TYPE },
            { ".bmp", "image/bmp" },
            { ".ico", "image/x-icon" },
            { ".heic", "image/heic" },
            { ".tiff", TIFF_CONTENT_TYPE },
            { ".tif", TIFF_CONTENT_TYPE },
            { ".mp4", "video/mp4" },
            { ".m4v", "video/mp4" },
            { ".mov", "video/quicktime" },
            { ".webm", "video/webm" },
            { ".ogv", "video/ogg" },
            { ".mkv", "video/x-matroska" }
        };

        /// <summary>
        /// Image types that every browser shows by itself; the other images are converted by the server
        /// </summary>
        private static readonly HashSet<string> BROWSER_IMAGE_TYPES = new HashSet<string>
        {
            "image/jpeg",
            "image/png",
            "image/gif",
            "image/webp",
            "image/avif",
            SVG_CONTENT_TYPE,
            "image/bmp",
            "image/x-icon"
        };

        /// <summary>
        /// Audio codecs, as named by ffprobe, played by the video element; every other codec is converted by the server
        /// </summary>
        private static readonly HashSet<string> BROWSER_AUDIO_CODECS = new HashSet<string>
        {
            "aac",
            "mp3",
            "opus",
            "flac"
        };

        #endregion

        #region Public Methods

        /// <summary>
        /// Resolves the content type of a viewer format
        /// </summary>
        /// <param name="fileName">File name or path</param>
        /// <param name="contentType">Content type to serve, or null when the format is not supported</param>
        /// <returns>True for a viewer format</returns>
        public static bool TryGetContentType(string fileName, out string contentType)
        {
            return CONTENT_TYPES.TryGetValue(Path.GetExtension(fileName ?? ""), out contentType);
        }

        /// <summary>
        /// Checks whether a file is a video of the viewer
        /// </summary>
        /// <param name="fileName">File name or path</param>
        /// <returns>True for a video format</returns>
        public static bool IsVideo(string fileName)
        {
            return TryGetContentType(fileName, out string contentType) && contentType.StartsWith("video/", StringComparison.Ordinal);
        }

        /// <summary>
        /// Checks whether a file is a TIFF image
        /// </summary>
        /// <param name="fileName">File name or path</param>
        /// <returns>True for a TIFF image</returns>
        public static bool IsTiff(string fileName)
        {
            return TryGetContentType(fileName, out string contentType) && contentType == TIFF_CONTENT_TYPE;
        }

        /// <summary>
        /// Checks whether a content type of the viewer is an image to convert before serving it
        /// </summary>
        /// <param name="contentType">Content type of the file</param>
        /// <returns>True when the image must be converted</returns>
        public static bool NeedsConversion(string contentType)
        {
            return contentType.StartsWith("image/", StringComparison.Ordinal) && !BROWSER_IMAGE_TYPES.Contains(contentType);
        }

        /// <summary>
        /// Checks whether the audio of a video is converted by the server
        /// </summary>
        /// <param name="codec">Codec name given by ffprobe</param>
        /// <returns>True when the video element must not play it</returns>
        public static bool NeedsAudioConversion(string codec) => !BROWSER_AUDIO_CODECS.Contains(codec);

        /// <summary>
        /// Chooses the icon of the viewer for a file
        /// </summary>
        /// <param name="fileName">File name or path</param>
        /// <returns>Material icon name</returns>
        public static string GetIcon(string fileName) => IsVideo(fileName) ? "movie" : "image";

        #endregion
    }
}
