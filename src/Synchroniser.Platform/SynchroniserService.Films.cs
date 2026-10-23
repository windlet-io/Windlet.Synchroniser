using System.Text.Json;
using Contracts.Events.Filming;
using Core;
using Microsoft.Extensions.Logging;
using Synchroniser.Platform.Model;

namespace Synchroniser.Platform;

/// <summary>
/// A production's film (2026-10-08, Synion.Docs#60): ONE asset document, asset://film/{id}, made from a ready keyframe board, its clips
/// in FilmJson as a board's panels are, each clip shot a CLIP asset made from the film (the kind the Renderer cuts scenes from). What the
/// person waits for is the shoot-film command's handling (#83), estimated from that command's own runs.
/// </summary>
public partial class SynchroniserService
{
    private const string ShootFilm = "shoot-film";

    private void HandleFilmToBeShotStartedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<FilmToBeShotStartedV1>();
        var from = Said(e.FromKeyframesId)?.Trim().ToLowerInvariant();
        var film = new FilmFacts
        {
            Title = e.Title, Provider = e.Provider, Model = e.Model, Quality = e.Quality, DerivedFrom = from, Supervised = true, BasedOn = Said(e.BasedOnFilmId)?.Trim().ToLowerInvariant(),
            Clips = (e.Clips ?? []).OrderBy(c => c.Index).Select(c => new FilmClipEntry
            {
                Index = c.Index, Kept = c.Kept, Shows = c.Shows, Words = Said(c.Words), Camera = Said(c.Camera), Seconds = c.Seconds, Status = "pending", StorageKey = c.StorageKey
            }).ToList()
        };
        var doc = new PlatformDoc
        {
            Id = FilmAssetId(ctx.CorrelationId), CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = e.ProjectId, ProductionId = e.ProductionId.Trim().ToLowerInvariant(),
            Kind = "film", Source = "generator", Status = "pending", Name = e.Title, CreatedAt = e.StartedAt,
            // Who started the shoot (Synion.Docs#98), for the process manager's checks after a restart.
            SenderId = ctx.SenderId, SenderKind = ctx.SenderKind,
            // Made FROM the keyframe board, as a panel's picture is made from its board.
            SourceAssetId = from is null ? null : StoryboardAssetId(from),
            FilmJson = Flat.Json(film)
        };
        DateWithArchivedOwners(doc, tenant);
        var handling = Handlings.Begin(ShootFilm, e.StartedAt);
        Handlings.Step(handling, nameof(FilmToBeShotStartedV1), e.StartedAt);
        FilmEstimated(doc, film, handling, e.StartedAt);
        PutAsset(doc, tenant, nameof(FilmToBeShotStartedV1), e.StartedAt);
    }

    /// <summary>A clip is in storage: a CLIP asset made FROM the film (dated with it, purged by its key), and the film counts it.</summary>
    private void HandleFilmClipShotV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<FilmClipShotV1>();
        if (!LoadPendingClip(ctx, tenant, e.Index, nameof(FilmClipShotV1), out var doc, out var film, out var clip)) return;
        if (!string.IsNullOrWhiteSpace(e.StorageKey)) clip.StorageKey = e.StorageKey;
        var asset = new PlatformDoc
        {
            Id = FilmClipAssetId(ctx.CorrelationId, e.Index), CorrelationId = ctx.CorrelationId, TenantId = tenant, ProjectId = doc.ProjectId, ProductionId = doc.ProductionId,
            Kind = "clip", Source = "film", Status = "ready", Name = $"{film.Title} — clip {e.Index + 1}", StorageKey = clip.StorageKey,
            ContentType = e.ContentType, Bytes = e.Bytes, Width = e.Width, Height = e.Height, DurationSeconds = (int)Math.Round(e.DurationMs / 1000.0),   // whole seconds, as every asset's; the film keeps the milliseconds
           
            SourceAssetId = doc.Id, CreatedAt = e.ShotAt, ReadyAt = e.ShotAt,
            ExpiresAt = doc.PurgedAt is not null ? e.ShotAt : doc.ExpiresAt
        };
        PutAsset(asset, tenant, nameof(FilmClipShotV1), e.ShotAt);
        clip.Status = "ready"; clip.ContentType = e.ContentType; clip.Bytes = e.Bytes; clip.Width = e.Width; clip.Height = e.Height; clip.DurationMs = e.DurationMs; clip.AssetId = asset.Id;
        film.Shot++;
        // A kept clip is a step the person reads, never a measure: it lands the moment the film starts and took no studio time, so it is
        // compared as the start is (2026-10-08).
        FilmStepped(doc, film, nameof(FilmClipShotV1), e.ShotAt, e.Index, clip.Kept ? nameof(FilmToBeShotStartedV1) : ClipKey(film));
        PutFilm(doc, film, tenant, nameof(FilmClipShotV1), e.ShotAt);
    }

    private void HandleFilmClipFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<FilmClipFailedV1>();
        if (!LoadPendingClip(ctx, tenant, e.Index, nameof(FilmClipFailedV1), out var doc, out var film, out var clip)) return;
        clip.Status = "failed"; clip.Reason = e.Reason;
        film.Failed++;
        FilmStepped(doc, film, nameof(FilmClipFailedV1), e.FailedAt, e.Index, ClipKey(film));
        PutFilm(doc, film, tenant, nameof(FilmClipFailedV1), e.FailedAt);
    }

    private void HandleFilmCompletedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<FilmCompletedV1>();
        if (!LoadFilm(ctx, tenant, nameof(FilmCompletedV1), out var doc, out var film)) return;
        doc.Status = "ready"; doc.ReadyAt = e.CompletedAt; doc.LastError = null; film.Supervised = false;
        FilmEnded(doc, film, nameof(FilmCompletedV1), e.CompletedAt, Handlings.Completed);
        PutFilm(doc, film, tenant, nameof(FilmCompletedV1), e.CompletedAt);
    }

    private void HandleFilmFailedV1(JsonElement data, JsonElement metadata)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        var e = data.ToEvent<FilmFailedV1>();
        if (!LoadFilm(ctx, tenant, nameof(FilmFailedV1), out var doc, out var film)) return;
        doc.Status = "failed"; doc.LastError = e.Reason; film.Supervised = false;
        FilmEnded(doc, film, nameof(FilmFailedV1), e.FailedAt, Handlings.Failed);
        PutFilm(doc, film, tenant, nameof(FilmFailedV1), e.FailedAt);
    }

    /// <summary>A step of the studio's own job (its waits): the film's handling takes it and the page hears it; a step told twice is no news.</summary>
    private void FilmStepped(JsonElement metadata, string eventName, DateTime at)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!LoadFilm(ctx, tenant, eventName, out var doc, out var film)) return;
        if (!FilmStepped(doc, film, eventName, at)) return;
        PutFilm(doc, film, tenant, eventName, at);
    }

    /// <summary>A check read the shoot still going: the time it was read and the estimate read again; an older reading is no news.</summary>
    private void FilmStill(JsonElement metadata, string eventName, DateTime at)
    {
        if (!Tenant(metadata, out var ctx, out var tenant)) return;
        if (!LoadFilm(ctx, tenant, eventName, out var doc, out var film)) return;
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || !Handlings.Still(h, eventName, at)) return;
        FilmEstimated(doc, film, h, at);
        PutFilm(doc, film, tenant, eventName, at);
    }

    private bool FilmStepped(PlatformDoc doc, FilmFacts film, string eventName, DateTime at, int? index = null, string? key = null)
    {
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || !Handlings.Step(h, eventName, at, index, key)) return false;
        FilmEstimated(doc, film, h, at);
        return true;
    }

    /// <summary>The shoot's end: its handling over, and a completed one, nothing abandoned, kept as a run the next films of its model are estimated by.</summary>
    private void FilmEnded(PlatformDoc doc, FilmFacts film, string eventName, DateTime at, string status)
    {
        if (Flat.Parse<HandlingFacts>(doc.HandlingJson) is not { } h || h.Status != Handlings.Running) return;
        Handlings.End(h, eventName, at, status);
        doc.HandlingJson = Flat.Json(h);
        if (status != Handlings.Completed || film.Clips.Any(c => FilmAbandoned(c.Reason))) return;
        var (history, runs) = HistoryOf(h.Command, film.Model);
        Handlings.Keep(runs, Handlings.RunOf(h, string.Empty, ShotByTheStudio(film)));
        history.HistoryJson = Flat.Json(runs); history.Applies = at; history.UpdatedAt = at;
        Indexer.Index(history, PlatformTenantId);
    }

    /// <summary>A clip the film gave up on: storyboard-pm's FILM_ABANDONED or the person's FILM_STOPPED (2026-10-08), never the storyboard's DESIGN_ABANDONED.</summary>
    private static bool FilmAbandoned(string? reason) => reason?.StartsWith("FILM_ABANDONED", StringComparison.Ordinal) == true || reason?.StartsWith("FILM_STOPPED", StringComparison.Ordinal) == true;

    /// <summary>The estimate read at this fact from the finished films of the same model, the nearest number of clips first.</summary>
    private void FilmEstimated(PlatformDoc doc, FilmFacts film, HandlingFacts h, DateTime at)
    {
        var (_, runs) = HistoryOf(h.Command, film.Model);
        h.Estimate = Handlings.Estimate(h, Handlings.Nearest(runs, string.Empty, ShotByTheStudio(film)), at);
        doc.HandlingJson = Flat.Json(h);
    }

    /// <summary>The k-th clip the studio settled, shot or failed (they land in order, but are compared by count): what runs are compared by. Kept clips are not counted.</summary>
    private static string ClipKey(FilmFacts film) => $"clip#{film.Clips.Count(c => !c.Kept && c.Status is "ready" or "failed")}";

    /// <summary>How many clips the studio itself shoots: what a run's size is (kept ones come for free).</summary>
    private static int ShotByTheStudio(FilmFacts film) => film.Clips.Count(c => !c.Kept);

    private void PutFilm(PlatformDoc doc, FilmFacts film, string tenant, string eventName, DateTime at)
    {
        doc.FilmJson = Flat.Json(film);
        PutAsset(doc, tenant, eventName, at);
    }

    private bool LoadFilm(EventContext ctx, string tenant, string eventName, out PlatformDoc doc, out FilmFacts film)
    {
        film = null!;
        if (!LoadAsset(FilmAssetId(ctx.CorrelationId), tenant, eventName, out doc)) return false;
        film = Flat.Parse<FilmFacts>(doc.FilmJson) ?? new FilmFacts();
        return true;
    }

    /// <summary>The clip a fact names, still pending. One the film never planned, or one already settled, is a gap: logged, the counts stay true.</summary>
    private bool LoadPendingClip(EventContext ctx, string tenant, int index, string eventName, out PlatformDoc doc, out FilmFacts film, out FilmClipEntry clip)
    {
        clip = null!;
        if (!LoadFilm(ctx, tenant, eventName, out doc, out film)) return false;
        var found = film.Clips.FirstOrDefault(c => c.Index == index);
        if (found is { Status: "pending" }) { clip = found; return true; }
        Logger.LogError("{Event} for clip {Index} of {Id}, which is {State}: not folded", eventName, index, doc.Id, found?.Status ?? "not planned");
        return false;
    }

    /// <summary>A film's clip removed leaves the film without it: the clip reads purged and forgets the key. Its words stay.</summary>
    private void ForgetFilmClip(PlatformDoc asset, string tenant, DateTime purgedAt)
    {
        if (asset.Source != "film" || string.IsNullOrWhiteSpace(asset.SourceAssetId)) return;
        if (!LoadAsset(asset.SourceAssetId, tenant, nameof(Contracts.Events.Composing.AssetPurgedV1), out var doc)) return;
        if (Flat.Parse<FilmFacts>(doc.FilmJson) is not { } film) return;
        if (film.Clips.FirstOrDefault(c => string.Equals(c.AssetId, asset.Id, StringComparison.OrdinalIgnoreCase)) is not { } clip) return;
        clip.Status = "purged"; clip.StorageKey = null;
        PutFilm(doc, film, tenant, nameof(Contracts.Events.Composing.AssetPurgedV1), purgedAt);
    }

    private static string FilmAssetId(string filmId) => $"asset://film/{filmId.Trim().ToLowerInvariant()}";

    /// <summary>The clip asset a film's clip IS: derived from "{film}:clip:{index}", so a replay names the same asset.</summary>
    private static string FilmClipAssetId(string filmId, int index) => DerivedImageAssetId($"{filmId.Trim().ToLowerInvariant()}:clip:{index}").Replace("asset://image/", "asset://clip/");
}
