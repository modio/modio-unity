using System;
using System.IO;

namespace Modio.FileIO
{
    /// <summary>
    /// Checks zip entry names before extraction so that no entry can be written outside the directory
    /// it is being extracted into.
    /// </summary>
    internal static class ZipEntryPathValidator
    {
        static readonly char[] Separators = { '/', '\\' };

        /// <summary>
        /// Returns false for entry names that are rooted, contain a drive or stream separator (<c>:</c>), or have a
        /// path part made only of dots and spaces. Windows strips trailing dots and spaces from each part of a
        /// path, so a part such as <c>".. "</c> resolves to <c>".."</c>. A part that is exactly <c>"."</c> is allowed.
        /// </summary>
        internal static bool IsSafeEntryName(string entryName)
        {
            if (string.IsNullOrEmpty(entryName)) return false;
            if (entryName[0] == '/' || entryName[0] == '\\') return false;
            if (entryName.IndexOf(':') >= 0) return false;
            if (entryName.IndexOf('\0') >= 0) return false;

            foreach (string part in entryName.Split(Separators))
            {
                if (part == ".") continue;
                if (part.Length > 0 && part.Trim(' ', '.').Length == 0) return false;
            }

            return true;
        }

        /// <summary>
        /// Returns true if <paramref name="filePath"/> resolves to a location strictly inside
        /// <paramref name="directoryPath"/>. Fails closed: returns false if either path can't be resolved.
        /// </summary>
        internal static bool IsPathInsideDirectory(string directoryPath, string filePath)
        {
            try
            {
                string fullDirectory = Path.GetFullPath(directoryPath);

                if (fullDirectory[fullDirectory.Length - 1] != Path.DirectorySeparatorChar
                    && fullDirectory[fullDirectory.Length - 1] != Path.AltDirectorySeparatorChar)
                    fullDirectory += Path.DirectorySeparatorChar;

                string fullFile = Path.GetFullPath(filePath);

                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                return fullFile.Length > fullDirectory.Length && fullFile.StartsWith(fullDirectory, comparison);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
