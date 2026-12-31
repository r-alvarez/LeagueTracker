using System.Text.Json;
using LeagueTracker.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LeagueTracker.Api.Services;

public sealed record HighlightsStatus(string State, bool Keep, double? SizeMb, DateTime? RenderedUtc, string? Error, bool CanRequest);

public sealed record HighlightsCandidate(string MatchId, string Champion, DateTime GameEndUtc, string GameVersion, double DurationSec);

/// The post-game review as a video: the reel's moments filmed from the replay
/// with the camera on the player, joined into one mp4. Automatic for every
/// recent game. Files-as-truth like the full renders: {matchId}.mp4 is the
/// result, .requested asks for one outside the automatic window, .keep exempts
/// it from retention, .failed.json and .expired keep it from being made again
/// until the owner asks.
public sealed class HighlightsService(LeagueDbContext db, ReplayArchiveService replays, ReviewReelService reels, DataPaths paths, IOptions<MediaRetentionOptions> options)
{
    // Remakes have nothing to review.
    private const double MinGameSec = 300;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    private string Root => Path.Combine(paths.DataDir, "highlights");

    private static bool ValidId(string matchId) => matchId is { Length: > 0 } && matchId.All(ch => char.IsLetterOrDigit(ch) || ch is '_');

    private string Mp4(string matchId) => Path.Combine(Root, $"{matchId}.mp4");
    private string RequestMarker(string matchId) => Path.Combine(Root, $"{matchId}.requested");
    private string KeepMarker(string matchId) => Path.Combine(Root, $"{matchId}.keep");
    private string FailMarker(string matchId) => Path.Combine(Root, $"{matchId}.failed.json");
    private string DismissMarker(string matchId) => FailMarker(matchId) + ".dismissed";
    private string ExpiredMarker(string matchId) => Path.Combine(Root, $"{matchId}.expired");

    public string? VideoPath(string matchId) => ValidId(matchId) && File.Exists(Mp4(matchId)) ? Mp4(matchId) : null;
    public string? VideoTargetPath(string matchId) => ValidId(matchId) ? Mp4(matchId) : null;
    private bool Expired(string matchId) => File.Exists(ExpiredMarker(matchId));

    public static string LeaseKey(string matchId) => $"highlights:{matchId}";

    // Filming is real time and every window costs a seek and a camera lock on
    // top; the full-game rule (twice the footage plus half an hour) covers it.
    public static TimeSpan LeaseFor(IReadOnlyList<ClipWindow> windows) =>
        RenderLeaseService.FullGameLease(windows.Sum(w => w.EndSec - w.StartSec + 45));

    public async Task<HighlightsStatus> StatusAsync(string matchId, RenderLeaseService leases, CancellationToken ct)
    {
        if (!ValidId(matchId)) return new("none", false, null, null, null, false);
        if (VideoPath(matchId) is { } path)
        {
            var info = new FileInfo(path);
            return new("done", File.Exists(KeepMarker(matchId)), Math.Round(info.Length / 1024.0 / 1024.0, 1), info.LastWriteTimeUtc, null, false);
        }
        if (leases.IsLeased(LeaseKey(matchId))) return new("rendering", false, null, null, null, false);
        var possible = replays.PathFor(matchId) is not null && await WindowsAsync(matchId, ct) is { Count: > 0 };
        if (FailReason(matchId) is { } error) return new("failed", false, null, null, error, possible);
        if (Expired(matchId)) return new("expired", false, null, null, null, possible);
        if (!possible) return new("none", false, null, null, null, false);
        var queued = (await CandidatesAsync(matchId, ct)).Count > 0;
        return new(queued ? "pending" : "none", false, null, null, null, !queued);
    }

    /// The reel as render windows, camera on the player throughout. Empty when
    /// the game had no moments; the same list the agent's live review walks.
    public async Task<List<ClipWindow>> WindowsAsync(string matchId, CancellationToken ct) =>
        await reels.GetAsync(matchId, ct) is { } reel ? ToWindows(reel.Moments) : [];

    public static List<ClipWindow> ToWindows(IReadOnlyList<ReviewReelService.Moment> moments) =>
        [.. moments.Select((m, i) => new ClipWindow(i, m.StartSec, m.EndSec, m.Title, []))];

    /// Games that should get a video and have none, newest first: everything
    /// recent, plus whatever an owner asked for.
    public async Task<List<HighlightsCandidate>> CandidatesAsync(string? onlyMatchId, CancellationToken ct)
    {
        var open = replays.ArchivedMatchIds()
            .Where(id => (onlyMatchId is null || id == onlyMatchId) && VideoPath(id) is null && FailReason(id) is null && !Expired(id))
            .ToList();
        if (open is not { Count: > 0 }) return [];
        var requested = open.Where(id => File.Exists(RequestMarker(id))).ToList();
        var since = DateTime.UtcNow.AddDays(-options.Value.HighlightWindowDays);
        return await db.Matches.AsNoTracking()
            .Where(m => open.Contains(m.Id) && m.HasTimeline && m.DurationSec >= MinGameSec
                && (m.GameEndUtc >= since || requested.Contains(m.Id)))
            .OrderByDescending(m => m.GameEndUtc)
            .Select(m => new HighlightsCandidate(m.Id, m.Champion, m.GameEndUtc, m.GameVersion, m.DurationSec))
            .ToListAsync(ct);
    }

