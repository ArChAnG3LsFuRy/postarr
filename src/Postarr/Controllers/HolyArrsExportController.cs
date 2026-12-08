using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Postarr.Data;
using Postarr.Models;

namespace Postarr.Controllers;

/// <summary>
/// Settings → Backup → "Export for HolyArrs": one file holding what the Postarr plugin for HolyArrs can take over —
/// the artwork chosen for each Plex title, season and collection, the badge settings, and the auto-collection choices
/// with the collections Postarr made. It holds no keys, tokens or passwords, and nothing on the media server is read
/// or changed to make it.
/// </summary>
[ApiController]
[Route("api/export/holyarrs")]
public class HolyArrsExportController : ControllerBase
{
    private readonly SettingsRepository _repo;
    private readonly IDbContextFactory<PostarrDbContext> _dbFactory;

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public HolyArrsExportController(SettingsRepository repo, IDbContextFactory<PostarrDbContext> dbFactory)
    { _repo = repo; _dbFactory = dbFactory; }

    private static string Kind(MediaType t) => t == MediaType.Show ? "show" : "movie";

    private static long? Num(string? s) => long.TryParse(s, out var n) && n > 0 ? n : null;

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var s   = _repo.Get();
        var cfg = s.AutoCollections ?? new AutoCollectionSettings();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // Plex only: the plugin sends artwork to HolyArrs and Plex.
        var items = await db.LibraryItems.AsNoTracking().Include(i => i.Seasons)
            .Where(i => i.ServerType == "Plex" && (i.MediaType == MediaType.Movie || i.MediaType == MediaType.Show))
            .ToListAsync(ct);
        var titles = items
            .Where(i => !string.IsNullOrEmpty(i.CurrentPosterUrl) || !string.IsNullOrEmpty(i.CurrentBackgroundUrl)
                        || i.Seasons.Any(se => !string.IsNullOrEmpty(se.CurrentPosterUrl)))
            .OrderBy(i => i.Title)
            .Select(i => new
            {
                kind  = Kind(i.MediaType),
                title = i.Title,
                year  = i.Year,
                tmdb  = Num(i.TmdbId),
                imdb  = string.IsNullOrEmpty(i.ImdbId) ? null : i.ImdbId,
                tvdb  = Num(i.TvdbId),
                poster          = i.CurrentPosterUrl,
                posterSource    = i.CurrentPosterSource,
                posterApplied   = i.PosterAppliedToPlex,
                backdrop        = i.CurrentBackgroundUrl,
                backdropSource  = i.CurrentBackgroundSource,
                backdropApplied = i.BackgroundAppliedToPlex,
                seasons = i.Seasons.Where(se => !string.IsNullOrEmpty(se.CurrentPosterUrl)).OrderBy(se => se.SeasonNumber)
                    .Select(se => new
                    {
                        n       = se.SeasonNumber,
                        poster  = se.CurrentPosterUrl,
                        source  = se.CurrentPosterSource,
                        applied = se.LastPosterAppliedUtc != null,
                    }).ToList(),
            }).ToList();

        var collectionArt = (await db.Collections.AsNoTracking()
                .Where(c => c.ServerType == "Plex" && c.CurrentPosterUrl != null && c.CurrentPosterUrl != "").ToListAsync(ct))
            .Select(c => new
            {
                plexKey = c.PlexRatingKey,
                section = c.PlexLibrarySectionId,
                kind    = Kind(c.MediaType),
                title   = c.Title,
                poster  = c.CurrentPosterUrl,
                source  = c.CurrentPosterSource,
                tmdb    = Num(c.TmdbId),
            }).ToList();

        var managed = (await db.ManagedCollections.AsNoTracking().Where(m => m.ServerType == "Plex").ToListAsync(ct))
            .Select(m => new
            {
                section       = m.SectionKey,
                kind          = Kind(m.MediaType),
                setKey        = m.SetKey,
                collectionKey = m.CollectionKey,
                title         = m.Title,
                id            = m.ServerCollectionId,
            }).ToList();

        var asm = System.Reflection.Assembly.GetEntryAssembly();
        var ver = asm?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                     .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
                  ?? asm?.GetName().Version?.ToString() ?? "unknown";

        var file = new
        {
            format          = "postarr-export",
            version         = 1,
            appVersion      = ver.Split('+')[0],
            madeUtc         = DateTime.UtcNow,
            preferTextless  = s.PreferTextlessPosters,
            overlays        = s.Overlays ?? new OverlaySettings(),
            overlayDefaults = new OverlaySettings(),   // so a moved badge can be told from one left where it was
            titles,
            collectionArt,
            autoCollections = new
            {
                syncAfterScan = cfg.SyncAfterScan,
                sets   = cfg.Sets.Select(x => new { key = x.Key, enabled = x.Enabled, minItems = x.MinItems }).ToList(),
                custom = cfg.Custom.Select(x => new
                {
                    id = x.Id, name = x.Name, enabled = x.Enabled, source = x.Source, listRef = x.ListRef,
                    movies = x.Movies, shows = x.Shows,
                }).ToList(),
            },
            managed,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(file, _json);
        return File(bytes, "application/json", "postarr-export.json");
    }
}
