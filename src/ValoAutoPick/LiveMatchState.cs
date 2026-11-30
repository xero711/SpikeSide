using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValoAutoPick;

// The live roster is built from the Riot client only (ReplaceRoster / ReplacePregame); per-player stats arrive after
// the match from match-details (ApplyFinalStats). Keep the current match in memory; clear it when the account or match changes.
internal sealed class LiveMatchState
{
    private readonly Dictionary<string, JsonObject> players = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, JsonObject> Players => players;
    public IReadOnlyDictionary<string, string> Values => values;
    public bool MatchEnded { get; private set; }

    public void Reset() { players.Clear(); values.Clear(); MatchEnded = false; }
    public void SetScore(int allies, int enemies) => values["score"] = JsonSerializer.Serialize(new { won = allies, lost = enemies });

    public void ApplyNames(IReadOnlyDictionary<string, (string GameName, string TagLine)> names)
    {
        foreach (var player in players.Values)
        {
            var id = Text(player, "player_id");
            if (!names.TryGetValue(id, out var name) || string.IsNullOrWhiteSpace(name.GameName)) continue;
            player["name"] = string.IsNullOrWhiteSpace(name.TagLine) ? name.GameName : $"{name.GameName}#{name.TagLine}";
        }
    }

    public void ApplyRanks(IReadOnlyDictionary<string, LiveRecentRank> ranks)
    {
        foreach (var player in players.Values)
        {
            if (!ranks.TryGetValue(Text(player, "player_id"), out var rank)) continue;
            player["rank"] = rank.DisplayName;
            player["rank_tier"] = rank.Tier;
            if (rank.Rating is int rr) player["rank_rr"] = rr;
            else player.Remove("rank_rr");
            if (rank.PeakDisplayName is { } peakName && rank.EffectivePeakTier is int peakTier)
            {
                player["peak_rank"] = peakName;
                player["peak_rank_tier"] = peakTier;
            }
            else
            {
                player.Remove("peak_rank");
                player.Remove("peak_rank_tier");
            }
        }
    }

