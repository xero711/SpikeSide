using System.Text.Json;

namespace ValoAutoPick;

public static class Edition
{
#if TRIAL
    public static bool IsTrial => true;
#else
    public static bool IsTrial => false;
#endif
    public static string DisplayName => IsTrial ? "SpikeSide 体験版" : "SpikeSide";
}

public record Agent(string Id, string Name, string Role, string RoleIconId = "", bool IsBaseContent = false)
{
    public override string ToString() => Name;
}
public record LiveRosterPlayer(string Subject, string TeamId, string AgentId, bool Incognito, bool HideAccountLevel, int? AccountLevel);
public record LiveRosterMatch(string MatchId, string MapId, string ModeId, IReadOnlyList<LiveRosterPlayer> Players);
public static class AgentAccess
{
    // Base agents are selectable for every account but are not returned by
    // the account's purchased-agent entitlements endpoint.
    private static readonly HashSet<string> BaseAgents = new(StringComparer.OrdinalIgnoreCase)
    {
        "320b2a48-4d9b-a075-30f1-1f93a9b638fa", "eb93336a-449b-9c1b-0a54-a891f7921d69",
        "9f0d8ba9-4140-b941-57d3-a7ad57c6b417", "569fdd95-4d10-43ab-ca70-79becc718b46",
        "add6443a-41bd-e414-f6ad-e58d267f4e95"
    };
    public static HashSet<string> WithBaseAgents(IEnumerable<string> owned, IEnumerable<Agent>? catalogue = null)
    {
        var allowed = new HashSet<string>(owned, StringComparer.OrdinalIgnoreCase);
        allowed.UnionWith(BaseAgents);
        if (catalogue != null) allowed.UnionWith(catalogue.Where(agent => agent.IsBaseContent).Select(agent => agent.Id));
        return allowed;
    }
}
public static class RegionDisplay
{
    public static string Name(string region, string shard) => shard == "pbe" ? "テスト環境（PBE）" : region switch
    {
        "ap" => "アジア太平洋（東京など）",
        "na" => "北アメリカ",
        "eu" => "ヨーロッパ",
        "kr" => "韓国",
        "br" => "ブラジル",
        "latam" => "ラテンアメリカ",
        _ => "地域不明"
    };
}
public sealed class Settings
{
    private static readonly string[] LoginBrowserIds = ["msedge", "chrome", "brave", "vivaldi", "chromium", "firefox"];
    public string AgentId { get; set; } = "";
    public Dictionary<string, string> MapAgents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool StartOnLaunch { get; set; } = false;
    public string Region { get; set; } = "auto";
    public bool SystemBrowserLogin { get; set; }
    // Browser whose dedicated login profile holds the Riot session (msedge, chrome, brave, ...).
    public string LoginBrowserId { get; set; } = "";
    public string Theme { get; set; } = "dark";
    public string LiveEngineMode { get; set; } = "balanced";
    public bool LiveEngineEnabled { get; set; } = true;
    public Settings Normalize()
    {
        if (!Guid.TryParse(AgentId, out _)) AgentId = "";
        MapAgents = (MapAgents ?? new()).Where(x => !string.IsNullOrWhiteSpace(x.Key) && Guid.TryParse(x.Value, out _)).GroupBy(x => MapCatalog.Key(x.Key), StringComparer.OrdinalIgnoreCase).Where(x => x.Key.Length > 0).ToDictionary(x => x.Key, x => x.Last().Value, StringComparer.OrdinalIgnoreCase);
        if (Edition.IsTrial) MapAgents.Clear();
        if (!new[] { "auto", "ap", "na", "eu", "kr", "br", "latam", "pbe" }.Contains(Region)) Region = "auto";
        Theme = string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        LoginBrowserId = (LoginBrowserId ?? "").Trim().ToLowerInvariant();
        if (!LoginBrowserIds.Contains(LoginBrowserId)) LoginBrowserId = "";
        LiveEngineMode = (LiveEngineMode ?? "").Trim().ToLowerInvariant() switch
        {
            "ultralight" or "ultra_light" or "ultra-light" => "ultralight",
            "precision" => "precision",
            _ => "balanced"
        };
        return this;
    }

