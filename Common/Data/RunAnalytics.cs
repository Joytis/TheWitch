using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Runs.Metrics;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.GameInfo;

namespace Bird.Common.Data;

/// <summary>
/// Uploads run analytics for this mod's character to our Supabase backend via the game's official
/// <see cref="ModManager.OnMetricsUpload"/> hook. The game only fires that hook on release
/// builds, when the user's "Upload Data" setting is on, full console is off, the run wasn't
/// abandoned, and it isn't their first run — so consent and dev-noise filtering are handled
/// upstream. We additionally gate on the mod's own Analytics Enabled config toggle.
///
/// Every character mod compiles its own copy of this class and subscribes separately; each copy
/// only uploads runs played as ITS character (<see cref="BirdModContext.Character"/>), so two
/// installed mods never double-report. All characters share ONE Supabase table; the promoted
/// <c>character</c> column (= mod id) tells them apart.
/// </summary>
internal static class RunAnalytics
{
    // Supabase project config. The anon key is a publishable key restricted by RLS to
    // insert-only on the runs table. Empty values disable uploads entirely.
    private const string SupabaseEndpoint = "https://bjwqinohtgsvnbscnvmb.supabase.co/rest/v1/runs";
    private const string SupabaseAnonKey = "sb_publishable_W9jQ_6zyHkSvUMofbfk6RQ_Lj_NrScl";

    /// <summary>Mirrors the base game's minimum-floor threshold for a run to count.</summary>
    private const int RunLengthThreshold = 5;

#if STS2_BETA
    /// <summary>Blitz runs are ~24 floors; vanilla counts them from 3 map points.</summary>
    private const int BlitzRunLengthThreshold = 3;
#endif

    private static BirdModContext s_ctx = null!;
    private static RunMetricsUploader s_uploader = null!;

    // Same shape the vanilla metrics serializer uses: camelCase, fields included (the metric
    // structs are field-based), ModelIds flattened to their entry string.
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        Converters = { new ModelIdMetricsConverter() },
        IncludeFields = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static void Initialize(BirdModContext ctx)
    {
        s_ctx = ctx;
        s_uploader = new RunMetricsUploader(SupabaseEndpoint, SupabaseAnonKey, ctx.Logger);
        ModManager.OnMetricsUpload += OnMetricsUpload;
    }

    private static void OnMetricsUpload(SerializableRun run, bool isVictory, ulong localPlayerId)
    {
        try
        {
            OnMetricsUploadInternal(run, isVictory, localPlayerId);
        }
        catch (Exception ex)
        {
            s_ctx.Logger.Warn($"Failed to build/upload {s_ctx.ModId} run analytics: {ex.Message}\n{ex.StackTrace}");
        }
    }

    private static void OnMetricsUploadInternal(SerializableRun run, bool isVictory, ulong localPlayerId)
    {
        if (s_ctx.AnalyticsEnabled != null && !s_ctx.AnalyticsEnabled())
        {
            s_ctx.Logger.Info($"Skipping {s_ctx.ModId} analytics upload, disabled in mod config.");
            return;
        }
#if STS2_BETA
        // Standard + Blitz only (tagged by the promoted game_mode column). 0.113 folded the old
        // GameMode.Custom into Standard + IsCustomGame; keep custom runs out.
        if (run.GameMode is not (GameMode.Standard or GameMode.Blitz) || run.IsCustomGame)
#else
        if (run.GameMode != GameMode.Standard)
#endif
        {
            return;
        }
        if (AutoSlayer.IsActive)
        {
            s_ctx.Logger.Info($"Skipping {s_ctx.ModId} analytics upload: AutoSlay bot run.");
            return;
        }
        SerializablePlayer? localPlayer = run.Players.FirstOrDefault(p => p.NetId == localPlayerId);
        if (localPlayer?.CharacterId == null || localPlayer.CharacterId != s_ctx.Character().Id)
        {
            return; // Only runs played as this mod's character.
        }
        List<MapPointHistoryEntry> allPoints = run.MapPointHistory.SelectMany(logs => logs).ToList();
#if STS2_BETA
        // Vanilla MetricUtilities: Blitz runs count from 3 map points, everything else from 5.
        if (allPoints.Count < (run.GameMode == GameMode.Blitz ? BlitzRunLengthThreshold : RunLengthThreshold))
#else
        if (allPoints.Count < RunLengthThreshold)
#endif
        {
            return;
        }

        LocManager.Instance.StartOverridingLanguageAsEnglish();
        try
        {
            RunMetrics metrics = BuildRunMetrics(run, isVictory, localPlayerId, localPlayer, allPoints);
            Upload(run, isVictory, metrics);
        }
        finally
        {
            LocManager.Instance.StopOverridingLanguageAsEnglish();
        }
    }

