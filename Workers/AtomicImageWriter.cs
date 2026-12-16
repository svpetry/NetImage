using System;
using System.IO;
using System.Threading.Tasks;

namespace NetImage.Workers
{
    /// <summary>
    /// Writes an image snapshot to a temporary file in the destination directory, then replaces the target in one
    /// filesystem operation so an interrupted save leaves the previous image intact instead of truncating it in
    /// place.
    /// </summary>
    internal static class AtomicImageWriter
    {
        /// <summary>
        /// Atomically replaces <paramref name="imageName"/> with <paramref name="snapshot"/>. A locked or protected
        /// destination surfaces as <see cref="IOException"/> to preserve the worker's public save contract.
        /// </summary>
        public static async Task WriteAsync(byte[] snapshot, string imageName)
        {
            var targetPath = Path.GetFullPath(imageName);
            var targetDirectory = Path.GetDirectoryName(targetPath)
                ?? throw new ArgumentException("The image path has no directory.", nameof(imageName));
            var temporaryPath = Path.Combine(targetDirectory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

            try
            {
                await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    await stream.WriteAsync(snapshot);
                    await stream.FlushAsync();
                }

                File.Move(temporaryPath, targetPath, overwrite: true);
            }
            catch (Exception failure)
            {
                try
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
                catch
                {
                    // Preserve the original save failure; the temporary file is harmless if cleanup is blocked.
                }

                // Replacing a locked or protected destination surfaces as UnauthorizedAccessException on Windows.
                if (failure is UnauthorizedAccessException accessDenied)
                    throw new IOException("The image could not be replaced.", accessDenied);

                throw;
            }
        }
    }
}