    // The live tab saves these itself. A page that rebuilds the settings from its own
    // controls must carry them over instead of resetting them to their defaults.
    public Settings KeepLiveEngine(Settings stored)
    {
        LiveEngineMode = stored.LiveEngineMode;
        LiveEngineEnabled = stored.LiveEngineEnabled;
        return this;
    }
}
public static class Storage
{
    private static readonly JsonSerializerOptions SaveJson = new() { WriteIndented = true };
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ValoAutoPick");
    public static string SettingsPath => Path.Combine(Folder, Edition.IsTrial ? "quickpickerpro-trial-settings.json" : "quickpickerpro-settings.json");
    public static Settings Load()
    {
        try { return Parse(File.ReadAllText(File.Exists(SettingsPath) || Edition.IsTrial ? SettingsPath : Path.Combine(Folder, "settings.json"))); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    internal static Settings Parse(string json)
    {
        var settings = JsonSerializer.Deserialize<Settings>(json) ?? new();
        if (string.IsNullOrWhiteSpace(settings.AgentId))
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var oldPriority = document.RootElement.EnumerateObject()
                    .FirstOrDefault(property => property.Name.Equals("Priority", StringComparison.OrdinalIgnoreCase)).Value;
                if (oldPriority.ValueKind == JsonValueKind.Array && oldPriority.GetArrayLength() > 0 && oldPriority[0].ValueKind == JsonValueKind.String)
                    settings.AgentId = oldPriority[0].GetString() ?? "";
            }
        }
        return settings.Normalize();
    }
    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(Folder);
        var temp = $"{SettingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings.Normalize(), SaveJson));
            File.Move(temp, SettingsPath, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
public record Player(string Subject, string CharacterID, string CharacterSelectionState);
public record MatchSnapshot(string Id, string State, IReadOnlyList<Player> Allies, string MapId = "");
public sealed record RiotMatchHistoryEntry(string MatchId, long GameStartTime, string QueueId);
public sealed record RiotMatchHistoryPage(IReadOnlyList<RiotMatchHistoryEntry> Entries, int RawCount, int? Total);

internal static class MatchHistoryPaging
{
    internal static (int NextIndex, bool HasMore) Advance(int previousNextIndex, bool previousHasMore, bool refresh, int startIndex, int pageSize, int rawCount, int? total)
    {
        var next = refresh ? Math.Max(previousNextIndex, startIndex + pageSize) : startIndex + pageSize;
        var hasMore = total.HasValue ? next < total.Value : refresh && previousNextIndex > pageSize ? previousHasMore : rawCount == pageSize;
        return (next, hasMore);
    }
}
public static class MapCatalog
{
    public static readonly (string Key, string Name)[] Maps = [
        ("Ascent", "アセント"), ("Duality", "バインド"), ("Triad", "ヘイヴン"),
        ("Bonsai", "スプリット"), ("Port", "アイスボックス"), ("Foxtrot", "ブリーズ"),
        ("Canyon", "フラクチャー"), ("Pitt", "パール"), ("Jam", "ロータス"),
        ("Juliett", "サンセット"), ("Infinity", "アビス"), ("Rook", "カロード"), ("Plummet", "サミット"),
        ("HURM_Alley", "ディストリクト"), ("HURM_Bowl", "カスバ"), ("HURM_Helix", "ドリフト"), ("HURM_HighTide", "グリッチ"), ("HURM_Yard", "ピアッツァ")];
    // Display-only names for maps that must not appear in selectable-map settings.
    static readonly (string Key, string Name)[] DisplayOnlyMaps = [("Skirmish_A", "スカーミッシュ")];
    public static string Key(string? mapId) => (mapId ?? "").Trim().TrimEnd('/').Split('/').LastOrDefault() ?? "";
    public static string Name(string? mapId) { var key = Key(mapId); return Maps.Concat(DisplayOnlyMaps).FirstOrDefault(m => m.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Name ?? (key.Length == 0 ? "取得中" : key); }
}
public record PartyQueueSnapshot(string PartyId, string State, string QueueId, bool IsLeader, int RestrictedSeconds, IReadOnlyList<string> EligibleQueues, IReadOnlyList<string> Ineligibilities, bool IsInQueue = false);
public interface IQueueApi
{
    Task<PartyQueueSnapshot> GetQueueSnapshot(CancellationToken ct);
    Task<bool> IsInMatch(CancellationToken ct);
    Task EnterQueue(string partyId, CancellationToken ct);
    Task LeaveQueue(string partyId, CancellationToken ct);
}
public interface IGameApi
{
    string Subject { get; }
    Task<string?> GetMatchId(CancellationToken ct);
    Task<string?> GetCoreMatchId(CancellationToken ct);
    Task<string?> GetCoreMapId(string matchId, CancellationToken ct);
    Task<string?> GetPartyState(CancellationToken ct);
    Task<string?> GetLocalGameFlowState(CancellationToken ct);
    Task<MatchSnapshot> GetMatch(string matchId, CancellationToken ct);
    Task Select(string matchId, string agentId, CancellationToken ct);
    Task Lock(string matchId, string agentId, CancellationToken ct);
    Task<MatchSnapshot?> LockAndConfirm(string matchId, string agentId, CancellationToken ct) => LockWithoutSnapshot(matchId, agentId, ct);
    private async Task<MatchSnapshot?> LockWithoutSnapshot(string matchId, string agentId, CancellationToken ct)
    {
        await Lock(matchId, agentId, ct);
        return null;
    }
}
public sealed class ApiException(int status, int retrySeconds = 5) : Exception($"通信応答: HTTP {status}")
{
    public int Status { get; } = status;
    public int RetrySeconds { get; } = Math.Clamp(retrySeconds, 1, 120);
}
public sealed class ClientUnavailableException(string message) : Exception(message);
