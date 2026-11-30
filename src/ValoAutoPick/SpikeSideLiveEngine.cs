using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace ValoAutoPick;

public enum LivePerformanceMode
{
    UltraLight = 0,
    Balanced = 1,
    Precision = 2,
}

public enum LiveDataStatus
{
    Unavailable = 0,
    Estimated = 1,
    Partial = 2,
    Confirmed = 3,
}

public enum LiveEventSource
{
    None = 0,
    ClientApi = 1,
    ClientWebSocket = 2,
    ShooterLog = 3,
    ScreenRecognition = 4,
    PostMatchApi = 5,
    Recovery = 6,
    Mock = 7,
}

public enum LiveEventType
{
    GameProcessChanged = 0,
    LoopStateChanged = 1,
    MatchStarted = 2,
    MatchEnded = 3,
    RoundPhaseChanged = 4,
    RoundEnded = 5,
    ScoreUpdated = 6,
    RosterUpdated = 7,
    KillFeed = 8,
    ScoreboardSnapshot = 9,
    CombatReport = 10,
    SpikeInteraction = 11,
    AgentDeathHint = 12,
}

public enum LiveRoundPhase
{
    Unknown = 0,
    Warmup = 1,
    Buy = 2,
    Combat = 3,
    RoundEnd = 4,
    MatchEnd = 5,
}

public enum LiveTeamSide
{
    Unknown = 0,
    Attack = 1,
    Defense = 2,
}

public readonly record struct LivePresenceUpdate(
    string LoopState,
    string PartyState,
    string MapId,
    int? AllyScore,
    int? EnemyScore);

public readonly record struct LiveMetric<T>(
    T? Value,
    LiveDataStatus Status,
    LiveEventSource Source = LiveEventSource.None,
    double Confidence = 0.0)
{
    public bool HasValue => Status != LiveDataStatus.Unavailable && Value is not null;

    public static LiveMetric<T> Unavailable() => new(default, LiveDataStatus.Unavailable, LiveEventSource.None, 0.0);

    public static LiveMetric<T> Confirmed(T value, LiveEventSource source = LiveEventSource.ClientApi) =>
        new(value, LiveDataStatus.Confirmed, source, 1.0);

    public static LiveMetric<T> Partial(T value, LiveEventSource source, double confidence = 0.85) =>
        new(value, LiveDataStatus.Partial, source, Math.Clamp(confidence, 0.0, 1.0));

    public static LiveMetric<T> Estimated(T value, LiveEventSource source, double confidence = 0.75) =>
        new(value, LiveDataStatus.Estimated, source, Math.Clamp(confidence, 0.0, 1.0));

    public string Format(Func<T, string> formatter, bool includeBadge = false)
    {
        if (!HasValue || Value is null) return "—";
        var formatted = formatter(Value);
        if (!includeBadge) return formatted;
        return Status switch
        {
            LiveDataStatus.Confirmed => formatted,
            LiveDataStatus.Partial => $"{formatted} (部分)",
            LiveDataStatus.Estimated => $"{formatted} (推定)",
            _ => "—",
        };
    }

    public static string StatusLabel(LiveDataStatus status) => status switch
    {
        LiveDataStatus.Confirmed => "確定",
        LiveDataStatus.Partial => "部分取得",
        LiveDataStatus.Estimated => "推定",
        _ => "取得不可",
    };
}

public sealed record LiveEventPayload
{
    public string? LoopState { get; init; }
    public string? MapId { get; init; }
    public string? ModeId { get; init; }
    public string? TeamId { get; init; }
    public LiveRoundPhase? RoundPhase { get; init; }
    public LiveTeamSide? Side { get; init; }
    public int? AllyScore { get; init; }
    public int? EnemyScore { get; init; }
    public string? KillerSubject { get; init; }
    public string? KillerName { get; init; }
    public string? KillerAgent { get; init; }
    public string? VictimSubject { get; init; }
    public string? VictimName { get; init; }
    public string? VictimAgent { get; init; }
    public string? Weapon { get; init; }
    public bool? IsHeadshot { get; init; }
    public int? Kills { get; init; }
    public int? Deaths { get; init; }
    public int? Assists { get; init; }
    public int? CombatScore { get; init; }
    public int? DamageDealt { get; init; }
    public int? DamageReceived { get; init; }
    public int? HeadHits { get; init; }
    public int? BodyHits { get; init; }
    public int? LegHits { get; init; }
    public string? TargetSubject { get; init; }
    public string? TargetName { get; init; }
    public string? TargetAgent { get; init; }
    public string? SpikeAction { get; init; }
    public bool? StartedMidMatch { get; init; }
}

public sealed record LiveEngineEvent(
    string EventId,
    string MatchId,
    DateTimeOffset Timestamp,
    int? Round,
    LiveEventType EventType,
    LiveEventSource Source,
    double Confidence,
    LiveDataStatus DataStatus,
    LiveEventPayload Payload);

public sealed record OpponentDuelStat(
    string OpponentKey,
    string PlayerId,
    string Name,
    string AgentName,
    string AgentId,
    int KillsAgainst,
    int DeathsAgainst,
    int? DamageDealt,
    int? DamageReceived,
    string TopWeapon,
    LiveDataStatus Status)
{
    public int Diff => KillsAgainst - DeathsAgainst;
}

public sealed record LiveKillTimelineEntry(
    string EventId,
    DateTimeOffset Timestamp,
    int Round,
    string KillerId,
    string KillerName,
    string KillerAgent,
    string VictimId,
    string VictimName,
    string VictimAgent,
    string Weapon,
    bool IsHeadshot,
    bool IsFirstKill,
    bool IsLocalKiller,
    bool IsLocalVictim,
    LiveEventSource Source,
    double Confidence,
    LiveDataStatus Status);

public sealed record LiveWeaponStat(
    string Weapon,
    int Kills,
    int Deaths,
    int HeadshotKills,
    LiveMetric<double> HeadshotKillPercent,
    LiveMetric<int> DamageDealt,
    LiveDataStatus Status);

public sealed record LiveRoundStat(
    int RoundNumber,
    LiveTeamSide Side,
    MatchOutcome Outcome,
    int Kills,
    int Deaths,
    int Assists,
    int? DamageDealt,
    int? DamageReceived,
    bool FirstKill,
    bool FirstDeath,
    int MultiKillCount,
    bool SpikeInteraction,
    LiveDataStatus Status);

public sealed record LivePerformanceSnapshot(
    LivePerformanceMode Mode,
    bool EngineRunning,
    bool ValorantRunning,
    bool CaptureActive,
    double ProcessCpuPercent,
    double ProcessWorkingSetMb,
    double ManagedHeapMb,
    double EngineDeltaMb,
    double RecognitionFps,
    long EventsProcessed,
    long EventsDeduplicated,
    long EventsDropped,
    double LastEventLatencyMs);

public sealed record LiveMatchSnapshot(
    string MatchId,
    string MapId,
    string ModeId,
    string Stage,
    bool StartedMidMatch,
    DateTimeOffset UpdatedAt,
    LiveMetric<int> CurrentRound,
    LiveRoundPhase RoundPhase,
    LiveTeamSide CurrentSide,
    LiveMetric<(int Allies, int Enemies)> Score,
    LiveMetric<int> Kills,
    LiveMetric<int> Deaths,
    LiveMetric<int> Assists,
    LiveMetric<double> KdRatio,
    LiveMetric<double> KdaRatio,
    LiveMetric<int> KillDiff,
    LiveMetric<double> Acs,
    LiveMetric<double> Adr,
    LiveMetric<double> KastPercent,
    LiveMetric<double> HeadshotPercent,
    LiveMetric<double> HeadshotKillPercent,
    LiveMetric<int> DamageDealt,
    LiveMetric<int> DamageReceived,
    LiveMetric<int> FirstKills,
    LiveMetric<int> FirstDeaths,
    LiveMetric<int> MultiKills,
    LiveMetric<(int Won, int Lost)> AttackRecord,
    LiveMetric<(int Won, int Lost)> DefenseRecord,
    IReadOnlyList<OpponentDuelStat> Opponents,
    IReadOnlyList<LiveKillTimelineEntry> KillTimeline,
    IReadOnlyList<LiveWeaponStat> Weapons,
    IReadOnlyList<LiveRoundStat> Rounds,
    LiveDataStatus OverallStatus)
{
    public static LiveMatchSnapshot Empty { get; } = new(
        MatchId: "",
        MapId: "",
        ModeId: "",
        Stage: "idle",
        StartedMidMatch: false,
        UpdatedAt: DateTimeOffset.UtcNow,
        CurrentRound: LiveMetric<int>.Unavailable(),
        RoundPhase: LiveRoundPhase.Unknown,
        CurrentSide: LiveTeamSide.Unknown,
        Score: LiveMetric<(int, int)>.Unavailable(),
        Kills: LiveMetric<int>.Unavailable(),
        Deaths: LiveMetric<int>.Unavailable(),
        Assists: LiveMetric<int>.Unavailable(),
        KdRatio: LiveMetric<double>.Unavailable(),
        KdaRatio: LiveMetric<double>.Unavailable(),
        KillDiff: LiveMetric<int>.Unavailable(),
        Acs: LiveMetric<double>.Unavailable(),
        Adr: LiveMetric<double>.Unavailable(),
        KastPercent: LiveMetric<double>.Unavailable(),
        HeadshotPercent: LiveMetric<double>.Unavailable(),
        HeadshotKillPercent: LiveMetric<double>.Unavailable(),
        DamageDealt: LiveMetric<int>.Unavailable(),
        DamageReceived: LiveMetric<int>.Unavailable(),
        FirstKills: LiveMetric<int>.Unavailable(),
        FirstDeaths: LiveMetric<int>.Unavailable(),
        MultiKills: LiveMetric<int>.Unavailable(),
        AttackRecord: LiveMetric<(int, int)>.Unavailable(),
        DefenseRecord: LiveMetric<(int, int)>.Unavailable(),
        Opponents: [],
        KillTimeline: [],
        Weapons: [],
        Rounds: [],
        OverallStatus: LiveDataStatus.Unavailable);
}

internal interface ILiveEventProvider : IDisposable
{
    string Name { get; }
    LiveEventSource Source { get; }
    void Start(Action<LiveEngineEvent> emit);
    void Stop();
}

// Maps VALORANT internal pawn/codename identifiers in ShooterGame.log to canonical agent display names.
internal static class PawnAgentCatalog
{
    private static readonly Dictionary<string, string> CodeToName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Wushu"] = "ジェット",
        ["Phoenix"] = "フェニックス",
        ["Thorne"] = "セージ",
        ["Hunter"] = "ソーヴァ",
        ["Sarge"] = "ブリムストーン",
        ["Pandemic"] = "ヴァイパー",
        ["Wraith"] = "オーメン",
        ["Gumshoe"] = "サイファー",
        ["Clay"] = "レイズ",
        ["Breach"] = "ブリーチ",
        ["Vampire"] = "レイナ",
        ["Killjoy"] = "キルジョイ",
        ["Guide"] = "スカイ",
        ["Stealth"] = "ヨル",
        ["Rift"] = "アストラ",
        ["Paprika"] = "アストラ",
        ["Grenadier"] = "KAY/O",
        ["Deadeye"] = "チェンバー",
        ["Sprinter"] = "ネオン",
        ["BountyHunter"] = "フェイド",
        ["Mage"] = "ハーバー",
        ["Aggrobot"] = "ゲッコー",
        ["Cable"] = "デッドロック",
        ["Cashew"] = "アイソ",
        ["Smonk"] = "クローヴ",
        ["Sequoia"] = "ヴァイス",
        ["Nox"] = "テホ",
        ["Glass"] = "ウェイレイ",
    };

    public static string? ResolveAgentName(string? actorOrCode)
    {
        if (string.IsNullOrWhiteSpace(actorOrCode)) return null;
        var token = actorOrCode.Trim();
        foreach (var prefix in new[] { "GameObject_", "Pawn_", "Ability_", "Buff_" })
            if (token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                token = token[prefix.Length..];
        var underscore = token.IndexOf('_');
        var code = underscore > 0 ? token[..underscore] : token;
        return CodeToName.TryGetValue(code, out var name) ? name : null;
    }
}