    // Final results from match-details for the match on screen. Only applies when the IDs match, keeps the roster,
    // and switches the stage to "final".
    public bool ApplyFinalStats(MatchAnalytics analytics, string self)
    {
        if (!values.TryGetValue("match_id", out var matchId) || !analytics.Info.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return false;
        var applied = false;
        // Team Deathmatch and Deathmatch have no rounds (match-details reports at most one), so per-round figures like
        // ACS and ADR would be the whole match's score and damage; leave them out there.
        var hasRounds = analytics.TotalRoundResults > 1;
        foreach (var player in players.Values)
        {
            if (analytics.FindPlayer(Text(player, "player_id")) is not { } stats) continue;
            foreach (var key in FinalStatKeys) player.Remove(key);
            if (stats.Kills is int k) player["kills"] = k;
            if (stats.Deaths is int d) player["deaths"] = d;
            if (stats.Assists is int a) player["assists"] = a;
            if (hasRounds && stats.AverageCombatScore is double acs) player["acs"] = Math.Round(acs);
            if (hasRounds && stats.AverageDamagePerRound is double adr) player["adr"] = Math.Round(adr, 1);
            if (stats.HeadshotPercent is double hs) player["hs_percent"] = Math.Round(hs, 1);
            if (stats.FirstKills is int fk) player["first_kills"] = fk;
            if (stats.FirstDeaths is int fd) player["first_deaths"] = fd;
            if (stats.DamageDealt is int damage) player["damage"] = damage;
            applied = true;
        }
        if (!applied) return false;
        var own = analytics.FindPlayer(self)?.TeamId ?? "";
        var team = analytics.Teams.FirstOrDefault(t => t.TeamId.Equals(own, StringComparison.OrdinalIgnoreCase));
        if (team?.RoundsWon is int won && team.RoundsLost is int lost) SetScore(won, lost);
        values["match_outcome"] = team?.Outcome switch { MatchOutcome.Win => "victory", MatchOutcome.Loss => "defeat", MatchOutcome.Draw => "draw", _ => "" };
        values["stage"] = "final";
        values.Remove("round_phase"); values.Remove("round_number");
        MatchEnded = true;
        return true;
    }

    // The match on screen has ended and its final results are being fetched.
    public void MarkEnded()
    {
        MatchEnded = true;
        values.Remove("round_phase");
    }

    // Party ID for players who share a party with someone else in this match; removed for everyone else.
    public void ApplyParties(IReadOnlyDictionary<string, string> parties)
    {
        foreach (var player in players.Values)
        {
            if (parties.TryGetValue(Text(player, "player_id"), out var party) && party.Length > 0) player["party"] = party;
            else player.Remove("party");
        }
    }

    private static readonly string[] FinalStatKeys = ["kills", "deaths", "assists", "kda_estimated", "acs", "adr", "hs_percent", "first_kills", "first_deaths", "damage"];

    // Round number, phase ("buy", "combat", "round_end", "match_end") and side ("attack", "defense") of the running
    // match, as reported by the Live Engine. Empty values are removed.
    public void SetRoundProgress(int? round, string phase, string side)
    {
        if (round is int r && r > 0) values["round_number"] = r.ToString(); else values.Remove("round_number");
        if (phase.Length > 0) values["round_phase"] = phase; else values.Remove("round_phase");
        if (side.Length > 0) values["team_side"] = side; else values.Remove("team_side");
    }

    // The local player's K/D/A during the match. Missing parts stay missing; estimated values are flagged.
    public void SetLocalLiveKda(string self, int? kills, int? deaths, int? assists, bool estimated)
    {
        foreach (var player in players.Values)
        {
            if (!Text(player, "player_id").Equals(self, StringComparison.OrdinalIgnoreCase)) continue;
            if (kills is int k) player["kills"] = k; else player.Remove("kills");
            if (deaths is int d) player["deaths"] = d; else player.Remove("deaths");
            if (assists is int a) player["assists"] = a; else player.Remove("assists");
            if (estimated) player["kda_estimated"] = true; else player.Remove("kda_estimated");
        }
    }

    // When a refresh fails, the last confirmed roster stays on screen (labelled with its time) so one dropped
    // request does not blank the list or close the player the user is reading. This decides when it must go.
    // The same rule covers a 429 wait and a tab that was hidden. A healthy poll replaces the snapshot every 5 s
    // and one poll can take ~20 s (two 8 s remote calls plus the 4 s local presence call), so the answer must be
    // false for anything up to that, or the roster would blank on a single slow cycle.
    // TODO(human): choose the grace period. Too short flickers on slow polls; too long keeps showing a match
    // that may already be over. Return true once a snapshot of this age must be discarded.
    internal static bool IsExpired(TimeSpan age) => age > TimeSpan.FromSeconds(30);

    public void ReplaceRoster(LiveRosterMatch match, string self, string selfName, IReadOnlyList<Agent> agents)
    {
        Reset();
        values["match_id"] = match.MatchId; values["map"] = match.MapId; values["game_mode"] = match.ModeId; values["stage"] = "game";
        var team = match.Players.FirstOrDefault(p => p.Subject.Equals(self, StringComparison.OrdinalIgnoreCase))?.TeamId;
        var slot = 0;
        foreach (var p in match.Players.OrderBy(p => p.Subject, StringComparer.OrdinalIgnoreCase))
        {
            var isSelf = p.Subject.Equals(self, StringComparison.OrdinalIgnoreCase);
            var agent = agents.FirstOrDefault(a => a.Id.Equals(p.AgentId, StringComparison.OrdinalIgnoreCase))?.Name ?? "不明";
            var player = new JsonObject { ["player_id"] = p.Subject, ["name"] = isSelf ? selfName : p.Incognito ? "非表示" : $"{agent}（名前未取得）", ["character"] = agent, ["is_local"] = isSelf };
            if (!string.IsNullOrWhiteSpace(p.AgentId)) player["agent_id"] = p.AgentId;
            if (!string.IsNullOrEmpty(team) && !string.IsNullOrEmpty(p.TeamId)) player["teammate"] = p.TeamId.Equals(team, StringComparison.OrdinalIgnoreCase);
            if (p.AccountLevel is int level) player["account_level"] = level;
            players[(slot++).ToString()] = player;
        }
    }

    public void ReplacePregame(MatchSnapshot match, string self, string selfName, IReadOnlyList<Agent> agents)
    {
        Reset();
        values["match_id"] = match.Id; values["map"] = match.MapId; values["stage"] = "pregame";
        var allyNumber = 0;
        var slot = 0;
        foreach (var p in match.Allies.OrderBy(p => p.Subject, StringComparer.OrdinalIgnoreCase))
        {
            var isSelf = p.Subject.Equals(self, StringComparison.OrdinalIgnoreCase);
            var agent = string.IsNullOrWhiteSpace(p.CharacterID) ? "未選択" :
                agents.FirstOrDefault(a => a.Id.Equals(p.CharacterID, StringComparison.OrdinalIgnoreCase))?.Name ?? "不明";
            var selection = p.CharacterSelectionState switch { "locked" => "確定", "selected" => "選択中", _ => "未確定" };
            var player = new JsonObject
            {
                ["player_id"] = p.Subject, ["name"] = isSelf ? selfName : $"味方 {++allyNumber}",
                ["character"] = agent, ["teammate"] = true, ["is_local"] = isSelf, ["selection"] = selection
            };
            if (!string.IsNullOrWhiteSpace(p.CharacterID)) player["agent_id"] = p.CharacterID;
            players[(slot++).ToString()] = player;
        }
    }

    public static string Text(JsonObject value, string key)
    {
        if (!value.TryGetPropertyValue(key, out var node) || node is null) return "";
        return node is JsonValue item && item.TryGetValue<string>(out var text) ? text : node.ToJsonString();
    }
}
