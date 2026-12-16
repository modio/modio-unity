using ICSharpCode.SharpZipLib.Zip;

namespace Modio.FileIO
{
    /// <summary>
    /// Thrown by <see cref="ModioZipInputStream"/> when an archive decompresses to more bytes than allowed.
    /// </summary>
    public class DecompressedSizeLimitException : ZipException
    {
        /// <summary>The limit, in bytes, that was exceeded.</summary>
        public long Limit { get; }

        /// <summary>
        /// True when a single entry exceeded the size in its local header; false when the archive total exceeded
        /// <see cref="ModioZipInputStream.MaxDecompressedBytes"/>.
        /// </summary>
        public bool IsEntryLimit { get; }

        public DecompressedSizeLimitException(string message, long limit, bool isEntryLimit) : base(message)
        {
            Limit = limit;
            IsEntryLimit = isEntryLimit;
        }
    }
}