    /// <summary>Mirrors the vanilla payload built in MetricUtilities.UploadRunMetricsInternal.</summary>
    private static RunMetrics BuildRunMetrics(SerializableRun run, bool isVictory, ulong localPlayerId,
        SerializablePlayer localPlayer, List<MapPointHistoryEntry> allPoints)
    {
        ModelId killedByEncounter = ModelId.none;
        MapPointHistoryEntry? lastPoint = run.MapPointHistory.LastOrDefault()?.LastOrDefault();
        if (!isVictory && lastPoint != null && lastPoint.Rooms.Last().RoomType.IsCombatRoom())
        {
            killedByEncounter = lastPoint.Rooms.Last().ModelId!;
        }

        List<EncounterMetric> encounters = (from e in allPoints
            where e.Rooms.Last().RoomType.IsCombatRoom()
            select new EncounterMetric(e.Rooms.Last().ModelId!.Entry,
                int.Min(e.GetEntry(localPlayerId).DamageTaken, localPlayer.MaxHp),
                e.Rooms.Last().TurnsTaken + 1)).ToList();
        List<CardChoiceMetric> cardChoices = (from e in allPoints
            where e.GetEntry(localPlayerId).CardChoices.Count > 0
            select new CardChoiceMetric(e.GetEntry(localPlayerId).CardChoices)).ToList();
        List<AncientMetric> ancientChoices = (from e in allPoints
            where e.MapPointType == MapPointType.Ancient
            where e.GetEntry(localPlayerId).AncientChoices.Count > 0
            select new AncientMetric(e, e.GetEntry(localPlayerId))).ToList();

        List<ActWinMetric> actWins = new();
        List<EventChoiceMetric> eventChoices = new();
        for (int actIndex = 0; actIndex < run.MapPointHistory.Count; actIndex++)
        {
            foreach (MapPointHistoryEntry entry in run.MapPointHistory[actIndex])
            {
                if (entry.Rooms.First().RoomType == RoomType.Event
                    && entry.GetEntry(localPlayerId).EventChoices.Count != 0
                    && entry.MapPointType != MapPointType.Ancient)
                {
                    eventChoices.Add(new EventChoiceMetric(entry, localPlayerId, run.Acts[actIndex]));
                }
            }
            bool win = actIndex < run.MapPointHistory.Count - 1 || isVictory;
            actWins.Add(new ActWinMetric(run.Acts[actIndex].Id!.Entry, win));
        }

        ProgressState progress = SaveManager.Instance.Progress;
        return new RunMetrics
        {
            Ascension = run.Ascension,
            TotalPlaytime = progress.TotalPlaytime,
#if STS2_BETA
            TotalWinRate = progress.GetTotalNumberOfRuns() > 0 ? (float)progress.GetTotalNumberOfWins() / progress.GetTotalNumberOfRuns() : 0f,
#else
            TotalWinRate = progress.NumberOfRuns > 0 ? (float)progress.Wins / progress.NumberOfRuns : 0f,
#endif
            NumReloads = run.NumReloads,
            BuildId = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "NON-RELEASE-VERSION",
            BuildType = PlatformUtil.GetPlatformBranch().ToName(),
            PlayerId = HashPlayerId(progress.UniqueId),
#if STS2_BETA
            GameMode = GameModeString(run.GameMode),
#endif
            Character = localPlayer.CharacterId!,
            NumPlayers = run.Players.Count,
            Team = run.Players.Count > 1
                ? run.Players.Select(p => p.CharacterId).OfType<ModelId>().ToList()
                : new List<ModelId>(),
            Win = isVictory,
            FloorReached = allPoints.Count,
            KilledByEncounter = killedByEncounter,
            Deck = localPlayer.Deck.Select(c => c.Id).OfType<ModelId>(),
            Relics = localPlayer.Relics.Select(r => r.Id).OfType<ModelId>(),
            RunPlaytime = run.WinTime > 0 ? run.WinTime : run.RunTime,
            Encounters = encounters,
            CardChoices = cardChoices,
            EventChoices = eventChoices,
            AncientChoices = ancientChoices,
            ActWins = actWins,
            CampfireUpgrades = (from c in allPoints.Where(e => e.MapPointType == MapPointType.RestSite)
                    .SelectMany(e => e.GetEntry(localPlayerId).UpgradedCards)
                select c.Entry).ToList(),
            RelicBuys = (from r in allPoints.SelectMany(e => e.GetEntry(localPlayerId).BoughtRelics)
                select r.Entry).ToList(),
            PotionBuys = (from p in allPoints.SelectMany(e => e.GetEntry(localPlayerId).BoughtPotions)
                select p.Entry).ToList(),
            ColorlessBuys = (from c in allPoints.SelectMany(e => e.GetEntry(localPlayerId).BoughtColorless)
                select c.Entry).ToList(),
            PotionDiscards = (from p in allPoints.SelectMany(e => e.GetEntry(localPlayerId).PotionDiscarded)
                select p.Entry).ToList(),
        };
    }

