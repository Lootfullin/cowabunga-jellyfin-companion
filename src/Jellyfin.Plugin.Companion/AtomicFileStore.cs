using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.Companion;

internal static class AtomicFileStore
{
    private const int MaxMoveAttempts = 4;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    internal static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var json = options is null
            ? JsonSerializer.Serialize(value)
            : JsonSerializer.Serialize(value, options);
        WriteText(path, json);
    }

    internal static void WriteText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = Utf8NoBom.GetBytes(content);
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            MoveWithRetry(temporaryPath, path);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static void MoveWithRetry(string sourcePath, string destinationPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                attempt < MaxMoveAttempts
                && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failures so the primary error is never masked.
        }
    }
}
