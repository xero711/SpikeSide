using System.Text.Json;

namespace ValoAutoPick;

public sealed record LiveRecentRank(int Tier, int? Rating, int? PeakTier = null)
{
    public static string TierDisplayName(int tier) => tier switch
    {
        >= 0 and <= 2 => "ランクなし",
        >= 3 and <= 26 => $"{new[] { "アイアン", "ブロンズ", "シルバー", "ゴールド", "プラチナ", "ダイヤモンド", "アセンダント", "イモータル" }[(tier - 3) / 3]} {(tier - 3) % 3 + 1}",
        27 => "レディアント",
        _ => "ランク不明"
    };

    public string DisplayName => TierDisplayName(Tier);

    public int? EffectivePeakTier => PeakTier is >= 3 and <= 27
        ? Math.Max(PeakTier.Value, Tier is >= 3 and <= 27 ? Tier : 0)
        : (Tier is >= 3 and <= 27 ? Tier : null);

    public string? PeakDisplayName => EffectivePeakTier is int peak ? TierDisplayName(peak) : null;

    public static LiveRecentRank? Parse(JsonElement root, JsonElement? mmrRoot = null)
    {
        var peakFromMmr = mmrRoot is { ValueKind: JsonValueKind.Object } m ? ParsePeakTier(m) : null;
        var peakFromRoot = root.ValueKind == JsonValueKind.Object ? ParsePeakTier(root) : null;
        int? MergePeak(int? currentTier)
        {
            var best = Math.Max(peakFromMmr ?? 0, Math.Max(peakFromRoot ?? 0, currentTier is >= 3 and <= 27 ? currentTier.Value : 0));
            return best is >= 3 and <= 27 ? best : null;
        }

        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Matches", out var matches) &&
            matches.ValueKind == JsonValueKind.Array && matches.GetArrayLength() > 0)
        {
            var latest = matches[0];
            if (latest.ValueKind != JsonValueKind.Object || !latest.TryGetProperty("TierAfterUpdate", out var tierElement) ||
                tierElement.ValueKind != JsonValueKind.Number || !tierElement.TryGetInt32(out var tier) || tier is < 0 or > 27) return null;
            int? rating = latest.TryGetProperty("RankedRatingAfterUpdate", out var rr) && rr.ValueKind == JsonValueKind.Number &&
                rr.TryGetInt32(out var value) && value >= 0 ? value : null;
            return new(tier, rating, MergePeak(tier));
        }

        if (mmrRoot is { ValueKind: JsonValueKind.Object } mmrObj)
        {
            if (mmrObj.TryGetProperty("LatestCompetitiveUpdate", out var latestUpdate) &&
                latestUpdate.ValueKind == JsonValueKind.Object &&
                latestUpdate.TryGetProperty("TierAfterUpdate", out var latestTierEl) &&
                latestTierEl.ValueKind == JsonValueKind.Number &&
                latestTierEl.TryGetInt32(out var latestTier) && latestTier is >= 0 and <= 27)
            {
                int? latestRr = latestUpdate.TryGetProperty("RankedRatingAfterUpdate", out var rrEl) &&
                    rrEl.ValueKind == JsonValueKind.Number && rrEl.TryGetInt32(out var v) && v >= 0 ? v : null;
                return new(latestTier, latestRr, MergePeak(latestTier));
            }
            if (peakFromMmr is int seasonalPeak)
                return new(0, null, seasonalPeak);
        }