    private static void Upload(SerializableRun run, bool isVictory, RunMetrics metrics)
    {
        // Supabase row: promoted columns for cheap SQL, full vanilla-shaped payload as jsonb.
        // `character` (= mod id) is the per-character discriminator on the shared runs table;
        // see tools/analytics/migrations/001_character_column.sql.
        JsonObject row = new()
        {
            ["character"] = s_ctx.ModId,
#if STS2_BETA
            // STANDARD / BLITZ; see tools/analytics/migrations/002_game_mode_column.sql. Public-branch
            // builds send no value and take the column default (STANDARD).
            ["game_mode"] = metrics.GameMode,
#endif
            ["mod_version"] = GetModVersion(),
            ["game_version"] = metrics.BuildId,
            ["victory"] = isVictory,
            ["ascension"] = run.Ascension,
            ["floor"] = metrics.FloorReached,
            ["playtime"] = (int)metrics.RunPlaytime,
            ["player_hash"] = metrics.PlayerId,
            ["data"] = JsonNode.Parse(JsonSerializer.Serialize(metrics, s_jsonOptions)),
        };
        s_ctx.Logger.Info($"Uploading {s_ctx.ModId} run analytics...");
        s_uploader.Upload(row.ToJsonString(), $"{s_ctx.ModId} run analytics");
    }

#if STS2_BETA
    /// <summary>Same strings as the vanilla payload (private MetricUtilities.GetGameModeString).</summary>
    private static string GameModeString(GameMode mode) => mode switch
    {
        GameMode.Blitz => "BLITZ",
        GameMode.Daily => "DAILY",
        GameMode.Dread => "DREAD",
        GameMode.Standard => "STANDARD",
        _ => "UNKNOWN",
    };
#endif

    private static string GetModVersion() =>
        ModManager.GetLoadedMods().FirstOrDefault(m => m.manifest?.id == s_ctx.ModId)?.manifest?.version ?? "unknown";

    /// <summary>
    /// The game's UniqueId is already an anonymous install id (never the Steam id), but we
    /// still only ship a truncated SHA-256 of it — enough for dedupe/per-player aggregation.
    /// </summary>
    private static string HashPlayerId(string uniqueId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(uniqueId));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}