    /// Asks for one outside the automatic rule: an older game, a failed or
    /// expired one, or (redo) one that came out badly.
    public string? Request(string matchId, bool redo = false)
    {
        if (!ValidId(matchId)) return "invalid match id";
        if (replays.PathFor(matchId) is null) return "no archived replay for this game";
        if (redo) File.Delete(Path.Combine(EnsureRoot(), $"{matchId}.mp4"));
        if (VideoPath(matchId) is not null) return null;
        EnsureRoot();
        ClearVerdicts(matchId);
        File.WriteAllText(RequestMarker(matchId), DateTime.UtcNow.ToString("o"));
        return null;
    }

    public void Complete(string matchId)
    {
        if (!ValidId(matchId) || !Directory.Exists(Root)) return;
        File.Delete(RequestMarker(matchId));
        ClearVerdicts(matchId);
    }

    public void MarkFailed(string matchId, string error)
    {
        if (!ValidId(matchId)) return;
        EnsureRoot();
        File.Delete(RequestMarker(matchId));
        File.WriteAllText(FailMarker(matchId), JsonSerializer.Serialize(new { error, atUtc = DateTime.UtcNow }, Json));
    }

    public string? FailReason(string matchId)
    {
        if (!ValidId(matchId) || !File.Exists(FailMarker(matchId))) return null;
        try
        {
            return JsonDocument.Parse(File.ReadAllText(FailMarker(matchId))).RootElement.GetProperty("error").GetString() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    public bool Dismiss(string matchId)
    {
        if (FailReason(matchId) is null) return false;
        File.WriteAllText(DismissMarker(matchId), DateTime.UtcNow.ToString("o"));
        return true;
    }

    // The marker is what stops a deleted video from being filmed again on the
    // next poll while its replay is still here.
    public long Expire(string matchId, string reason)
    {
        if (VideoPath(matchId) is not { } path) return 0;
        var bytes = new FileInfo(path).Length;
        File.WriteAllText(ExpiredMarker(matchId), reason);
        File.Delete(path);
        File.Delete(KeepMarker(matchId));
        return bytes;
    }

    public long KeptBytes() => Videos().Where(v => File.Exists(KeepMarker(v.MatchId))).Sum(v => v.Bytes);

    /// keptElsewhere: pins of the other families, which share one cap.
    public string? ToggleKeep(string matchId, long keptElsewhere, long keptCapBytes)
    {
        if (VideoPath(matchId) is not { } path) return "no highlights to keep";
        var marker = KeepMarker(matchId);
        if (File.Exists(marker)) { File.Delete(marker); return null; }
        var wouldHold = keptElsewhere + KeptBytes() + new FileInfo(path).Length;
        if (wouldHold > keptCapBytes)
        {
            return $"kept videos would hold {wouldHold / 1024.0 / 1024 / 1024:0.0} GB, over the {keptCapBytes / 1024.0 / 1024 / 1024:0.0} GB allowed for pins";
        }
        File.WriteAllText(marker, DateTime.UtcNow.ToString("o"));
        return null;
    }

    public List<(string MatchId, long Bytes, DateTime RenderedUtc)> Unkept() =>
        [.. Videos().Where(v => !File.Exists(KeepMarker(v.MatchId)))];

    public async Task<List<object>> QueueRowsAsync(RenderLeaseService leases, CancellationToken ct)
    {
        var rows = new List<object>();
        foreach (var c in await CandidatesAsync(null, ct))
        {
            var rendering = leases.IsLeased(LeaseKey(c.MatchId));
            if (!rendering && await WindowsAsync(c.MatchId, ct) is not { Count: > 0 }) continue;
            rows.Add(Row(c.MatchId, c.Champion, c.GameEndUtc, rendering ? "rendering" : "pending", null));
        }

        var failed = Directory.Exists(Root)
            ? Directory.EnumerateFiles(Root, "*.failed.json").Select(f => Path.GetFileName(f)[..^".failed.json".Length])
                .Where(id => !File.Exists(DismissMarker(id)) && VideoPath(id) is null).ToList()
            : [];
        if (failed is { Count: > 0 })
        {
            foreach (var m in await db.Matches.AsNoTracking().Where(m => failed.Contains(m.Id))
                .OrderByDescending(m => m.GameEndUtc).Select(m => new { m.Id, m.Champion, m.GameEndUtc }).ToListAsync(ct))
            {
                rows.Add(Row(m.Id, m.Champion, m.GameEndUtc, "failed", FailReason(m.Id)));
            }
        }
        return rows;

        static object Row(string matchId, string champion, DateTime gameEndUtc, string status, string? error) =>
            new { MatchId = matchId, Champion = champion, GameEndUtc = gameEndUtc, Kind = "highlights", Status = status, Error = error };
    }

    private IEnumerable<(string MatchId, long Bytes, DateTime RenderedUtc)> Videos() =>
        !Directory.Exists(Root) ? [] : Directory.EnumerateFiles(Root, "*.mp4")
            .Select(f => new FileInfo(f))
            .Select(f => (Path.GetFileNameWithoutExtension(f.Name), f.Length, f.LastWriteTimeUtc));

    private void ClearVerdicts(string matchId)
    {
        File.Delete(FailMarker(matchId));
        File.Delete(DismissMarker(matchId));
        File.Delete(ExpiredMarker(matchId));
    }

    private string EnsureRoot() => Directory.CreateDirectory(Root).FullName;
}