        return null;
    }

    public static int? ParsePeakTier(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var maxTier = 0;
        void Consider(int candidate)
        {
            if (candidate is >= 3 and <= 27 && candidate > maxTier) maxTier = candidate;
        }
        void ConsiderProperty(JsonElement obj, string name)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) &&
                prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
                Consider(val);
        }

        if (root.TryGetProperty("Matches", out var matches) && matches.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in matches.EnumerateArray())
            {
                ConsiderProperty(item, "TierAfterUpdate");
                ConsiderProperty(item, "TierBeforeUpdate");
            }
        }

        if (root.TryGetProperty("LatestCompetitiveUpdate", out var latest) && latest.ValueKind == JsonValueKind.Object)
        {
            ConsiderProperty(latest, "TierAfterUpdate");
            ConsiderProperty(latest, "TierBeforeUpdate");
        }

        if ((root.TryGetProperty("QueueSkills", out var skills) || root.TryGetProperty("queueSkills", out skills)) &&
            skills.ValueKind == JsonValueKind.Object &&
            (skills.TryGetProperty("competitive", out var comp) || skills.TryGetProperty("Competitive", out comp)) &&
            comp.ValueKind == JsonValueKind.Object &&
            (comp.TryGetProperty("SeasonalInfoBySeasonID", out var seasons) || comp.TryGetProperty("seasonalInfoBySeasonID", out seasons)) &&
            seasons.ValueKind == JsonValueKind.Object)
        {
            foreach (var seasonProp in seasons.EnumerateObject())
            {
                var season = seasonProp.Value;
                if (season.ValueKind != JsonValueKind.Object) continue;
                ConsiderProperty(season, "CompetitiveTier");
                ConsiderProperty(season, "competitiveTier");
                ConsiderProperty(season, "Rank");
                ConsiderProperty(season, "rank");
                if ((season.TryGetProperty("WinsByTier", out var winsByTier) || season.TryGetProperty("winsByTier", out winsByTier)) &&
                    winsByTier.ValueKind == JsonValueKind.Object)
                {
                    foreach (var tierEntry in winsByTier.EnumerateObject())
                    {
                        if (int.TryParse(tierEntry.Name, out var tierKey) &&
                            tierEntry.Value.ValueKind == JsonValueKind.Number &&
                            tierEntry.Value.TryGetInt32(out var wins) && wins > 0)
                            Consider(tierKey);
                    }
                }
            }
        }

        return maxTier is >= 3 and <= 27 ? maxTier : null;
    }
}

public sealed record WalletBalances(long? VP, long? RP, long? KC)
{
    public static WalletBalances Parse(JsonElement root)
    {
        var balances = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Balances", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        long? Read(string id) => balances.ValueKind == JsonValueKind.Object && balances.TryGetProperty(id, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
        return new(Read("85ad13f7-3d1b-5128-9eb2-7cd8ee0b5741"), Read("e59aa87c-4cbf-517a-5983-6e81511be9b7"), Read("85ca954a-41f2-ce94-9b45-8ca3dd39a00d"));
    }
}

public sealed record CompetitiveUpdate(string MatchId, int? RankedRatingEarned, int? RankedRatingAfterUpdate, int? TierAfterUpdate)
{
    public static IReadOnlyDictionary<string, CompetitiveUpdate> Parse(JsonElement root)
    {
        var result = new Dictionary<string, CompetitiveUpdate>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Matches", out var matches) || matches.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in matches.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("MatchID", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) continue;
            int? Read(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
            var matchId = id.GetString()!;
            result.TryAdd(matchId, new(matchId, Read("RankedRatingEarned"), Read("RankedRatingAfterUpdate"), Read("TierAfterUpdate")));
        }
        return result;
    }

    public static MatchDetailsData Attach(MatchDetailsData match, IReadOnlyDictionary<string, CompetitiveUpdate> updates) =>
        updates.TryGetValue(match.Info.MatchId, out var update) && match.Info.QueueId.Equals("competitive", StringComparison.OrdinalIgnoreCase)
            ? match with { CompetitiveUpdate = update } : match;
}

internal sealed class WishlistState
{
    public HashSet<string> SkinIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool NotificationsEnabled { get; set; } = true;
    public Dictionary<string, string> NotifiedCycles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class WishlistStorage(string path)
{
    public WishlistState Load()
    {
        try
        {
            var state = JsonSerializer.Deserialize<WishlistState>(File.ReadAllBytes(path)) ?? new();
            state.SkinIds = new(state.SkinIds ?? [], StringComparer.OrdinalIgnoreCase);
            state.NotifiedCycles = new(state.NotifiedCycles ?? [], StringComparer.OrdinalIgnoreCase);
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return new(); }
    }

    public void Save(WishlistState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(state)); File.Move(temporary, path, overwrite: true); }
        finally { try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    public static bool ShouldNotify(WishlistState state, string account, string cycle, bool hasMatches) =>
        state.NotificationsEnabled && hasMatches && (!state.NotifiedCycles.TryGetValue(account, out var previous) || previous != cycle);

    public static IReadOnlyList<string> MatchOffers(WishlistState state, IEnumerable<StorefrontOffer> offers, Func<string, string?> skinForItem) =>
        offers.Select(offer => skinForItem(offer.ItemId)).Where(id => id is not null && state.SkinIds.Contains(id))
            .Select(id => id!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
}