// Incremental diff parser for %LOCALAPPDATA%\VALORANT\Saved\Logs\ShooterGame.log.
// Never re-reads the entire file; tracks byte offset and handles log rotation, truncation, and game restarts.
internal sealed class ShooterLogProvider : ILiveEventProvider
{
    private static readonly Regex TimestampRegex = new(@"^\[(?<ts>\d{4}\.\d{2}\.\d{2}-\d{2}\.\d{2}\.\d{2}:\d{3})\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LoopStateRegex = new(@"LogPlatformSessionManager:\s+Loopstate changed from\s+(?<from>[A-Za-z0-9_]+)\s+to\s+(?<to>[A-Za-z0-9_]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GameFlowRegex = new(@"LogGameFlowStateManager:.*Broadcasting state changed to\s+(?<state>[A-Za-z0-9_]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VoiceRoomRegex = new(@"LogRNetVoiceManager:\s+Joining Team Voice Room\s+(?<match>[0-9a-fA-F-]{36})-(?<team>tm\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MapLoadRegex = new(@"LogMapLoadModel:\s+Update:\s+\[Map Name:\s+(?<map>[A-Za-z0-9_]+)\s+\|", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PawnRestartRegex = new(@"LogPlayerController:.*ClientRestart_Implementation\('(?<pawn>[A-Za-z0-9_]+)_PC_C_\d+'\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GameplayStartedRegex = new(@"LogShooterGameState:\s+Warning:\s+Gameplay started at local time\s+(?<local>[0-9.]+)\s+\(server time\s+(?<server>[0-9.]+)\)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RoundEndedRegex = new(@"LogShooterGameState:\s+Warning:\s+AShooterGameState::OnRoundEnded for round '(?<round>\d+)'", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AbilityEffectRegex = new(@"LogAbilitySystem:\s+Warning:\s+InternalOnActiveGameplayEffectAdded\s+(?<actor>\S+)\s+(?<effect>\S+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string logPath;
    private readonly int initialTailBytes;
    private readonly object gate = new();
    private FileSystemWatcher? watcher;
    private System.Threading.Timer? pollTimer;
    private Action<LiveEngineEvent>? sink;
    private long fileOffset = -1;
    private string currentMatchId = "";
    private string currentMap = "";
    private int currentRound = 1;
    private string localTeamTag = "";
    private bool running;
    private bool initialReadDone;
    private DateTimeOffset lastOwnerDeadHintAt = DateTimeOffset.MinValue;
    private string lastOwnerDeadAgent = "";

    public ShooterLogProvider(string? customLogPath = null, int initialTailBytes = 256 * 1024)
    {
        logPath = customLogPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VALORANT", "Saved", "Logs", "ShooterGame.log");
        this.initialTailBytes = Math.Max(4096, initialTailBytes);
    }

    public string Name => "ShooterGame.log Incremental Provider";
    public LiveEventSource Source => LiveEventSource.ShooterLog;

    public void Start(Action<LiveEngineEvent> emit)
    {
        lock (gate)
        {
            if (running) return;
            running = true;
            sink = emit;
            fileOffset = -1;
            initialReadDone = false;
        }
        TrySetupWatcher();
        ReadIncremental();
        pollTimer = new System.Threading.Timer(_ => ReadIncremental(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));
    }

    public void Stop()
    {
        lock (gate)
        {
            running = false;
            sink = null;
            pollTimer?.Dispose();
            pollTimer = null;
            watcher?.Dispose();
            watcher = null;
        }
    }

    private void TrySetupWatcher()
    {
        try
        {
            var dir = Path.GetDirectoryName(logPath);
            var file = Path.GetFileName(logPath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file) || !Directory.Exists(dir)) return;
            var fsw = new FileSystemWatcher(dir, file)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            fsw.Changed += (_, _) => ReadIncremental();
            fsw.Created += (_, _) => { lock (gate) { fileOffset = 0; } ReadIncremental(); };
            fsw.Renamed += (_, _) => { lock (gate) { fileOffset = 0; } ReadIncremental(); };
            lock (gate)
            {
                if (!running) { fsw.Dispose(); return; }
                watcher?.Dispose();
                watcher = fsw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    internal void ReadIncremental()
    {
        Action<LiveEngineEvent>? emit;
        lock (gate)
        {
            if (!running || sink is null) return;
            emit = sink;
        }

        try
        {
            var info = new FileInfo(logPath);
            if (!info.Exists)
            {
                lock (gate) { fileOffset = -1; }
                return;
            }

            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            long startOffset;
            var isInitialTail = false;
            lock (gate)
            {
                if (fileOffset < 0)
                {
                    // First attach: read only the tail chunk to avoid scanning multi-megabyte historical logs.
                    startOffset = Math.Max(0, length - initialTailBytes);
                    isInitialTail = !initialReadDone && startOffset > 0;
                    initialReadDone = true;
                }
                else if (length < fileOffset)
                {
                    // File was truncated or rotated on VALORANT restart.
                    startOffset = 0;
                    currentRound = 1;
                }
                else if (length == fileOffset)
                {
                    return;
                }
                else
                {
                    startOffset = fileOffset;
                }
            }

            stream.Seek(startOffset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            if (isInitialTail)
            {
                // Discard partial first line when seeking into the middle of the file.
                _ = reader.ReadLine();
            }

            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                ParseLine(line, emit, isInitialTail);
            }

            lock (gate)
            {
                fileOffset = stream.Position;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    internal void ParseLine(string line, Action<LiveEngineEvent> emit, bool fromInitialTail = false)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        // Quick pre-filter before running regexes to keep CPU near 0%.
        if (!line.Contains("LogPlatformSessionManager:", StringComparison.Ordinal) &&
            !line.Contains("LogGameFlowStateManager:", StringComparison.Ordinal) &&
            !line.Contains("LogRNetVoiceManager:", StringComparison.Ordinal) &&
            !line.Contains("LogMapLoadModel:", StringComparison.Ordinal) &&
            !line.Contains("LogPlayerController:", StringComparison.Ordinal) &&
            !line.Contains("LogShooterGameState:", StringComparison.Ordinal) &&
            !line.Contains("LogAbilitySystem:", StringComparison.Ordinal))
        {
            return;
        }

        var timestamp = ParseTimestamp(line);

        var voiceMatch = VoiceRoomRegex.Match(line);
        if (voiceMatch.Success)
        {
            currentMatchId = voiceMatch.Groups["match"].Value.ToLowerInvariant();
            localTeamTag = voiceMatch.Groups["team"].Value.ToLowerInvariant();
            emit(NewEvent(timestamp, currentRound, LiveEventType.MatchStarted, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
            {
                TeamId = localTeamTag == "tm1" ? "Blue" : localTeamTag == "tm2" ? "Red" : localTeamTag,
                MapId = currentMap,
                StartedMidMatch = fromInitialTail
            }));
            return;
        }

        var loopMatch = LoopStateRegex.Match(line);
        if (loopMatch.Success)
        {
            var toState = loopMatch.Groups["to"].Value.ToUpperInvariant();
            if (toState == "PREGAME") currentRound = 1;
            emit(NewEvent(timestamp, currentRound, LiveEventType.LoopStateChanged, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
            {
                LoopState = toState,
                MapId = currentMap,
                StartedMidMatch = fromInitialTail && toState == "INGAME"
            }));
            if (toState == "MENUS")
            {
                emit(NewEvent(timestamp, currentRound, LiveEventType.MatchEnded, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    LoopState = toState,
                    MapId = currentMap
                }));
            }
            return;
        }

        var flowMatch = GameFlowRegex.Match(line);
        if (flowMatch.Success)
        {
            var flow = flowMatch.Groups["state"].Value;
            if (flow.Equals("MainMenu", StringComparison.OrdinalIgnoreCase))
            {
                emit(NewEvent(timestamp, currentRound, LiveEventType.LoopStateChanged, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    LoopState = "MENUS",
                    MapId = currentMap
                }));
            }
            else if (flow.Equals("InGame", StringComparison.OrdinalIgnoreCase))
            {
                emit(NewEvent(timestamp, currentRound, LiveEventType.LoopStateChanged, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    LoopState = "INGAME",
                    MapId = currentMap,
                    StartedMidMatch = fromInitialTail
                }));
            }
            return;
        }

        var mapMatch = MapLoadRegex.Match(line);
        if (mapMatch.Success)
        {
            var rawMap = mapMatch.Groups["map"].Value;
            if (!rawMap.Equals("Init", StringComparison.OrdinalIgnoreCase) &&
                !rawMap.Equals("MainMenuV2", StringComparison.OrdinalIgnoreCase) &&
                !rawMap.Equals("CharacterSelectPersistentLevel", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(currentMap, rawMap, StringComparison.OrdinalIgnoreCase))
            {
                currentMap = rawMap;
                emit(NewEvent(timestamp, currentRound, LiveEventType.MatchStarted, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    MapId = currentMap,
                    StartedMidMatch = fromInitialTail
                }));
            }
            return;
        }

        var roundEndMatch = RoundEndedRegex.Match(line);
        if (roundEndMatch.Success && int.TryParse(roundEndMatch.Groups["round"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var zeroBasedRound))
        {
            var finishedRound = zeroBasedRound + 1;
            currentRound = finishedRound + 1;
            emit(NewEvent(timestamp, finishedRound, LiveEventType.RoundEnded, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
            {
                RoundPhase = LiveRoundPhase.RoundEnd
            }));
            return;
        }

        var gameplayMatch = GameplayStartedRegex.Match(line);
        if (gameplayMatch.Success &&
            double.TryParse(gameplayMatch.Groups["server"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serverSeconds))
        {
            var phase = serverSeconds < 5.0 ? LiveRoundPhase.Buy : LiveRoundPhase.Combat;
            emit(NewEvent(timestamp, currentRound, LiveEventType.RoundPhaseChanged, 1.0, LiveDataStatus.Confirmed, new LiveEventPayload
            {
                RoundPhase = phase
            }));
            return;
        }

        var pawnMatch = PawnRestartRegex.Match(line);
        if (pawnMatch.Success)
        {
            var agentName = PawnAgentCatalog.ResolveAgentName(pawnMatch.Groups["pawn"].Value);
            if (!string.IsNullOrEmpty(agentName))
            {
                emit(NewEvent(timestamp, currentRound, LiveEventType.RosterUpdated, 0.95, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    KillerAgent = agentName
                }));
            }
            return;
        }

        var abilityMatch = AbilityEffectRegex.Match(line);
        if (abilityMatch.Success)
        {
            var actor = abilityMatch.Groups["actor"].Value;
            var effect = abilityMatch.Groups["effect"].Value;
            if (effect.Equals("BombInteractionBuff_C", StringComparison.OrdinalIgnoreCase))
            {
                var agent = PawnAgentCatalog.ResolveAgentName(actor) ?? "";
                emit(NewEvent(timestamp, currentRound, LiveEventType.SpikeInteraction, 0.9, LiveDataStatus.Confirmed, new LiveEventPayload
                {
                    KillerAgent = agent,
                    SpikeAction = "SpikeInteraction"
                }));
            }
            else if (effect.Equals("Debuff_Disabled_OwnerDead_C", StringComparison.OrdinalIgnoreCase) ||
                     effect.Equals("Buff_Smonk_PostDeathAttributes_C", StringComparison.OrdinalIgnoreCase))
            {
                var deadAgent = PawnAgentCatalog.ResolveAgentName(actor);
                if (!string.IsNullOrEmpty(deadAgent))
                {
                    // Multiple ability objects on the same agent receive OwnerDead in the same frame; coalesce within 2s.
                    if (!string.Equals(deadAgent, lastOwnerDeadAgent, StringComparison.OrdinalIgnoreCase) ||
                        (timestamp - lastOwnerDeadHintAt).TotalSeconds >= 2.0)
                    {
                        lastOwnerDeadAgent = deadAgent;
                        lastOwnerDeadHintAt = timestamp;
                        emit(NewEvent(timestamp, currentRound, LiveEventType.AgentDeathHint, 0.65, LiveDataStatus.Estimated, new LiveEventPayload
                        {
                            VictimAgent = deadAgent
                        }));
                    }
                }
            }
        }
    }

    private static DateTimeOffset ParseTimestamp(string line)
    {
        var m = TimestampRegex.Match(line);
        if (m.Success && DateTime.TryParseExact(
            m.Groups["ts"].Value,
            "yyyy.MM.dd-HH.mm.ss:fff",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var utc))
        {
            return new DateTimeOffset(utc, TimeSpan.Zero);
        }
        return DateTimeOffset.UtcNow;
    }

    private LiveEngineEvent NewEvent(DateTimeOffset timestamp, int? round, LiveEventType type, double confidence, LiveDataStatus status, LiveEventPayload payload) =>
        new(
            EventId: $"{Source}:{type}:{timestamp.ToUnixTimeMilliseconds()}:{round ?? 0}",
            MatchId: currentMatchId,
            Timestamp: timestamp,
            Round: round,
            EventType: type,
            Source: Source,
            Confidence: confidence,
            DataStatus: status,
            Payload: payload);

    public void Dispose() => Stop();
}

// Lightweight differential ROI screen recognition engine.
// Monitors only the top-right killfeed ROI (and scoreboard/combat report when visible) during active matches.
// Reuses pixel buffers, uses SIMD frame difference, and never writes images to disk.
internal sealed class LightweightScreenRecognitionProvider : ILiveEventProvider
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref Point point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private readonly object gate = new();
    private System.Threading.Timer? captureTimer;
    private Action<LiveEngineEvent>? sink;
    private byte[] previousKillfeedBytes = [];
    private byte[] currentKillfeedBytes = [];
    private Bitmap? reusableKillfeedBitmap;
    private bool running;
    private bool activeMatch;
    private string currentMatchId = "";
    private int currentRound = 1;
    private int targetFps = 5;
    private long framesCaptured;
    private long framesDiffPassed;
    private DateTimeOffset lastRateWindow = DateTimeOffset.UtcNow;
    private long framesInWindow;
    private double measuredFps;
    private uint lastBannerHash;
    private DateTimeOffset lastKillBannerAt = DateTimeOffset.MinValue;
    // Calibration samples (opt-in, local only): killfeed crops when they change and a periodic full game frame, so the
    // recogniser can be tuned against the real killfeed at the player's resolution.
    private string? sampleDirectory;
    private int roiSamplesSaved, screenSamplesSaved;
    private DateTimeOffset lastRoiSampleAt = DateTimeOffset.MinValue, lastScreenSampleAt = DateTimeOffset.MinValue;
    // Team Deathmatch produces a killfeed change every second or two for nine minutes, so the crop cap leaves room for
    // a whole match (about 1 MB per 10 crops at 1440p).
    private const int MaxRoiSamples = 1200, MaxScreenSamples = 60;

    public string? SampleDirectory { get { lock (gate) return sampleDirectory; } }

    // What the recogniser is doing, for the Engine tab: frames read, frames whose killfeed changed, frames that came
    // back black (exclusive fullscreen cannot be captured) and why the last tick did not read the screen.
    private long blackFrames;
    private string lastSkipReason = "未開始";
    private string? lastCaptureError;
    public (long Captured, long Changed, long Black, string State, string? Error) Diagnostics
    {
        get { lock (gate) return (framesCaptured, framesDiffPassed, blackFrames, lastSkipReason, lastCaptureError); }
    }

    public void SetSampleDirectory(string? directory)
    {
        lock (gate)
        {
            sampleDirectory = directory;
            roiSamplesSaved = screenSamplesSaved = 0;
            lastRoiSampleAt = lastScreenSampleAt = DateTimeOffset.MinValue;
        }
    }

    public string Name => "Lightweight ROI Recognition Provider";
    public LiveEventSource Source => LiveEventSource.ScreenRecognition;
    public double MeasuredFps => Volatile.Read(ref measuredFps);
    public bool IsCapturing => running && activeMatch && targetFps > 0;

    public void Configure(LivePerformanceMode mode, bool inActiveMatch, string matchId, int round, bool minimizedOrHighLoad)
    {
        lock (gate)
        {
            var previousActive = activeMatch;
            var previousFps = targetFps;
            activeMatch = inActiveMatch;
            if (!string.IsNullOrEmpty(matchId)) currentMatchId = matchId;
            if (round > 0) currentRound = round;
            targetFps = !inActiveMatch || mode == LivePerformanceMode.UltraLight ? 0
                : minimizedOrHighLoad ? 2
                : mode == LivePerformanceMode.Precision ? 8 : 5;
            // Configure runs after every engine update. Re-creating the timer each time restarted its first delay, so
            // with frequent updates it never fired; only reschedule when the capture rate actually changes.
            if (previousActive != activeMatch || previousFps != targetFps || captureTimer is null) RescheduleTimerLocked();
        }
    }

    public void Start(Action<LiveEngineEvent> emit)
    {
        lock (gate)
        {
            if (running) return;
            running = true;
            sink = emit;
            RescheduleTimerLocked();
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            running = false;
            sink = null;
            captureTimer?.Dispose();
            captureTimer = null;
            reusableKillfeedBitmap?.Dispose();
            reusableKillfeedBitmap = null;
            previousKillfeedBytes = [];
            currentKillfeedBytes = [];
            measuredFps = 0;
        }
    }

    private void RescheduleTimerLocked()
    {
        captureTimer?.Dispose();
        captureTimer = null;
        if (!running || !activeMatch || targetFps <= 0)
        {
            measuredFps = 0;
            lastSkipReason = !running ? "停止中" : !activeMatch ? "待機（試合中ではありません）" : "休止（Ultra Light モード）";
            return;
        }
        var intervalMs = Math.Clamp(1000 / targetFps, 120, 1000);
        captureTimer = new System.Threading.Timer(_ => CaptureTick(), null, intervalMs, intervalMs);
    }

    // Computes normalized top-right Killfeed ROI and center-right Combat Report ROI for any resolution/aspect ratio.
    public static (Rectangle KillfeedRoi, Rectangle CombatReportRoi) ComputeRois(Rectangle gameScreenBounds)
    {
        var w = Math.Max(320, gameScreenBounds.Width);
        var h = Math.Max(240, gameScreenBounds.Height);
        // Killfeed occupies top-right ~22% width, ~24% height inset from top-right HUD margin.
        var kfWidth = Math.Max(120, (int)Math.Round(w * 0.22));
        var kfHeight = Math.Max(72, (int)Math.Round(h * 0.22));
        var kfX = gameScreenBounds.Right - kfWidth - Math.Max(8, (int)Math.Round(w * 0.012));
        var kfY = gameScreenBounds.Top + Math.Max(8, (int)Math.Round(h * 0.07));
        var killfeed = new Rectangle(kfX, kfY, kfWidth, kfHeight);

        var crWidth = Math.Max(120, (int)Math.Round(w * 0.16));
        var crHeight = Math.Max(100, (int)Math.Round(h * 0.28));
        var crX = gameScreenBounds.Right - crWidth - Math.Max(8, (int)Math.Round(w * 0.015));
        var crY = gameScreenBounds.Top + (int)Math.Round(h * 0.36);
        var combatReport = new Rectangle(crX, crY, crWidth, crHeight);
        return (killfeed, combatReport);
    }

    // SIMD-accelerated mean absolute pixel difference (0.0 .. 1.0) between two BGRA buffers.
    public static double ComputeFrameDifference(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current)
    {
        if (previous.Length == 0 || previous.Length != current.Length) return 1.0;
        long totalDiff = 0;
        var i = 0;
        var length = previous.Length;
        if (Vector.IsHardwareAccelerated && length >= Vector<byte>.Count)
        {
            var step = Vector<byte>.Count;
            for (; i <= length - step; i += step)
            {
                var v1 = new Vector<byte>(previous.Slice(i, step));
                var v2 = new Vector<byte>(current.Slice(i, step));
                var max = Vector.Max(v1, v2);
                var min = Vector.Min(v1, v2);
                var diff = max - min;
                for (var j = 0; j < step; j++) totalDiff += diff[j];
            }
        }
        for (; i < length; i++)
        {
            totalDiff += Math.Abs(previous[i] - current[i]);
        }
        return totalDiff / (length * 255.0);
    }

    private void CaptureTick()
    {
        Action<LiveEngineEvent>? emit;
        string matchId;
        int round;
        lock (gate)
        {
            if (!running || !activeMatch || targetFps <= 0 || sink is null) return;
            emit = sink;
            matchId = currentMatchId;
            round = currentRound;
        }

        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsValorantForeground(fg, out var screenBounds))
            {
                lock (gate) lastSkipReason = "待機（VALORANT が前面にありません）";
                return;
            }
            var (killfeedRoi, _) = ComputeRois(screenBounds);
            Bitmap? roiSample = null;
            string? sampleDir = null;
            var saveScreen = false;
            try
            {
            lock (gate)
            {
                if (!running) return;
                if (reusableKillfeedBitmap is null || reusableKillfeedBitmap.Width != killfeedRoi.Width || reusableKillfeedBitmap.Height != killfeedRoi.Height)
                {
                    reusableKillfeedBitmap?.Dispose();
                    reusableKillfeedBitmap = new Bitmap(killfeedRoi.Width, killfeedRoi.Height, PixelFormat.Format32bppArgb);
                }
                using (var g = Graphics.FromImage(reusableKillfeedBitmap))
                {
                    g.CopyFromScreen(killfeedRoi.Location, Point.Empty, killfeedRoi.Size, CopyPixelOperation.SourceCopy);
                }

                var byteCount = killfeedRoi.Width * killfeedRoi.Height * 4;
                if (currentKillfeedBytes.Length != byteCount) currentKillfeedBytes = new byte[byteCount];
                var data = reusableKillfeedBitmap.LockBits(new Rectangle(0, 0, killfeedRoi.Width, killfeedRoi.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    Marshal.Copy(data.Scan0, currentKillfeedBytes, 0, byteCount);
                }
                finally
                {
                    reusableKillfeedBitmap.UnlockBits(data);
                }

                framesCaptured++;
                framesInWindow++;
                // A black killfeed means the game cannot be captured (exclusive fullscreen); say so instead of failing silently.
                var bright = 0;
                for (var p = 0; p < byteCount; p += 64) if (currentKillfeedBytes[p] > 12 || currentKillfeedBytes[p + 1] > 12 || currentKillfeedBytes[p + 2] > 12) bright++;
                if (bright == 0) { blackFrames++; lastSkipReason = "画面が真っ黒（フルスクリーンでは取得できません）"; }
                else lastSkipReason = $"読み取り中（{killfeedRoi.Width}×{killfeedRoi.Height}）";
                var now = DateTimeOffset.UtcNow;
                var elapsed = (now - lastRateWindow).TotalSeconds;
                if (elapsed >= 1.0)
                {
                    measuredFps = framesInWindow / elapsed;
                    framesInWindow = 0;
                    lastRateWindow = now;
                }

                var diff = ComputeFrameDifference(previousKillfeedBytes, currentKillfeedBytes);
                if (previousKillfeedBytes.Length != byteCount)
                    previousKillfeedBytes = new byte[byteCount];
                Buffer.BlockCopy(currentKillfeedBytes, 0, previousKillfeedBytes, 0, byteCount);

                if (sampleDirectory is { } directory)
                {
                    sampleDir = directory;
                    if (screenSamplesSaved < MaxScreenSamples && (now - lastScreenSampleAt).TotalSeconds >= 20)
                    {
                        saveScreen = true; screenSamplesSaved++; lastScreenSampleAt = now;
                    }
                    if (diff >= 0.018 && roiSamplesSaved < MaxRoiSamples && (now - lastRoiSampleAt).TotalMilliseconds >= 400)
                    {
                        roiSample = (Bitmap)reusableKillfeedBitmap.Clone(); roiSamplesSaved++; lastRoiSampleAt = now;
                    }
                }

                // Early exit when killfeed ROI has not changed significantly (< 1.8% pixel delta).
                if (diff < 0.018) return;
                framesDiffPassed++;

                // Inspect top row of killfeed for self-kill / self-death highlight banner and headshot icon red/bright signature.
                if (TryDetectKillfeedRowSignature(currentKillfeedBytes, killfeedRoi.Width, killfeedRoi.Height, out var isLocalKill, out var isLocalDeath, out var isHeadshot, out var signatureHash))
                {
                    if (signatureHash == lastBannerHash && (now - lastKillBannerAt).TotalSeconds < 2.5) return;
                    lastBannerHash = signatureHash;
                    lastKillBannerAt = now;
                    emit(new LiveEngineEvent(
                        EventId: $"ScreenRecognition:KillFeed:{now.ToUnixTimeMilliseconds()}:{signatureHash:X8}",
                        MatchId: matchId,
                        Timestamp: now,
                        Round: round,
                        EventType: LiveEventType.KillFeed,
                        Source: Source,
                        Confidence: 0.72,
                        DataStatus: LiveDataStatus.Estimated,
                        Payload: new LiveEventPayload
                        {
                            KillerName = isLocalKill ? "SELF" : "Opponent",
                            VictimName = isLocalDeath ? "SELF" : "Opponent",
                            IsHeadshot = isHeadshot,
                            Weapon = ""
                        }));
                }
            }
            }
            finally
            {
                // Samples are written outside the lock so disk I/O never holds up Configure or the next frame.
                if (sampleDir is not null) SaveSamples(sampleDir, roiSample, saveScreen ? screenBounds : Rectangle.Empty, killfeedRoi);
                roiSample?.Dispose();
            }
        }
        catch (Exception ex)
        {
            // Never let a screen capture or Win32 error interrupt the application, but keep the reason for the Engine tab.
            lock (gate) lastCaptureError = $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static void SaveSamples(string directory, Bitmap? roi, Rectangle screen, Rectangle killfeedRoi)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var stamp = DateTime.Now.ToString("HHmmss-fff", CultureInfo.InvariantCulture);
            var info = Path.Combine(directory, "info.txt");
            if (!File.Exists(info))
                File.WriteAllText(info, $"game={screen}\nkillfeedRoi={killfeedRoi}\ncreated={DateTime.Now:O}\n");
            roi?.Save(Path.Combine(directory, $"killfeed-{stamp}.png"), ImageFormat.Png);
            if (screen.Width > 0 && screen.Height > 0)
            {
                using var frame = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(frame)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size, CopyPixelOperation.SourceCopy);
                var jpeg = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
                if (jpeg is null) frame.Save(Path.Combine(directory, $"screen-{stamp}.png"), ImageFormat.Png);
                else
                {
                    using var parameters = new EncoderParameters(1);
                    parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                    frame.Save(Path.Combine(directory, $"screen-{stamp}.jpg"), jpeg, parameters);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException or ArgumentException) { }
    }

    private static bool IsValorantForeground(IntPtr hwnd, out Rectangle screenBounds)
    {
        screenBounds = Rectangle.Empty;
        var sb = new StringBuilder(64);
        if (GetWindowText(hwnd, sb, sb.Capacity) <= 0) return false;
        var title = sb.ToString();
        if (!title.Contains("VALORANT", StringComparison.OrdinalIgnoreCase)) return false;
        if (!GetClientRect(hwnd, out var rc)) return false;
        var width = rc.Right - rc.Left;
        var height = rc.Bottom - rc.Top;
        if (width < 640 || height < 480) return false;
        var topLeft = new Point(rc.Left, rc.Top);
        if (!ClientToScreen(hwnd, ref topLeft)) return false;
        screenBounds = new Rectangle(topLeft.X, topLeft.Y, width, height);
        return true;
    }

    // Detects a VALORANT killfeed banner row with self-highlight border/gold accent and mid-right headshot glyph.
    internal static bool TryDetectKillfeedRowSignature(ReadOnlySpan<byte> bgra, int width, int height,
        out bool isLocalKill, out bool isLocalDeath, out bool isHeadshot, out uint signatureHash)
    {
        isLocalKill = false;
        isLocalDeath = false;
        isHeadshot = false;
        signatureHash = 2166136261u;
        if (width < 60 || height < 24 || bgra.Length < width * height * 4) return false;

        var rowEnd = Math.Min(height, Math.Max(22, height / 4));
        var allyAccentPixels = 0;
        var enemyAccentPixels = 0;
        var selfGoldHighlightPixels = 0;
        var headshotIconBrightPixels = 0;
        var totalSamples = 0;

        for (var y = 2; y < rowEnd; y += 2)
        {
            for (var x = 4; x < width - 4; x += 2)
            {
                var idx = (y * width + x) * 4;
                var b = bgra[idx];
                var g = bgra[idx + 1];
                var r = bgra[idx + 2];
                totalSamples++;

                if (x < width / 2)
                {
                    // Left half (killer pill): teal/green/blue ally tint vs gold self highlight
                    if (g > 165 && b > 140 && r < 130) allyAccentPixels++;
                    if (r > 210 && g > 180 && b < 110) selfGoldHighlightPixels++;
                }
                else
                {
                    // Right half (victim pill + weapon/HS icons)
                    if (r > 185 && g < 100 && b < 110) enemyAccentPixels++;
                    if (x > width * 55 / 100 && x < width * 75 / 100 && r > 220 && g > 70 && g < 160 && b < 100)
                        headshotIconBrightPixels++;
                }
                signatureHash = (signatureHash ^ (uint)((r >> 4) | ((g >> 4) << 4) | ((b >> 4) << 8))) * 16777619u;
            }
        }

        if (totalSamples == 0) return false;
        var hasBannerContrast = (allyAccentPixels + enemyAccentPixels) >= Math.Max(18, totalSamples / 14);
        if (!hasBannerContrast || selfGoldHighlightPixels < Math.Max(6, totalSamples / 45)) return false;

        isLocalKill = allyAccentPixels >= enemyAccentPixels / 2;
        isLocalDeath = !isLocalKill;
        isHeadshot = headshotIconBrightPixels >= Math.Max(4, totalSamples / 60);
        return true;
    }

    public void Dispose() => Stop();
}

// Deterministic mock provider for automated tests and offline simulation.
internal sealed class MockLiveEventProvider : ILiveEventProvider
{
    private Action<LiveEngineEvent>? sink;
    public string Name => "Mock Live Provider";
    public LiveEventSource Source => LiveEventSource.Mock;

    public void Start(Action<LiveEngineEvent> emit) => sink = emit;
    public void Stop() => sink = null;
    public void Emit(LiveEngineEvent evt) => sink?.Invoke(evt);
    public void Dispose() => Stop();
}

// Normalizes and deduplicates events across ShooterLog, ClientWebSocket, ClientApi, ScreenRecognition, and PostMatchApi.
internal sealed class LiveEventDeduplicator
{
    private static readonly TimeSpan KillDedupWindow = TimeSpan.FromSeconds(4);
    private readonly HashSet<string> seenEventIds = new(StringComparer.Ordinal);
    private readonly List<(DateTimeOffset Timestamp, int Round, string Killer, string Victim, string Weapon, LiveDataStatus Status)> recentKills = [];
    private int lastRoundEnded = -1;
    private (int Allies, int Enemies)? lastScore;
    private LiveRoundPhase lastPhase = LiveRoundPhase.Unknown;

    public long DeduplicatedCount { get; private set; }

    public void Reset()
    {
        seenEventIds.Clear();
        recentKills.Clear();
        lastRoundEnded = -1;
        lastScore = null;
        lastPhase = LiveRoundPhase.Unknown;
    }

    public bool ShouldAccept(LiveEngineEvent evt, out bool upgradesExistingKill)
    {
        upgradesExistingKill = false;
        if (!string.IsNullOrEmpty(evt.EventId) && !seenEventIds.Add(evt.EventId))
        {
            DeduplicatedCount++;
            return false;
        }

        switch (evt.EventType)
        {
            case LiveEventType.RoundEnded:
                if (evt.Round is int r)
                {
                    if (r == lastRoundEnded) { DeduplicatedCount++; return false; }
                    lastRoundEnded = r;
                }
                return true;

            case LiveEventType.ScoreUpdated:
                if (evt.Payload.AllyScore is int a && evt.Payload.EnemyScore is int e)
                {
                    if (lastScore == (a, e)) { DeduplicatedCount++; return false; }
                    lastScore = (a, e);
                }
                return true;

            case LiveEventType.RoundPhaseChanged:
                if (evt.Payload.RoundPhase is { } phase && phase == lastPhase)
                {
                    DeduplicatedCount++;
                    return false;
                }
                if (evt.Payload.RoundPhase is { } nextPhase) lastPhase = nextPhase;
                return true;

            case LiveEventType.KillFeed:
                var round = evt.Round ?? 0;
                var killer = NormalizeActorKey(evt.Payload.KillerSubject, evt.Payload.KillerName, evt.Payload.KillerAgent);
                var victim = NormalizeActorKey(evt.Payload.VictimSubject, evt.Payload.VictimName, evt.Payload.VictimAgent);
                var weapon = (evt.Payload.Weapon ?? "").Trim();

                recentKills.RemoveAll(k => Math.Abs((evt.Timestamp - k.Timestamp).TotalSeconds) > 30);
                for (var i = 0; i < recentKills.Count; i++)
                {
                    var existing = recentKills[i];
                    if (existing.Round == round &&
                        string.Equals(existing.Killer, killer, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.Victim, victim, StringComparison.OrdinalIgnoreCase) &&
                        Math.Abs((evt.Timestamp - existing.Timestamp).TotalSeconds) <= KillDedupWindow.TotalSeconds)
                    {
                        if (evt.DataStatus > existing.Status)
                        {
                            recentKills[i] = (evt.Timestamp, round, killer, victim, weapon.Length > 0 ? weapon : existing.Weapon, evt.DataStatus);
                            upgradesExistingKill = true;
                            return true;
                        }
                        DeduplicatedCount++;
                        return false;
                    }
                }
                recentKills.Add((evt.Timestamp, round, killer, victim, weapon, evt.DataStatus));
                return true;

            default:
                return true;
        }
    }

    private static string NormalizeActorKey(string? subject, string? name, string? agent)
    {
        if (!string.IsNullOrWhiteSpace(subject)) return subject.Trim();
        if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        return (agent ?? "").Trim();
    }
}

// Aggregates real-time and post-match events into accurate, status-tagged statistics.
// Strictly separates HeadshotPercent (head hits / total hits) from HeadshotKillPercent (HS kills / total kills).
internal sealed class LiveStatisticsEngine
{
    private sealed class MutableRound
    {
        public int RoundNumber;
        public LiveTeamSide Side = LiveTeamSide.Unknown;
        public MatchOutcome Outcome = MatchOutcome.Unknown;
        public int Kills;
        public int Deaths;
        public int Assists;
        public int? DamageDealt;
        public int? DamageReceived;
        public bool FirstKill;
        public bool FirstDeath;
        public bool FirstBloodDecided;
        public bool SpikeInteraction;
        public LiveDataStatus Status = LiveDataStatus.Unavailable;
    }

    private sealed class MutableOpponent
    {
        public string Key = "";
        public string PlayerId = "";
        public string Name = "";
        public string AgentName = "";
        public string AgentId = "";
        public int KillsAgainst;
        public int DeathsAgainst;
        public int? DamageDealt;
        public int? DamageReceived;
        public readonly Dictionary<string, int> WeaponKills = new(StringComparer.OrdinalIgnoreCase);
        public LiveDataStatus Status = LiveDataStatus.Estimated;
    }

    private sealed class MutableWeapon
    {
        public string Weapon = "";
        public int Kills;
        public int Deaths;
        public int HeadshotKills;
        public int? DamageDealt;
        public LiveDataStatus Status = LiveDataStatus.Estimated;
    }

    private string matchId = "";
    private bool matchIdConfirmed;
    private string mapId = "";
    private string modeId = "";
    private string stage = "idle";
    private string localSubject = "";
    private string localName = "SELF";
    private string localAgent = "";
    private string localTeam = "";
    private bool startedMidMatch;
    private int currentRound = 1;
    private LiveRoundPhase roundPhase = LiveRoundPhase.Unknown;
    private (int Allies, int Enemies)? score;
    private LiveEventSource scoreSource = LiveEventSource.None;

    private int? explicitKills;
    private int? explicitDeaths;
    private int? explicitAssists;
    private int? explicitCombatScore;
    private DateTimeOffset? scoreboardTimestamp;
    private LiveDataStatus kdaStatus = LiveDataStatus.Unavailable;
    private LiveEventSource kdaSource = LiveEventSource.None;

    // Hit-based headshot stats (only from CombatReport or PostMatchApi - NEVER from killfeed!)
    private int? headHits;
    private int? bodyHits;
    private int? legHits;
    private LiveDataStatus hitStatsStatus = LiveDataStatus.Unavailable;
    private LiveEventSource hitStatsSource = LiveEventSource.None;

    private int? totalDamageDealt;
    private int? totalDamageReceived;
    private LiveDataStatus damageStatus = LiveDataStatus.Unavailable;

    private double? confirmedAcs;
    private double? confirmedAdr;
    private double? confirmedKast;

    private readonly SortedDictionary<int, MutableRound> rounds = [];
    private readonly Dictionary<string, MutableOpponent> opponents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MutableWeapon> weapons = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LiveKillTimelineEntry> killTimeline = [];

    public void SetLocalIdentity(string subject, string name, string agent = "", string team = "")
    {
        if (!string.IsNullOrWhiteSpace(subject)) localSubject = subject;
        if (!string.IsNullOrWhiteSpace(name)) localName = name;
        if (!string.IsNullOrWhiteSpace(agent)) localAgent = agent;
        if (!string.IsNullOrWhiteSpace(team)) localTeam = team;
    }

    public void Reset()
    {
        matchId = "";
        matchIdConfirmed = false;
        mapId = "";
        modeId = "";
        stage = "idle";
        startedMidMatch = false;
        currentRound = 1;
        roundPhase = LiveRoundPhase.Unknown;
        score = null;
        scoreSource = LiveEventSource.None;
        explicitKills = explicitDeaths = explicitAssists = explicitCombatScore = null;
        scoreboardTimestamp = null;
        kdaStatus = LiveDataStatus.Unavailable;
        kdaSource = LiveEventSource.None;
        headHits = bodyHits = legHits = null;
        hitStatsStatus = LiveDataStatus.Unavailable;
        hitStatsSource = LiveEventSource.None;
        totalDamageDealt = totalDamageReceived = null;
        damageStatus = LiveDataStatus.Unavailable;
        confirmedAcs = confirmedAdr = confirmedKast = null;
        rounds.Clear();
        opponents.Clear();
        weapons.Clear();
        killTimeline.Clear();
    }

    public void RegisterRosterOpponents(IEnumerable<(string Subject, string Name, string AgentName, string AgentId, bool IsEnemy)> players)
    {
        foreach (var p in players)
        {
            if (!p.IsEnemy) continue;
            var key = !string.IsNullOrWhiteSpace(p.Subject) ? p.Subject : !string.IsNullOrWhiteSpace(p.AgentName) ? p.AgentName : p.Name;
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (!opponents.TryGetValue(key, out var opp))
            {
                opp = new MutableOpponent { Key = key, Status = LiveDataStatus.Confirmed };
                opponents[key] = opp;
            }
            if (!string.IsNullOrWhiteSpace(p.Subject)) opp.PlayerId = p.Subject;
            if (!string.IsNullOrWhiteSpace(p.Name)) opp.Name = p.Name;
            if (!string.IsNullOrWhiteSpace(p.AgentName)) opp.AgentName = p.AgentName;
            if (!string.IsNullOrWhiteSpace(p.AgentId)) opp.AgentId = p.AgentId;
        }
    }

    public void ApplyEvent(LiveEngineEvent evt, bool upgradesExistingKill = false)
    {
        if (!string.IsNullOrWhiteSpace(evt.MatchId))
        {
            // The Riot client decides which match this is. Other sources can carry a stale ID (the log provider keeps
            // the last voice-room ID it saw, which may belong to the previous match when SpikeSide starts mid-match);
            // letting them reset the session made it flip between two matches and lose everything it had counted.
            var authoritative = evt.Source is LiveEventSource.ClientApi or LiveEventSource.ClientWebSocket or LiveEventSource.PostMatchApi;
            var sameMatch = matchId.Equals(evt.MatchId, StringComparison.OrdinalIgnoreCase);
            if (!sameMatch && matchId.Length > 0 && matchIdConfirmed && !authoritative) return;
            if (!sameMatch && matchId.Length > 0) Reset();
            matchId = evt.MatchId;
            if (authoritative) matchIdConfirmed = true;
        }
        if (evt.Payload.StartedMidMatch == true) startedMidMatch = true;
        if (!string.IsNullOrWhiteSpace(evt.Payload.MapId)) mapId = evt.Payload.MapId!;
        if (!string.IsNullOrWhiteSpace(evt.Payload.ModeId)) modeId = evt.Payload.ModeId!;
        if (!string.IsNullOrWhiteSpace(evt.Payload.TeamId)) localTeam = evt.Payload.TeamId!;

        switch (evt.EventType)
        {
            case LiveEventType.LoopStateChanged:
                var loop = evt.Payload.LoopState ?? "";
                if (loop.Equals("PREGAME", StringComparison.OrdinalIgnoreCase)) stage = "pregame";
                else if (loop.Equals("INGAME", StringComparison.OrdinalIgnoreCase)) stage = "game";
                else if (loop.Equals("MENUS", StringComparison.OrdinalIgnoreCase) && stage == "pregame") Reset();
                break;

            case LiveEventType.MatchStarted:
                if (stage == "idle") stage = "game";
                break;

            case LiveEventType.MatchEnded:
                roundPhase = LiveRoundPhase.MatchEnd;
                break;

            case LiveEventType.RoundPhaseChanged:
                if (stage == "idle") stage = "game";
                if (evt.Round is int rpRound && rpRound > 0) currentRound = Math.Max(currentRound, rpRound);
                if (evt.Payload.RoundPhase is { } nextPhase) roundPhase = nextPhase;
                GetOrCreateRound(currentRound);
                break;

            case LiveEventType.RoundEnded:
                if (stage == "idle") stage = "game";
                var endedRoundNum = evt.Round ?? currentRound;
                var endedRound = GetOrCreateRound(endedRoundNum);
                if (endedRound.Status == LiveDataStatus.Unavailable) endedRound.Status = EffectiveStatus(evt.DataStatus);
                roundPhase = LiveRoundPhase.RoundEnd;
                currentRound = Math.Max(currentRound, endedRoundNum + 1);
                break;

            case LiveEventType.ScoreUpdated:
                if (stage == "idle") stage = "game";
                if (evt.Payload.AllyScore is int allyScore && evt.Payload.EnemyScore is int enemyScore)
                {
                    var prev = score ?? (Allies: 0, Enemies: 0);
                    score = (allyScore, enemyScore);
                    scoreSource = evt.Source;
                    var totalRoundsCompleted = allyScore + enemyScore;
                    currentRound = Math.Max(currentRound, totalRoundsCompleted + 1);
                    if (totalRoundsCompleted > 0 && totalRoundsCompleted == prev.Allies + prev.Enemies + 1)
                    {
                        var finishedRound = GetOrCreateRound(totalRoundsCompleted);
                        finishedRound.Outcome = allyScore > prev.Allies ? MatchOutcome.Win : MatchOutcome.Loss;
                        if (finishedRound.Status == LiveDataStatus.Unavailable) finishedRound.Status = EffectiveStatus(evt.DataStatus);
                    }
                }
                break;

            case LiveEventType.SpikeInteraction:
                if (stage == "idle") stage = "game";
                var spikeRound = GetOrCreateRound(evt.Round ?? currentRound);
                spikeRound.SpikeInteraction = true;
                break;

            case LiveEventType.KillFeed:
                if (stage == "idle") stage = "game";
                ApplyKillEvent(evt, upgradesExistingKill);
                break;

            case LiveEventType.ScoreboardSnapshot:
                if (stage == "idle") stage = "game";
                if ((scoreboardTimestamp is null || evt.Timestamp >= scoreboardTimestamp) &&
                    evt.Payload.Kills is int sbK && evt.Payload.Deaths is int sbD && evt.Payload.Assists is int sbA)
                {
                    scoreboardTimestamp = evt.Timestamp;
                    explicitKills = sbK;
                    explicitDeaths = sbD;
                    explicitAssists = sbA;
                    if (evt.Payload.CombatScore is int sbCs) explicitCombatScore = sbCs;
                    kdaStatus = EffectiveStatus(evt.DataStatus);
                    kdaSource = evt.Source;
                }
                break;

            case LiveEventType.CombatReport:
                if (stage == "idle") stage = "game";
                ApplyCombatReport(evt);
                break;
        }
    }

    private void ApplyKillEvent(LiveEngineEvent evt, bool upgradesExistingKill)
    {
        var roundNum = evt.Round is > 0 ? evt.Round.Value : currentRound;
        var round = GetOrCreateRound(roundNum);
        var isLocalKiller = IsLocalActor(evt.Payload.KillerSubject, evt.Payload.KillerName);
        var isLocalVictim = IsLocalActor(evt.Payload.VictimSubject, evt.Payload.VictimName);
        var isHeadshot = evt.Payload.IsHeadshot == true;
        var weaponName = string.IsNullOrWhiteSpace(evt.Payload.Weapon) ? "不明" : evt.Payload.Weapon!.Trim();
        var status = EffectiveStatus(evt.DataStatus);

        var isFirstInRound = !round.FirstBloodDecided;
        if (!upgradesExistingKill)
        {
            round.FirstBloodDecided = true;
            if (isLocalKiller)
            {
                round.Kills++;
                if (isFirstInRound) round.FirstKill = true;
                round.Status = PromoteStatus(round.Status, status);
            }
            if (isLocalVictim)
            {
                round.Deaths++;
                if (isFirstInRound) round.FirstDeath = true;
                round.Status = PromoteStatus(round.Status, status);
            }

            if (isLocalKiller || isLocalVictim)
            {
                var oppSubject = isLocalKiller ? (evt.Payload.VictimSubject ?? "") : (evt.Payload.KillerSubject ?? "");
                var oppName = isLocalKiller ? (evt.Payload.VictimName ?? "") : (evt.Payload.KillerName ?? "");
                var oppAgent = isLocalKiller ? (evt.Payload.VictimAgent ?? "") : (evt.Payload.KillerAgent ?? "");
                var opp = FindOrCreateOpponent(oppSubject, oppName, oppAgent, status);
                if (opp is not null)
                {
                    if (isLocalKiller)
                    {
                        opp.KillsAgainst++;
                        if (!weaponName.Equals("不明", StringComparison.Ordinal))
                            opp.WeaponKills[weaponName] = opp.WeaponKills.GetValueOrDefault(weaponName) + 1;
                    }
                    else
                    {
                        opp.DeathsAgainst++;
                    }
                    opp.Status = PromoteStatus(opp.Status, status);
                }

                var w = GetOrCreateWeapon(weaponName, status);
                if (isLocalKiller)
                {
                    w.Kills++;
                    if (isHeadshot) w.HeadshotKills++;
                }
                else
                {
                    w.Deaths++;
                }
                w.Status = PromoteStatus(w.Status, status);
            }
        }

        var entry = new LiveKillTimelineEntry(
            EventId: evt.EventId,
            Timestamp: evt.Timestamp,
            Round: roundNum,
            KillerId: evt.Payload.KillerSubject ?? "",
            KillerName: evt.Payload.KillerName ?? "",
            KillerAgent: evt.Payload.KillerAgent ?? "",
            VictimId: evt.Payload.VictimSubject ?? "",
            VictimName: evt.Payload.VictimName ?? "",
            VictimAgent: evt.Payload.VictimAgent ?? "",
            Weapon: weaponName,
            IsHeadshot: isHeadshot,
            IsFirstKill: isFirstInRound,
            IsLocalKiller: isLocalKiller,
            IsLocalVictim: isLocalVictim,
            Source: evt.Source,
            Confidence: evt.Confidence,
            Status: status);

        if (upgradesExistingKill)
        {
            var idx = killTimeline.FindLastIndex(k => k.Round == roundNum && k.IsLocalKiller == isLocalKiller && k.IsLocalVictim == isLocalVictim);
            if (idx >= 0) killTimeline[idx] = entry;
            else killTimeline.Add(entry);
        }
        else
        {
            killTimeline.Add(entry);
        }
    }

    private void ApplyCombatReport(LiveEngineEvent evt)
    {
        var roundNum = evt.Round is > 0 ? evt.Round.Value : currentRound;
        var round = GetOrCreateRound(roundNum);
        var status = EffectiveStatus(evt.DataStatus);

        if (evt.Payload.DamageDealt is int dealt && dealt >= 0)
        {
            round.DamageDealt = (round.DamageDealt ?? 0) + dealt;
            totalDamageDealt = (totalDamageDealt ?? 0) + dealt;
            damageStatus = PromoteStatus(damageStatus, status);
        }
        if (evt.Payload.DamageReceived is int received && received >= 0)
        {
            round.DamageReceived = (round.DamageReceived ?? 0) + received;
            totalDamageReceived = (totalDamageReceived ?? 0) + received;
            damageStatus = PromoteStatus(damageStatus, status);
        }
        if (evt.Payload.HeadHits is int h && evt.Payload.BodyHits is int b && evt.Payload.LegHits is int l && h >= 0 && b >= 0 && l >= 0)
        {
            headHits = (headHits ?? 0) + h;
            bodyHits = (bodyHits ?? 0) + b;
            legHits = (legHits ?? 0) + l;
            hitStatsStatus = PromoteStatus(hitStatsStatus, status);
            hitStatsSource = evt.Source;
        }
        if (!string.IsNullOrWhiteSpace(evt.Payload.TargetSubject) || !string.IsNullOrWhiteSpace(evt.Payload.TargetName) || !string.IsNullOrWhiteSpace(evt.Payload.TargetAgent))
        {
            var opp = FindOrCreateOpponent(evt.Payload.TargetSubject ?? "", evt.Payload.TargetName ?? "", evt.Payload.TargetAgent ?? "", status);
            if (opp is not null)
            {
                if (evt.Payload.DamageDealt is int dDealt) opp.DamageDealt = (opp.DamageDealt ?? 0) + dDealt;
                if (evt.Payload.DamageReceived is int dRecv) opp.DamageReceived = (opp.DamageReceived ?? 0) + dRecv;
            }
        }
        if (!string.IsNullOrWhiteSpace(evt.Payload.Weapon) && evt.Payload.DamageDealt is int wDealt)
        {
            var w = GetOrCreateWeapon(evt.Payload.Weapon!, status);
            w.DamageDealt = (w.DamageDealt ?? 0) + wDealt;
        }
    }

    // Promotes all match statistics to Confirmed once post-match match-details arrive from Riot API.
    public bool ApplyPostMatchAnalytics(MatchAnalytics analytics, string selfSubject, IReadOnlyList<Agent> agentCatalog)
    {
        if (string.IsNullOrWhiteSpace(selfSubject)) return false;
        if (matchId.Length > 0 && !analytics.Info.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return false;
        if (analytics.FindPlayer(selfSubject) is not { } selfStats) return false;

        matchId = analytics.Info.MatchId;
        if (analytics.Info.MapId.Length > 0) mapId = analytics.Info.MapId;
        if (analytics.Info.QueueId.Length > 0) modeId = analytics.Info.QueueId;
        stage = "final";
        roundPhase = LiveRoundPhase.MatchEnd;
        localSubject = selfSubject;
        localTeam = selfStats.TeamId;

        scoreboardTimestamp = null;
        explicitKills = selfStats.Kills;
        explicitDeaths = selfStats.Deaths;
        explicitAssists = selfStats.Assists;
        explicitCombatScore = selfStats.Score;
        kdaStatus = LiveDataStatus.Confirmed;
        kdaSource = LiveEventSource.PostMatchApi;

        // Team Deathmatch and Deathmatch have no rounds: per-round averages (and KAST below) would describe the whole
        // match as one round, e.g. an "ACS" of several thousand. Leave them unavailable there.
        var hasRounds = analytics.TotalRoundResults > 1;
        confirmedAcs = hasRounds ? selfStats.AverageCombatScore : null;
        confirmedAdr = hasRounds ? selfStats.AverageDamagePerRound : null;

        if (selfStats.HeadHits is int hh && selfStats.BodyHits is int bh && selfStats.LegHits is int lh)
        {
            headHits = hh;
            bodyHits = bh;
            legHits = lh;
            hitStatsStatus = LiveDataStatus.Confirmed;
            hitStatsSource = LiveEventSource.PostMatchApi;
        }
        if (selfStats.DamageDealt is int dd)
        {
            totalDamageDealt = dd;
            totalDamageReceived = selfStats.DamageReceived;
            damageStatus = LiveDataStatus.Confirmed;
        }

        var teamResult = analytics.Teams.FirstOrDefault(t => t.TeamId.Equals(selfStats.TeamId, StringComparison.OrdinalIgnoreCase));
        if (teamResult?.RoundsWon is int won && teamResult.RoundsLost is int lost)
        {
            score = (won, lost);
            scoreSource = LiveEventSource.PostMatchApi;
            currentRound = won + lost;
        }

        string ResolveAgent(string charId) =>
            agentCatalog.FirstOrDefault(a => a.Id.Equals(charId, StringComparison.OrdinalIgnoreCase))?.Name ?? charId;

        var playersById = analytics.Match.Players.ToDictionary(p => p.Subject, StringComparer.OrdinalIgnoreCase);
        opponents.Clear();
        foreach (var p in analytics.Match.Players)
        {
            if (p.TeamId.Equals(selfStats.TeamId, StringComparison.OrdinalIgnoreCase) && !p.TeamId.Equals("", StringComparison.Ordinal)) continue;
            if (p.Subject.Equals(selfSubject, StringComparison.OrdinalIgnoreCase)) continue;
            opponents[p.Subject] = new MutableOpponent
            {
                Key = p.Subject,
                PlayerId = p.Subject,
                Name = p.DisplayName,
                AgentId = p.CharacterId,
                AgentName = ResolveAgent(p.CharacterId),
                DamageDealt = 0,
                DamageReceived = 0,
                Status = LiveDataStatus.Confirmed
            };
        }

        rounds.Clear();
        killTimeline.Clear();
        weapons.Clear();

        var kastRounds = 0;
        var totalRounds = analytics.Match.Rounds.Count;
        for (var i = 0; i < totalRounds; i++)
        {
            var rData = analytics.Match.Rounds[i];
            var rNum = (rData.RoundNum ?? i) + 1;
            var side =InferSideForStandardHalves(localTeam, rNum);
            var wonRound = !string.IsNullOrEmpty(rData.WinningTeam) && rData.WinningTeam.Equals(selfStats.TeamId, StringComparison.OrdinalIgnoreCase);
            var outcome = string.IsNullOrEmpty(rData.WinningTeam) ? MatchOutcome.Unknown : wonRound ? MatchOutcome.Win : MatchOutcome.Loss;

            var mRound = new MutableRound
            {
                RoundNumber = rNum,
                Side = side,
                Outcome = outcome,
                DamageDealt = 0,
                DamageReceived = 0,
                Status = LiveDataStatus.Confirmed
            };

            var orderedKills = rData.Kills
                .OrderBy(k => k.TimeSinceRoundStartMillis ?? long.MaxValue)
                .ToArray();
            var selfDied = false;
            long? selfDeathTime = null;
            string? selfKiller = null;

            for (var kIdx = 0; kIdx < orderedKills.Length; kIdx++)
            {
                var k = orderedKills[kIdx];
                var isFirst = kIdx == 0;
                var isSelfKiller = k.Killer.Equals(selfSubject, StringComparison.OrdinalIgnoreCase);
                var isSelfVictim = k.Victim.Equals(selfSubject, StringComparison.OrdinalIgnoreCase);
                if (isSelfKiller)
                {
                    mRound.Kills++;
                    if (isFirst) mRound.FirstKill = true;
                    if (opponents.TryGetValue(k.Victim, out var opp))
                    {
                        opp.KillsAgainst++;
                        if (!string.IsNullOrWhiteSpace(k.DamageItem))
                            opp.WeaponKills[k.DamageItem] = opp.WeaponKills.GetValueOrDefault(k.DamageItem) + 1;
                    }
                    var wKey = string.IsNullOrWhiteSpace(k.DamageItem) ? "不明" : k.DamageItem;
                    var w = GetOrCreateWeapon(wKey, LiveDataStatus.Confirmed);
                    w.Kills++;
                }
                if (isSelfVictim)
                {
                    mRound.Deaths++;
                    selfDied = true;
                    selfDeathTime = k.TimeSinceRoundStartMillis;
                    selfKiller = k.Killer;
                    if (isFirst) mRound.FirstDeath = true;
                    if (opponents.TryGetValue(k.Killer, out var opp))
                        opp.DeathsAgainst++;
                    var wKey = string.IsNullOrWhiteSpace(k.DamageItem) ? "不明" : k.DamageItem;
                    var w = GetOrCreateWeapon(wKey, LiveDataStatus.Confirmed);
                    w.Deaths++;
                }

                playersById.TryGetValue(k.Killer, out var killerPlayer);
                playersById.TryGetValue(k.Victim, out var victimPlayer);
                killTimeline.Add(new LiveKillTimelineEntry(
                    EventId: $"PostMatch:{matchId}:R{rNum}:K{kIdx}",
                    Timestamp: (analytics.Info.GameStartUtc ?? DateTimeOffset.UtcNow).AddMilliseconds(k.TimeSinceGameStartMillis ?? (rNum * 100_000L + (k.TimeSinceRoundStartMillis ?? 0))),
                    Round: rNum,
                    KillerId: k.Killer,
                    KillerName: killerPlayer?.DisplayName ?? k.Killer,
                    KillerAgent: killerPlayer is not null ? ResolveAgent(killerPlayer.CharacterId) : "",
                    VictimId: k.Victim,
                    VictimName: victimPlayer?.DisplayName ?? k.Victim,
                    VictimAgent: victimPlayer is not null ? ResolveAgent(victimPlayer.CharacterId) : "",
                    Weapon: k.DamageItem,
                    IsHeadshot: false,
                    IsFirstKill: isFirst,
                    IsLocalKiller: isSelfKiller,
                    IsLocalVictim: isSelfVictim,
                    Source: LiveEventSource.PostMatchApi,
                    Confidence: 1.0,
                    Status: LiveDataStatus.Confirmed));
            }

            foreach (var dmg in rData.Damage)
            {
                if (dmg.Dealer.Equals(selfSubject, StringComparison.OrdinalIgnoreCase))
                {
                    mRound.DamageDealt = (mRound.DamageDealt ?? 0) + dmg.Damage;
                    if (opponents.TryGetValue(dmg.Receiver, out var opp))
                        opp.DamageDealt = (opp.DamageDealt ?? 0) + dmg.Damage;
                }
                if (dmg.Receiver.Equals(selfSubject, StringComparison.OrdinalIgnoreCase))
                {
                    mRound.DamageReceived = (mRound.DamageReceived ?? 0) + dmg.Damage;
                    if (opponents.TryGetValue(dmg.Dealer, out var opp))
                        opp.DamageReceived = (opp.DamageReceived ?? 0) + dmg.Damage;
                }
            }

            // KAST: Kill, Assist (damaged an enemy killed by teammate), Survived (!selfDied), or Traded (selfKiller killed within 5s).
            var traded = selfDied && !string.IsNullOrEmpty(selfKiller) && selfDeathTime is long dt &&
                orderedKills.Any(k => k.Victim.Equals(selfKiller, StringComparison.OrdinalIgnoreCase) &&
                    k.TimeSinceRoundStartMillis is long kt && kt >= dt && kt - dt <= 5000);
            var assistedInRound = rData.Damage.Any(d => d.Dealer.Equals(selfSubject, StringComparison.OrdinalIgnoreCase) && d.Damage > 0 &&
                orderedKills.Any(k => k.Victim.Equals(d.Receiver, StringComparison.OrdinalIgnoreCase) && !k.Killer.Equals(selfSubject, StringComparison.OrdinalIgnoreCase)));
            if (assistedInRound) mRound.Assists++;
            if (mRound.Kills > 0 || assistedInRound || !selfDied || traded)
                kastRounds++;

            rounds[rNum] = mRound;
        }

        if (totalRounds > 1)
            confirmedKast = kastRounds * 100.0 / totalRounds;

        return true;
    }

    public LiveMatchSnapshot BuildSnapshot()
    {
        var roundList = rounds.Values.OrderBy(r => r.RoundNumber).Select(r => new LiveRoundStat(
            RoundNumber: r.RoundNumber,
            Side: r.Side != LiveTeamSide.Unknown ? r.Side : InferSideForStandardHalves(localTeam, r.RoundNumber),
            Outcome: r.Outcome,
            Kills: r.Kills,
            Deaths: r.Deaths,
            Assists: r.Assists,
            DamageDealt: r.DamageDealt,
            DamageReceived: r.DamageReceived,
            FirstKill: r.FirstKill,
            FirstDeath: r.FirstDeath,
            MultiKillCount: r.Kills >= 2 ? r.Kills : 0,
            SpikeInteraction: r.SpikeInteraction,
            Status: r.Status)).ToArray();

        var timelineKills = killTimeline.Count(k => k.IsLocalKiller);
        var timelineDeaths = killTimeline.Count(k => k.IsLocalVictim);
        var timelineHsKills = killTimeline.Count(k => k.IsLocalKiller && k.IsHeadshot);

        LiveMetric<int> killsMetric;
        LiveMetric<int> deathsMetric;
        LiveMetric<int> assistsMetric;

        if (explicitKills is int ek && explicitDeaths is int ed)
        {
            // The scoreboard is a baseline; count only later events, and let later snapshots replace it.
            var subsequent = scoreboardTimestamp is { } baseline
                ? killTimeline.Where(k => k.Timestamp > baseline && (k.IsLocalKiller || k.IsLocalVictim)).ToArray()
                : [];
            var combinedStatus = subsequent.Length == 0 ? EffectiveStatus(kdaStatus)
                : EffectiveStatus(subsequent.Any(k => k.Status == LiveDataStatus.Estimated) || kdaStatus == LiveDataStatus.Estimated
                    ? LiveDataStatus.Estimated : LiveDataStatus.Partial);
            var combinedSource = subsequent.Length == 0 ? kdaSource : subsequent[^1].Source;
            killsMetric = new(ek + subsequent.Count(k => k.IsLocalKiller), combinedStatus, combinedSource, subsequent.Length == 0 && kdaStatus == LiveDataStatus.Confirmed ? 1.0 : 0.78);
            deathsMetric = new(ed + subsequent.Count(k => k.IsLocalVictim), combinedStatus, combinedSource, subsequent.Length == 0 && kdaStatus == LiveDataStatus.Confirmed ? 1.0 : 0.78);
            assistsMetric = explicitAssists is int ea
                ? new(ea, EffectiveStatus(kdaStatus), kdaSource, kdaStatus == LiveDataStatus.Confirmed ? 1.0 : 0.85)
                : LiveMetric<int>.Unavailable();
        }
        else if (killTimeline.Count > 0)
        {
            var tlStatus = EffectiveStatus(killTimeline.All(k => k.Status == LiveDataStatus.Confirmed) ? LiveDataStatus.Confirmed : LiveDataStatus.Estimated);
            var tlSource = killTimeline[^1].Source;
            killsMetric = new(timelineKills, tlStatus, tlSource, 0.78);
            deathsMetric = new(timelineDeaths, tlStatus, tlSource, 0.78);
            assistsMetric = LiveMetric<int>.Unavailable();
        }
        else
        {
            killsMetric = LiveMetric<int>.Unavailable();
            deathsMetric = LiveMetric<int>.Unavailable();
            assistsMetric = LiveMetric<int>.Unavailable();
        }

        var kdMetric = killsMetric.HasValue && deathsMetric.HasValue
            ? new LiveMetric<double>(
                deathsMetric.Value == 0 ? killsMetric.Value : killsMetric.Value / (double)deathsMetric.Value,
                killsMetric.Status, killsMetric.Source, killsMetric.Confidence)
            : LiveMetric<double>.Unavailable();

        var kdaMetric = killsMetric.HasValue && deathsMetric.HasValue && assistsMetric.HasValue
            ? new LiveMetric<double>(
                deathsMetric.Value == 0 ? (killsMetric.Value + assistsMetric.Value) : (killsMetric.Value + assistsMetric.Value) / (double)deathsMetric.Value,
                (LiveDataStatus)Math.Min((int)killsMetric.Status, Math.Min((int)deathsMetric.Status, (int)assistsMetric.Status)),
                killsMetric.Source, Math.Min(killsMetric.Confidence, Math.Min(deathsMetric.Confidence, assistsMetric.Confidence)))
            : LiveMetric<double>.Unavailable();

        var killDiffMetric = killsMetric.HasValue && deathsMetric.HasValue
            ? new LiveMetric<int>(killsMetric.Value - deathsMetric.Value, killsMetric.Status, killsMetric.Source, killsMetric.Confidence)
            : LiveMetric<int>.Unavailable();

        // Standard Headshot Percent (通常HS率 = HeadHits / (HeadHits + BodyHits + LegHits) * 100)
        // NEVER derived from killfeed headshot kills!
        var hsPercentMetric = LiveMetric<double>.Unavailable();
        if (headHits is int hh && bodyHits is int bh && legHits is int lh && (hh + bh + lh) > 0)
        {
            hsPercentMetric = new LiveMetric<double>(
                hh * 100.0 / (hh + bh + lh),
                EffectiveStatus(hitStatsStatus),
                hitStatsSource,
                hitStatsStatus == LiveDataStatus.Confirmed ? 1.0 : 0.8);
        }

        // Headshot Kill Percent (HSキル率 = HeadshotKills / TotalKills * 100)
        var hsKillPercentMetric = LiveMetric<double>.Unavailable();
        var hsIdentifiedKills = killTimeline.Where(k => k.IsLocalKiller && k.Source != LiveEventSource.PostMatchApi).ToArray();
        if (hsIdentifiedKills.Length > 0)
        {
            var hsK = hsIdentifiedKills.Count(k => k.IsHeadshot);
            var hsStatus = EffectiveStatus(hsIdentifiedKills.All(k => k.Status == LiveDataStatus.Confirmed) ? LiveDataStatus.Confirmed : LiveDataStatus.Estimated);
            hsKillPercentMetric = new LiveMetric<double>(
                hsK * 100.0 / hsIdentifiedKills.Length,
                hsStatus,
                hsIdentifiedKills[^1].Source,
                0.78);
        }

        var completedRoundsCount = score is { } sc ? Math.Max(1, sc.Allies + sc.Enemies) : Math.Max(1, roundList.Count(r => r.Outcome != MatchOutcome.Unknown));
        var acsMetric = confirmedAcs is double cAcs
            ? LiveMetric<double>.Confirmed(cAcs, LiveEventSource.PostMatchApi)
            : explicitCombatScore is int ecs && completedRoundsCount > 0
                ? new LiveMetric<double>(ecs, EffectiveStatus(kdaStatus), kdaSource, 0.85)
                : LiveMetric<double>.Unavailable();

        var adrMetric = confirmedAdr is double cAdr
            ? LiveMetric<double>.Confirmed(cAdr, LiveEventSource.PostMatchApi)
            : totalDamageDealt is int tdd && roundList.Length > 0
                ? new LiveMetric<double>(tdd / (double)Math.Max(1, roundList.Length), EffectiveStatus(damageStatus), LiveEventSource.ScreenRecognition, 0.8)
                : LiveMetric<double>.Unavailable();

        var kastMetric = confirmedKast is double cKast
            ? LiveMetric<double>.Confirmed(cKast, LiveEventSource.PostMatchApi)
            : LiveMetric<double>.Unavailable();

        var dmgDealtMetric = totalDamageDealt is int dmgD
            ? new LiveMetric<int>(dmgD, EffectiveStatus(damageStatus), hitStatsSource, damageStatus == LiveDataStatus.Confirmed ? 1.0 : 0.8)
            : LiveMetric<int>.Unavailable();

        var dmgRecvMetric = totalDamageReceived is int dmgR
            ? new LiveMetric<int>(dmgR, EffectiveStatus(damageStatus), hitStatsSource, damageStatus == LiveDataStatus.Confirmed ? 1.0 : 0.8)
            : LiveMetric<int>.Unavailable();

        var hasRoundKillData = roundList.Any(r => r.Status != LiveDataStatus.Unavailable) && (killTimeline.Count > 0 || stage == "final");
        var rStatus = EffectiveStatus(stage == "final" ? LiveDataStatus.Confirmed : LiveDataStatus.Estimated);
        var fkMetric = hasRoundKillData
            ? new LiveMetric<int>(roundList.Count(r => r.FirstKill), rStatus, stage == "final" ? LiveEventSource.PostMatchApi : LiveEventSource.ScreenRecognition, stage == "final" ? 1.0 : 0.78)
            : LiveMetric<int>.Unavailable();
        var fdMetric = hasRoundKillData
            ? new LiveMetric<int>(roundList.Count(r => r.FirstDeath), rStatus, stage == "final" ? LiveEventSource.PostMatchApi : LiveEventSource.ScreenRecognition, stage == "final" ? 1.0 : 0.78)
            : LiveMetric<int>.Unavailable();
        var mkMetric = hasRoundKillData
            ? new LiveMetric<int>(roundList.Count(r => r.Kills >= 2), rStatus, stage == "final" ? LiveEventSource.PostMatchApi : LiveEventSource.ScreenRecognition, stage == "final" ? 1.0 : 0.78)
            : LiveMetric<int>.Unavailable();

        var attackRounds = roundList.Where(r => r.Side == LiveTeamSide.Attack && r.Outcome is MatchOutcome.Win or MatchOutcome.Loss).ToArray();
        var defenseRounds = roundList.Where(r => r.Side == LiveTeamSide.Defense && r.Outcome is MatchOutcome.Win or MatchOutcome.Loss).ToArray();
        var attackRecord = attackRounds.Length > 0
            ? new LiveMetric<(int, int)>((attackRounds.Count(r => r.Outcome == MatchOutcome.Win), attackRounds.Count(r => r.Outcome == MatchOutcome.Loss)),
                EffectiveStatus(LiveDataStatus.Confirmed), LiveEventSource.PostMatchApi, 1.0)
            : LiveMetric<(int, int)>.Unavailable();
        var defenseRecord = defenseRounds.Length > 0
            ? new LiveMetric<(int, int)>((defenseRounds.Count(r => r.Outcome == MatchOutcome.Win), defenseRounds.Count(r => r.Outcome == MatchOutcome.Loss)),
                EffectiveStatus(LiveDataStatus.Confirmed), LiveEventSource.PostMatchApi, 1.0)
            : LiveMetric<(int, int)>.Unavailable();

        var opponentStats = opponents.Values
            .OrderByDescending(o => o.KillsAgainst - o.DeathsAgainst)
            .ThenByDescending(o => o.KillsAgainst)
            .ThenBy(o => o.AgentName, StringComparer.CurrentCulture)
            .Select(o => new OpponentDuelStat(
                OpponentKey: o.Key,
                PlayerId: o.PlayerId,
                Name: o.Name.Length > 0 ? o.Name : o.AgentName,
                AgentName: o.AgentName.Length > 0 ? o.AgentName : "不明",
                AgentId: o.AgentId,
                KillsAgainst: o.KillsAgainst,
                DeathsAgainst: o.DeathsAgainst,
                DamageDealt: o.DamageDealt,
                DamageReceived: o.DamageReceived,
                TopWeapon: o.WeaponKills.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? "—",
                Status: EffectiveStatus(o.Status)))
            .ToArray();

        var weaponStats = weapons.Values
            .OrderByDescending(w => w.Kills)
            .ThenByDescending(w => w.DamageDealt ?? 0)
            .Select(w =>
            {
                var wStatus = EffectiveStatus(w.Status);
                var wHsMetric = w.Kills > 0 && w.Status != LiveDataStatus.Confirmed
                    ? new LiveMetric<double>(w.HeadshotKills * 100.0 / w.Kills, wStatus, LiveEventSource.ScreenRecognition, 0.78)
                    : LiveMetric<double>.Unavailable();
                var wDmgMetric = w.DamageDealt is int wd
                    ? new LiveMetric<int>(wd, wStatus, LiveEventSource.ScreenRecognition, 0.8)
                    : LiveMetric<int>.Unavailable();
                return new LiveWeaponStat(w.Weapon, w.Kills, w.Deaths, w.HeadshotKills, wHsMetric, wDmgMetric, wStatus);
            })
            .ToArray();

        var roundMetric = stage is "game" or "final" && currentRound > 0
            ? new LiveMetric<int>(currentRound, EffectiveStatus(LiveDataStatus.Confirmed), LiveEventSource.ShooterLog, 1.0)
            : LiveMetric<int>.Unavailable();

        var scoreMetric = score is { } s
            ? new LiveMetric<(int, int)>(s, EffectiveStatus(LiveDataStatus.Confirmed), scoreSource, 1.0)
            : LiveMetric<(int, int)>.Unavailable();

        var overallStatus = stage == "idle"
            ? LiveDataStatus.Unavailable
            : startedMidMatch && stage != "final"
                ? LiveDataStatus.Partial
                : stage == "final"
                    ? LiveDataStatus.Confirmed
                    : scoreMetric.HasValue || roundMetric.HasValue
                        ? LiveDataStatus.Confirmed
                        : LiveDataStatus.Estimated;

        return new LiveMatchSnapshot(
            MatchId: matchId,
            MapId: mapId,
            ModeId: modeId,
            Stage: stage,
            StartedMidMatch: startedMidMatch,
            UpdatedAt: DateTimeOffset.UtcNow,
            CurrentRound: roundMetric,
            RoundPhase: roundPhase,
            CurrentSide: InferSideForStandardHalves(localTeam, currentRound),
            Score: scoreMetric,
            Kills: killsMetric,
            Deaths: deathsMetric,
            Assists: assistsMetric,
            KdRatio: kdMetric,
            KdaRatio: kdaMetric,
            KillDiff: killDiffMetric,
            Acs: acsMetric,
            Adr: adrMetric,
            KastPercent: kastMetric,
            HeadshotPercent: hsPercentMetric,
            HeadshotKillPercent: hsKillPercentMetric,
            DamageDealt: dmgDealtMetric,
            DamageReceived: dmgRecvMetric,
            FirstKills: fkMetric,
            FirstDeaths: fdMetric,
            MultiKills: mkMetric,
            AttackRecord: attackRecord,
            DefenseRecord: defenseRecord,
            Opponents: opponentStats,
            KillTimeline: killTimeline.ToArray(),
            Weapons: weaponStats,
            Rounds: roundList,
            OverallStatus: overallStatus);
    }

    private MutableRound GetOrCreateRound(int roundNumber)
    {
        roundNumber = Math.Max(1, roundNumber);
        if (!rounds.TryGetValue(roundNumber, out var round))
        {
            round = new MutableRound
            {
                RoundNumber = roundNumber,
                Side = InferSideForStandardHalves(localTeam, roundNumber)
            };
            rounds[roundNumber] = round;
        }
        return round;
    }

    private MutableOpponent? FindOrCreateOpponent(string subject, string name, string agent, LiveDataStatus status)
    {
        if (!string.IsNullOrWhiteSpace(subject) && opponents.TryGetValue(subject, out var byId)) return byId;
        if (!string.IsNullOrWhiteSpace(agent))
        {
            var byAgent = opponents.Values.FirstOrDefault(o => o.AgentName.Equals(agent, StringComparison.OrdinalIgnoreCase));
            if (byAgent is not null)
            {
                if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(byAgent.Name)) byAgent.Name = name;
                return byAgent;
            }
        }
        if (!string.IsNullOrWhiteSpace(name))
        {
            var byName = opponents.Values.FirstOrDefault(o => o.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }
        var key = !string.IsNullOrWhiteSpace(subject) ? subject : !string.IsNullOrWhiteSpace(agent) ? agent : name;
        if (string.IsNullOrWhiteSpace(key)) return null;
        var created = new MutableOpponent
        {
            Key = key,
            PlayerId = subject,
            Name = name,
            AgentName = agent,
            Status = status
        };
        opponents[key] = created;
        return created;
    }

    private MutableWeapon GetOrCreateWeapon(string weaponName, LiveDataStatus status)
    {
        if (!weapons.TryGetValue(weaponName, out var weapon))
        {
            weapon = new MutableWeapon { Weapon = weaponName, Status = status };
            weapons[weaponName] = weapon;
        }
        return weapon;
    }

    private bool IsLocalActor(string? subject, string? name)
    {
        if (!string.IsNullOrWhiteSpace(subject) && !string.IsNullOrWhiteSpace(localSubject) &&
            subject.Equals(localSubject, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (name.Equals("SELF", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(localName) && name.Equals(localName, StringComparison.OrdinalIgnoreCase)) return true;
            var gameNameOnly = localName.Split('#')[0];
            if (gameNameOnly.Length > 0 && name.Equals(gameNameOnly, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    // In VALORANT standard 5v5, Team "Red" attacks first (rounds 1..12) and defends second (13..24);
    // Team "Blue" defends first (rounds 1..12) and attacks second (13..24). Overtime alternates every round.
    private static LiveTeamSide InferSideForStandardHalves(string teamId, int roundNumber)
    {
        if (roundNumber <= 0) return LiveTeamSide.Unknown;
        var isRed = teamId.Equals("Red", StringComparison.OrdinalIgnoreCase) || teamId.Equals("tm2", StringComparison.OrdinalIgnoreCase);
        var isBlue = teamId.Equals("Blue", StringComparison.OrdinalIgnoreCase) || teamId.Equals("tm1", StringComparison.OrdinalIgnoreCase);
        if (!isRed && !isBlue) return LiveTeamSide.Unknown;

        bool redAttacks;
        if (roundNumber <= 12) redAttacks = true;
        else if (roundNumber <= 24) redAttacks = false;
        else redAttacks = (roundNumber - 25) % 2 == 0;

        return isRed
            ? (redAttacks ? LiveTeamSide.Attack : LiveTeamSide.Defense)
            : (redAttacks ? LiveTeamSide.Defense : LiveTeamSide.Attack);
    }

    private LiveDataStatus EffectiveStatus(LiveDataStatus status) =>
        startedMidMatch && stage != "final" && status == LiveDataStatus.Confirmed
            ? LiveDataStatus.Partial
            : status;

    private static LiveDataStatus PromoteStatus(LiveDataStatus current, LiveDataStatus candidate) =>
        candidate > current ? candidate : current;
}

// Crash-resilient local database & batched event journal in %LOCALAPPDATA%\ValoAutoPick\LiveEngine.
// Batches writes during gameplay to minimize disk I/O and recovers interrupted mid-match sessions on restart.
internal sealed class LiveSessionStore
{
    private readonly string rootFolder;
    private readonly object gate = new();
    private readonly List<LiveEngineEvent> pendingEvents = [];
    private string activeMatchId = "";

    public LiveSessionStore(string? customRoot = null)
    {
        rootFolder = customRoot ?? Path.Combine(Storage.Folder, "LiveEngine");
    }

    public string RootFolder => rootFolder;
    private string JournalPath => Path.Combine(rootFolder, "active-session.jsonl");
    private string CheckpointPath => Path.Combine(rootFolder, "active-checkpoint.json");
    private string SessionsFolder => Path.Combine(rootFolder, "sessions");

    public void EnqueueEvent(LiveEngineEvent evt)
    {
        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(evt.MatchId) && activeMatchId.Length > 0 &&
                !activeMatchId.Equals(evt.MatchId, StringComparison.OrdinalIgnoreCase))
            {
                pendingEvents.Clear();
                TryDeleteFile(JournalPath);
            }
            if (!string.IsNullOrWhiteSpace(evt.MatchId))
                activeMatchId = evt.MatchId;
            pendingEvents.Add(evt);
        }
    }

    public void FlushBatch(LiveMatchSnapshot? checkpoint = null)
    {
        List<LiveEngineEvent> batch;
        lock (gate)
        {
            if (pendingEvents.Count == 0 && checkpoint is null) return;
            batch = [.. pendingEvents];
            pendingEvents.Clear();
        }

        try
        {
            Directory.CreateDirectory(rootFolder);
            if (batch.Count > 0)
            {
                var sb = new StringBuilder(batch.Count * 128);
                foreach (var evt in batch)
                {
                    sb.AppendLine(JsonSerializer.Serialize(evt));
                }
                File.AppendAllText(JournalPath, sb.ToString(), Encoding.UTF8);
            }
            if (checkpoint is not null && checkpoint.Stage != "idle")
            {
                WriteAtomic(CheckpointPath, JsonSerializer.SerializeToUtf8Bytes(checkpoint));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void ArchiveCompletedSession(LiveMatchSnapshot snapshot)
    {
        FlushBatch();
        try
        {
            if (!string.IsNullOrWhiteSpace(snapshot.MatchId))
            {
                Directory.CreateDirectory(SessionsFolder);
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot.MatchId.ToUpperInvariant())));
                WriteAtomic(Path.Combine(SessionsFolder, key + ".json"), JsonSerializer.SerializeToUtf8Bytes(snapshot));
            }
            lock (gate)
            {
                pendingEvents.Clear();
                activeMatchId = "";
            }
            TryDeleteFile(JournalPath);
            TryDeleteFile(CheckpointPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public IReadOnlyList<LiveEngineEvent> RecoverInterruptedEvents()
    {
        var recovered = new List<LiveEngineEvent>();
        try
        {
            if (!File.Exists(JournalPath)) return recovered;
            foreach (var line in File.ReadLines(JournalPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var evt = JsonSerializer.Deserialize<LiveEngineEvent>(line);
                    if (evt is not null)
                        recovered.Add(evt with { Payload = evt.Payload with { StartedMidMatch = true } });
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return recovered;
    }

    public LiveMatchSnapshot? LoadArchivedSession(string matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId)) return null;
        try
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(matchId.ToUpperInvariant())));
            var path = Path.Combine(SessionsFolder, key + ".json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<LiveMatchSnapshot>(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmp);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

// Tracks SpikeSide process CPU %, WorkingSet MB, Managed Heap MB, Engine delta memory, and event latency.
internal sealed class LivePerformanceMonitor
{
    private readonly Process currentProcess = Process.GetCurrentProcess();
    private readonly double baselineManagedMb;
    private TimeSpan lastProcessorTime;
    private DateTimeOffset lastSampleAt;
    private double lastCpuPercent;
    private double lastWorkingSetMb;
    private double lastManagedMb;

    public LivePerformanceMonitor()
    {
        baselineManagedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        try
        {
            lastProcessorTime = currentProcess.TotalProcessorTime;
            lastWorkingSetMb = currentProcess.WorkingSet64 / (1024.0 * 1024.0);
        }
        catch (Exception) { }
        lastSampleAt = DateTimeOffset.UtcNow;
        lastManagedMb = baselineManagedMb;
    }

    public LivePerformanceSnapshot Sample(
        LivePerformanceMode mode,
        bool engineRunning,
        bool valorantRunning,
        bool captureActive,
        double recognitionFps,
        long eventsProcessed,
        long eventsDeduplicated,
        long eventsDropped,
        double lastEventLatencyMs)
    {
        var now = DateTimeOffset.UtcNow;
        var elapsedSeconds = (now - lastSampleAt).TotalSeconds;
        if (elapsedSeconds >= 0.5)
        {
            try
            {
                currentProcess.Refresh();
                var procTime = currentProcess.TotalProcessorTime;
                var cpuDelta = (procTime - lastProcessorTime).TotalSeconds;
                lastCpuPercent = Math.Clamp(cpuDelta / (elapsedSeconds * Math.Max(1, Environment.ProcessorCount)) * 100.0, 0.0, 100.0);
                lastWorkingSetMb = currentProcess.WorkingSet64 / (1024.0 * 1024.0);
                lastProcessorTime = procTime;
                lastSampleAt = now;
            }
            catch (Exception) { }
        }
        lastManagedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        var deltaMb = Math.Max(0.0, lastManagedMb - baselineManagedMb);

        return new LivePerformanceSnapshot(
            Mode: mode,
            EngineRunning: engineRunning,
            ValorantRunning: valorantRunning,
            CaptureActive: captureActive,
            ProcessCpuPercent: Math.Round(lastCpuPercent, 2),
            ProcessWorkingSetMb: Math.Round(lastWorkingSetMb, 1),
            ManagedHeapMb: Math.Round(lastManagedMb, 1),
            EngineDeltaMb: Math.Round(deltaMb, 2),
            RecognitionFps: Math.Round(recognitionFps, 1),
            EventsProcessed: eventsProcessed,
            EventsDeduplicated: eventsDeduplicated,
            EventsDropped: eventsDropped,
            LastEventLatencyMs: Math.Round(lastEventLatencyMs, 1));
    }
}

// Primary coordinator for SpikeSide Live Engine.
// Combines Client API/WebSocket, ShooterGame.log incremental tailing, and lightweight ROI screen recognition
// through a bounded asynchronous channel with deduplication and batched persistence.
internal sealed class SpikeSideLiveEngine : IDisposable
{
    private readonly Channel<LiveEngineEvent> eventChannel = Channel.CreateBounded<LiveEngineEvent>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly List<ILiveEventProvider> providers = [];
    private readonly ShooterLogProvider? logProvider;
    private readonly LightweightScreenRecognitionProvider? recognitionProvider;
    private readonly LiveEventDeduplicator deduplicator = new();
    private readonly LiveStatisticsEngine stats = new();
    private readonly LiveSessionStore store;
    private readonly LivePerformanceMonitor perfMonitor = new();
    private readonly Func<bool> valorantRunning;
    private readonly object gate = new();
    private CancellationTokenSource? workerCts;
    private Task? workerTask;
    private System.Threading.Timer? flushTimer;
    private LivePerformanceMode mode = LivePerformanceMode.Balanced;
    private LiveMatchSnapshot currentSnapshot = LiveMatchSnapshot.Empty;
    private bool enabled = true;
    private bool running;
    private bool windowMinimized;
    private bool disposed;
    private long eventsProcessed;
    private long eventsDropped;
    private double lastLatencyMs;

    public event Action<LiveMatchSnapshot>? SnapshotUpdated;

    public SpikeSideLiveEngine(
        LiveSessionStore? sessionStore = null,
        ShooterLogProvider? customLogProvider = null,
        LightweightScreenRecognitionProvider? customRecognitionProvider = null,
        Func<bool>? valorantRunningCheck = null,
        bool includeDefaultProviders = true)
    {
        store = sessionStore ?? new LiveSessionStore();
        valorantRunning = valorantRunningCheck ?? RiotApi.IsValorantRunning;
        if (includeDefaultProviders)
        {
            logProvider = customLogProvider ?? new ShooterLogProvider();
            recognitionProvider = customRecognitionProvider ?? new LightweightScreenRecognitionProvider();
            providers.Add(logProvider);
            providers.Add(recognitionProvider);
        }
        RiotLocalEvents.PresenceUpdated += OnLocalPresenceUpdated;
    }

    public LiveMatchSnapshot Snapshot { get { lock (gate) return currentSnapshot; } }
    public LivePerformanceMode Mode { get => mode; set { mode = value; SyncRecognitionState(); } }
    public bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value) return;
            enabled = value;
            if (enabled) Start();
            else Stop();
        }
    }

    public bool WindowMinimized
    {
        get => windowMinimized;
        set
        {
            if (windowMinimized == value) return;
            windowMinimized = value;
            SyncRecognitionState();
        }
    }

    /// <summary>
    /// Saves killfeed crops and periodic game frames under %LOCALAPPDATA%\ValoAutoPick\LiveEngine\calibration while
    /// enabled, to tune killfeed recognition against the real screen. Local only. Returns the folder, or null when off.
    /// </summary>
    public string? SetCalibrationCapture(bool enabled)
    {
        if (recognitionProvider is null) return null;
        var directory = enabled
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ValoAutoPick", "LiveEngine", "calibration",
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))
            : null;
        recognitionProvider.SetSampleDirectory(directory);
        return directory;
    }

    public string? CalibrationDirectory => recognitionProvider?.SampleDirectory;

    public (long Captured, long Changed, long Black, string State, string? Error)? RecognitionDiagnostics => recognitionProvider?.Diagnostics;

    public void AddProvider(ILiveEventProvider provider)
    {
        lock (gate)
        {
            providers.Add(provider);
            if (running) provider.Start(EnqueueEvent);
        }
    }

    public void Start()
    {
        if (disposed || !enabled) return;
        lock (gate)
        {
            if (running) return;
            running = true;
            var recovered = store.RecoverInterruptedEvents();
            foreach (var evt in recovered)
            {
                if (deduplicator.ShouldAccept(evt, out var upgrades))
                    stats.ApplyEvent(evt, upgrades);
            }
            currentSnapshot = stats.BuildSnapshot();

            workerCts = new CancellationTokenSource();
            workerTask = Task.Run(() => ProcessEventsLoopAsync(workerCts.Token));
            foreach (var provider in providers)
                provider.Start(EnqueueEvent);
            flushTimer = new System.Threading.Timer(_ => FlushAndGovern(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }
        SyncRecognitionState();
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (gate)
        {
            if (!running) return;
            running = false;
            cts = workerCts;
            workerCts = null;
            flushTimer?.Dispose();
            flushTimer = null;
            foreach (var provider in providers)
                provider.Stop();
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch (ObjectDisposedException) { }
        store.FlushBatch(Snapshot);
    }

    public void EnqueueEvent(LiveEngineEvent evt)
    {
        if (!enabled || disposed) return;
        if (!eventChannel.Writer.TryWrite(evt))
            Interlocked.Increment(ref eventsDropped);
    }

    // Processes an event synchronously (useful for deterministic unit tests and immediate UI updates).
    public LiveMatchSnapshot ProcessEventImmediate(LiveEngineEvent evt)
    {
        LiveMatchSnapshot next;
        lock (gate)
        {
            if (!deduplicator.ShouldAccept(evt, out var upgrades))
                return currentSnapshot;
            stats.ApplyEvent(evt, upgrades);
            store.EnqueueEvent(evt);
            Interlocked.Increment(ref eventsProcessed);
            lastLatencyMs = Math.Max(0.0, (DateTimeOffset.UtcNow - evt.Timestamp).TotalMilliseconds);
            next = currentSnapshot = stats.BuildSnapshot();
            if (evt.EventType == LiveEventType.MatchEnded && !string.IsNullOrEmpty(next.MatchId))
                store.ArchiveCompletedSession(next);
        }
        SyncRecognitionState();
        SnapshotUpdated?.Invoke(next);
        return next;
    }

    public void SyncRosterFromClient(string matchId, string mapId, string modeId, string stage, string selfSubject, string selfName,
        IReadOnlyList<LiveRosterPlayer>? gamePlayers, IReadOnlyList<Player>? pregameAllies, IReadOnlyList<Agent> agentCatalog,
        IReadOnlyDictionary<string, (string GameName, string TagLine)> resolvedNames)
    {
        LiveMatchSnapshot next;
        lock (gate)
        {
            var selfTeam = gamePlayers?.FirstOrDefault(p => p.Subject.Equals(selfSubject, StringComparison.OrdinalIgnoreCase))?.TeamId ?? "";
            var selfAgentId = gamePlayers?.FirstOrDefault(p => p.Subject.Equals(selfSubject, StringComparison.OrdinalIgnoreCase))?.AgentId
                ?? pregameAllies?.FirstOrDefault(p => p.Subject.Equals(selfSubject, StringComparison.OrdinalIgnoreCase))?.CharacterID ?? "";
            var selfAgentName = agentCatalog.FirstOrDefault(a => a.Id.Equals(selfAgentId, StringComparison.OrdinalIgnoreCase))?.Name ?? "";

            // Apply the roster event first: on a new match it resets the session, which must happen before this
            // match's identity and opponents are registered, not after (that wiped them until the next poll).
            var loopState = stage == "pregame" ? "PREGAME" : stage == "game" ? "INGAME" : "MENUS";
            var evt = new LiveEngineEvent(
                EventId: $"ClientApi:Roster:{matchId}:{stage}:{gamePlayers?.Count ?? pregameAllies?.Count ?? 0}",
                MatchId: matchId,
                Timestamp: DateTimeOffset.UtcNow,
                Round: null,
                EventType: LiveEventType.LoopStateChanged,
                Source: LiveEventSource.ClientApi,
                Confidence: 1.0,
                DataStatus: LiveDataStatus.Confirmed,
                Payload: new LiveEventPayload
                {
                    LoopState = loopState,
                    MapId = mapId,
                    ModeId = modeId,
                    TeamId = selfTeam
                });
            if (deduplicator.ShouldAccept(evt, out var upgrades))
                stats.ApplyEvent(evt, upgrades);
            stats.SetLocalIdentity(selfSubject, selfName, selfAgentName, selfTeam);

            if (gamePlayers is not null)
            {
                var opponents = new List<(string Subject, string Name, string AgentName, string AgentId, bool IsEnemy)>();
                foreach (var p in gamePlayers)
                {
                    var isEnemy = selfTeam.Length > 0 && p.TeamId.Length > 0 && !p.TeamId.Equals(selfTeam, StringComparison.OrdinalIgnoreCase);
                    var agentName = agentCatalog.FirstOrDefault(a => a.Id.Equals(p.AgentId, StringComparison.OrdinalIgnoreCase))?.Name ?? "不明";
                    var pName = resolvedNames.TryGetValue(p.Subject, out var n) && !string.IsNullOrWhiteSpace(n.GameName)
                        ? (string.IsNullOrWhiteSpace(n.TagLine) ? n.GameName : $"{n.GameName}#{n.TagLine}")
                        : p.Incognito ? "非表示" : agentName;
                    opponents.Add((p.Subject, pName, agentName, p.AgentId, isEnemy));
                }
                stats.RegisterRosterOpponents(opponents);
            }
            next = currentSnapshot = stats.BuildSnapshot();
        }
        SyncRecognitionState();
        SnapshotUpdated?.Invoke(next);
    }

    public void ApplyLiveScore(string matchId, int allies, int enemies, LiveEventSource source = LiveEventSource.ClientApi)
    {
        ProcessEventImmediate(new LiveEngineEvent(
            EventId: $"{source}:Score:{matchId}:{allies}:{enemies}",
            MatchId: matchId,
            Timestamp: DateTimeOffset.UtcNow,
            Round: allies + enemies + 1,
            EventType: LiveEventType.ScoreUpdated,
            Source: source,
            Confidence: 1.0,
            DataStatus: LiveDataStatus.Confirmed,
            Payload: new LiveEventPayload
            {
                AllyScore = allies,
                EnemyScore = enemies
            }));
    }

    public LiveMatchSnapshot ApplyPostMatchAnalytics(MatchAnalytics analytics, string selfSubject, IReadOnlyList<Agent> agentCatalog)
    {
        LiveMatchSnapshot next;
        lock (gate)
        {
            if (!stats.ApplyPostMatchAnalytics(analytics, selfSubject, agentCatalog))
                return currentSnapshot;
            next = currentSnapshot = stats.BuildSnapshot();
            store.ArchiveCompletedSession(next);
        }
        SyncRecognitionState();
        SnapshotUpdated?.Invoke(next);
        return next;
    }

    public void ResetSession()
    {
        LiveMatchSnapshot next;
        lock (gate)
        {
            deduplicator.Reset();
            stats.Reset();
            next = currentSnapshot = LiveMatchSnapshot.Empty;
        }
        SyncRecognitionState();
        SnapshotUpdated?.Invoke(next);
    }

    public LivePerformanceSnapshot GetPerformanceSnapshot() =>
        perfMonitor.Sample(
            mode: mode,
            engineRunning: running && enabled,
            valorantRunning: valorantRunning(),
            captureActive: recognitionProvider?.IsCapturing == true,
            recognitionFps: recognitionProvider?.MeasuredFps ?? 0.0,
            eventsProcessed: Interlocked.Read(ref eventsProcessed),
            eventsDeduplicated: deduplicator.DeduplicatedCount,
            eventsDropped: Interlocked.Read(ref eventsDropped),
            lastEventLatencyMs: Volatile.Read(ref lastLatencyMs));

    private void OnLocalPresenceUpdated(string subject, LivePresenceUpdate update)
    {
        if (!enabled || disposed) return;
        if (update.AllyScore is int allies && update.EnemyScore is int enemies &&
            update.LoopState.Equals("INGAME", StringComparison.OrdinalIgnoreCase))
        {
            EnqueueEvent(new LiveEngineEvent(
                EventId: $"ClientWebSocket:Score:{update.MapId}:{allies}:{enemies}",
                MatchId: Snapshot.MatchId,
                Timestamp: DateTimeOffset.UtcNow,
                Round: allies + enemies + 1,
                EventType: LiveEventType.ScoreUpdated,
                Source: LiveEventSource.ClientWebSocket,
                Confidence: 1.0,
                DataStatus: LiveDataStatus.Confirmed,
                Payload: new LiveEventPayload
                {
                    LoopState = update.LoopState,
                    MapId = update.MapId,
                    AllyScore = allies,
                    EnemyScore = enemies
                }));
        }
    }

    private async Task ProcessEventsLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await eventChannel.Reader.WaitToReadAsync(ct))
            {
                var changed = false;
                LiveMatchSnapshot latest = LiveMatchSnapshot.Empty;
                while (eventChannel.Reader.TryRead(out var evt))
                {
                    lock (gate)
                    {
                        if (!deduplicator.ShouldAccept(evt, out var upgrades)) continue;
                        stats.ApplyEvent(evt, upgrades);
                        store.EnqueueEvent(evt);
                        Interlocked.Increment(ref eventsProcessed);
                        lastLatencyMs = Math.Max(0.0, Math.Min(5000.0, (DateTimeOffset.UtcNow - evt.Timestamp).TotalMilliseconds));
                        latest = currentSnapshot = stats.BuildSnapshot();
                        changed = true;
                        if (evt.EventType == LiveEventType.MatchEnded && !string.IsNullOrEmpty(latest.MatchId))
                            store.ArchiveCompletedSession(latest);
                    }
                }
                if (changed)
                {
                    SyncRecognitionState();
                    SnapshotUpdated?.Invoke(latest);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void FlushAndGovern()
    {
        if (disposed || !running) return;
        store.FlushBatch(Snapshot);
        SyncRecognitionState();
    }

    private void SyncRecognitionState()
    {
        if (recognitionProvider is null) return;
        var snap = Snapshot;
        var isValRunning = valorantRunning();
        var inGame = enabled && running && isValRunning && snap.Stage == "game";
        var perf = perfMonitor.Sample(mode, running, isValRunning, recognitionProvider.IsCapturing,
            recognitionProvider.MeasuredFps, Interlocked.Read(ref eventsProcessed), deduplicator.DeduplicatedCount,
            Interlocked.Read(ref eventsDropped), Volatile.Read(ref lastLatencyMs));
        // The provider reads VALORANT's screen, so SpikeSide's own window state does not matter (players minimise it while
        // playing). Under load it slows down instead of stopping: the old "> 2.5 % CPU or minimised => off" rule was met
        // by the capture itself and switched recognition off for whole matches.
        var highLoad = perf.ProcessCpuPercent > 8.0;
        recognitionProvider.Configure(mode, inGame, snap.MatchId, snap.CurrentRound.HasValue ? snap.CurrentRound.Value : 1, highLoad);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RiotLocalEvents.PresenceUpdated -= OnLocalPresenceUpdated;
        Stop();
        foreach (var provider in providers)
            provider.Dispose();
    }
}
