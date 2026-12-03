using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Companion;

internal static class CollectionArtworkStorage
{
    internal const int MaxBackupsPerCollection = 10;

    // Jellyfin's own collection folders are not folders containing the user's videos.
    internal static bool UsesNativeFolder(BaseItem item) => item is BoxSet
        && !string.IsNullOrWhiteSpace(item.Path)
        && CompanionPlugin.Instance is { } plugin
        && LibraryPolicy.ContainsPath(plugin.CollectionsPath, item.Path)
        && !Path.GetFullPath(item.Path).TrimEnd(Path.DirectorySeparatorChar).Equals(
            Path.GetFullPath(plugin.CollectionsPath).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string[] Aliases(BaseItem item, ImageType type)
    {
        if (!UsesNativeFolder(item) || !Directory.Exists(item.Path)) return [];
        string[] names = type == ImageType.Primary ? ["poster", "folder", "cover", "default"] :
            type == ImageType.Logo ? ["logo", "clearlogo"] : [];
        string[] extensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".tbn"];
        return Directory.EnumerateFiles(item.Path).Where(path =>
            names.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            && extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    internal static void RetireAliases(BaseItem item, ImageType type, string savedPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!UsesNativeFolder(item) || !LibraryPolicy.ContainsPath(item.Path, savedPath)) return;
        var backup = Path.Combine(CompanionPlugin.Instance!.DataFolderPath, "collection-image-backups", item.Id.ToString("N"));
        var movedAny = false;
        foreach (var path in Aliases(item, type))
        {
            if (Path.GetFullPath(path).Equals(Path.GetFullPath(savedPath), comparison)) continue;
            // Keep obsolete alternatives outside the folder scanned by Jellyfin.
            try
            {
                Directory.CreateDirectory(backup);
                File.Move(path, Path.Combine(backup, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path)));
                movedAny = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Transient lock or permission issue on an alias must not fail saving the active artwork.
            }
        }

        if (movedAny)
        {
            PruneBackups(backup, MaxBackupsPerCollection);
        }
    }

    internal static void PruneBackups(string backupDirectory, int maxBackups)
    {
        try
        {
            if (!Directory.Exists(backupDirectory)) return;
            var files = new DirectoryInfo(backupDirectory)
                .GetFiles()
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.CreationTimeUtc)
                .Skip(Math.Max(0, maxBackups))
                .ToArray();
            foreach (var file in files)
            {
                try { file.Delete(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Ignore pruning errors so backup cleanup never breaks artwork saves.
        }
    }
}
