using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Companion;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("CowabungaCompanion")]
public sealed class CompanionController(LibraryPolicy policy, LegacyMigration migration, ArtworkCoordinator images) : ControllerBase
{
    [HttpGet("Status")]
    public ActionResult GetStatus() => Ok(new
    {
        Name = "Cowabunga Jellyfin Companion",
        Version = typeof(CompanionController).Assembly.GetName().Version?.ToString(),
        Libraries = policy.GetLibraries().Select(folder => new { Id = folder.ItemId, folder.Name, Type = folder.CollectionType?.ToString(), Locations = folder.Locations ?? [] }),
        ActiveLegacyPlugins = migration.ActiveLegacyPlugins(),
        LegacyConfigurations = migration.AvailableConfigurations(),
        PendingImages = images.PendingCount
    });

    [HttpGet("SmbShares")]
    public ActionResult GetSmbShares()
    {
        var host = SmbShareDiscovery.GetPreferredLanHost();
        if (string.IsNullOrWhiteSpace(host) && HttpContext?.Request?.Host.HasValue == true)
        {
            host = HttpContext.Request.Host.Host;
        }

        var shares = SmbShareDiscovery.DiscoverLocalShares();
        var locations = new List<string>();
        foreach (var folder in policy.GetLibraries())
        {
            if (folder.Locations is not null)
            {
                locations.AddRange(folder.Locations.Where(p => !string.IsNullOrWhiteSpace(p)));
            }
        }

        var config = Plugin.GetConfiguration();
        foreach (var qbitPath in new[] { config.TvQbitMoviePath, config.TvQbitAnimationPath, config.TvQbitSeriesPath, config.TvQbitDownloadPath })
        {
            if (!string.IsNullOrWhiteSpace(qbitPath))
            {
                locations.Add(qbitPath);
            }
        }

        var suggestions = SmbShareDiscovery.MapLibrariesToSmbShares(locations, shares, host);
        return Ok(new
        {
            Host = host,
            Shares = shares.Select(s => new
            {
                s.Name,
                s.Path,
                SmbUrl = string.IsNullOrWhiteSpace(host) ? string.Empty : $"smb://{host}/{s.Name}",
            }),
            Suggestions = suggestions.Select(m => new
            {
                m.ServerPrefix,
                m.ClientPrefix,
                m.ShareName,
            }),
        });
    }

    [HttpPost("ImportLegacy")]
    public ActionResult ImportLegacy()
    {
        try { return Ok(new { Imported = migration.Import() }); }
        catch (Exception error) when (error is System.Xml.XmlException or FormatException or ArgumentException)
        { return BadRequest("One of the legacy configurations is invalid. No settings were imported."); }
    }
}
