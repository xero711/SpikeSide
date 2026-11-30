using ValoAutoPick;

if (args.Contains("--probe-live-names"))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var api = new RiotApi();
    await api.EnsureConnected("auto", timeout.Token);
    var names = await api.GetPlayerNames([api.Subject], timeout.Token);
    Console.WriteLine($"Name service: selfReturned={names.ContainsKey(api.Subject)}");
    var rank = await api.GetPlayerRecentRank(api.Subject, timeout.Token);
    Console.WriteLine($"Recent competitive rank: available={rank != null}");
    return 0;
}

if (args.Contains("--probe-live-match"))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var api = new RiotApi();
    await api.EnsureConnected("auto", timeout.Token);
    var agents = AgentCatalog.ParseCatalogue(File.ReadAllText("src/ValoAutoPick/agents.json"), trustBaseContent: true);
    var coreId = await api.GetCoreMatchId(timeout.Token);
    var pregameId = coreId == null ? await api.GetMatchId(timeout.Token) : null;
    Console.WriteLine($"Connected: running={RiotApi.IsValorantRunning()}, region={api.RegionLabel}, coreMatch={coreId != null}, pregameMatch={pregameId != null}");
    var trackerSnapshot = await LiveTrackerReader.ReadAsync(api, api.Subject, timeout.Token);
    Console.WriteLine($"Tracker: phase={(trackerSnapshot.Game != null ? "game" : trackerSnapshot.Pregame != null ? "pregame" : "waiting")}, players={trackerSnapshot.Game?.Players.Count ?? trackerSnapshot.Pregame?.Allies.Count ?? 0}");
    if (coreId != null)
    {
        var roster = await api.GetCoreLiveRoster(coreId, timeout.Token);
        if (roster != null)
        {
            var score = await api.GetLocalLiveScore(roster.MapId, timeout.Token);
            var state = new LiveMatchState();
            state.ReplaceRoster(roster, api.Subject, "Self", agents);
            if (score is { } s) state.SetScore(s.Allies, s.Enemies);
            Console.WriteLine($"Live Match: map={MapCatalog.Name(roster.MapId)} ({roster.MapId}), mode={roster.ModeId}, players={roster.Players.Count}, score={(score is { } sc ? $"{sc.Allies}:{sc.Enemies}" : "none")}");
            foreach (var pair in state.Players)
                Console.WriteLine($"  slot={pair.Key} agent={LiveMatchState.Text(pair.Value, "character")} team={LiveMatchState.Text(pair.Value, "teammate")} level={LiveMatchState.Text(pair.Value, "account_level")} label={LiveMatchState.Text(pair.Value, "name")}");
        }
    }
    return 0;
}
if (args.Contains("--probe-browser-owned-agents"))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await using var browser = new PersistentBrowser();
    var auth = await new SystemBrowserAuth(AuthFlow.NewState(), silent: true).Run((url, _) => browser.Open(url, true), timeout.Token);
    if (auth == null) throw new InvalidOperationException("The saved browser session could not be restored");
    using var api = new RiotApi();
    await api.Login(auth, "auto", timeout.Token);
    var owned = await api.GetOwnedAgents(timeout.Token);
    Console.WriteLine($"Browser login and owned-agent API succeeded; {owned.Count} agents available including base agents");
    return 0;
}
if (args.Contains("--probe-owned-agents"))
{
    using var api = new RiotApi();
    await api.EnsureConnected("auto", CancellationToken.None);
    var owned = await api.GetOwnedAgents(CancellationToken.None);
    var agents = System.Text.Json.JsonSerializer.Deserialize<List<Agent>>(File.ReadAllText("src/ValoAutoPick/agents.json"))!;
    var ownedNames = agents.Where(agent => owned.Contains(agent.Id)).Select(agent => agent.Name).ToArray();
    var unavailableNames = agents.Where(agent => !owned.Contains(agent.Id)).Select(agent => agent.Name).ToArray();
    Console.WriteLine($"Owned catalogue matches: {ownedNames.Length}; remaining catalogue entries: {unavailableNames.Length}; unknown returned IDs: {owned.Count - ownedNames.Length}");
    Console.WriteLine("Default agents in returned list: " + string.Join(", ", new[] { "ブリムストーン", "フェニックス", "セージ", "ソーヴァ", "ジェット" }.Where(ownedNames.Contains)));
    return 0;
}

var tests = new List<(string, Func<Task>)>();
var now = DateTimeOffset.UtcNow;
Settings Config() => new() { AgentId = "agent-a" };
void Equal<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual}"); }
tests.Add(("browser selection falls back when the default is missing, unsupported or blocked", () => {
    var missing = @"C:\Missing\brave.exe";
    var unsupported = @"C:\Browser\other.exe";
    var blocked = @"C:\Browser\chrome.exe";
    var edge = @"C:\Browser\msedge.exe";
    var selected = IsolatedBrowser.SelectBrowser([missing, unsupported, blocked, edge], p => p != missing, (kind, _) => kind == IsolatedBrowser.BrowserKind.Chromium);
    Equal(edge, selected.Executable); Equal(IsolatedBrowser.BrowserKind.Edge, selected.Kind);
    Equal(blocked, IsolatedBrowser.SelectBrowser([blocked, edge], _ => true, (_, _) => false).Executable);
    try { IsolatedBrowser.SelectBrowser([missing, unsupported], p => p != missing, (_, _) => false); throw new Exception("Accepted no usable browser"); }
    catch (BrowserIsolationException) { }
    return Task.CompletedTask;
}));
tests.Add(("live tracker merges event updates and clears old match players", () => {
    var state = new LiveMatchState();
    state.Apply("""{"info":{"match_info":{"map":"Ascent","match_id":"one","roster_0":"{\"name\":\"Jett\",\"player_id\":\"p1\",\"teammate\":true}"}}}""");
    state.Apply("""{"feature":"match_info","category":"match_info","key":"scoreboard_0","data":"{\"player_id\":\"p1\",\"kills\":11,\"deaths\":5}"}""");
    state.Apply("""{"events":[{"name":"match_start","data":""}]}""");
    Equal("Jett", LiveMatchState.Text(state.Players["0"], "name"));
    Equal("11", LiveMatchState.Text(state.Players["0"], "kills"));
    state.Apply("""{"events":[{"name":"match_end","data":""}]}""");
    Equal(true, state.MatchEnded);
    state.Apply("""{"feature":"match_info","key":"match_id","value":"two"}""");
    Equal(0, state.Players.Count); Equal(false, state.MatchEnded);
    state.Apply("""{"key":"scoreboard_1","data":"not json"}""");
    Equal(0, state.Players.Count);
    return Task.CompletedTask;
}));
tests.Add(("storefront accepts absent accessories and null offer arrays", () => {
    const string payload = """{"SkinsPanelLayout":{"SingleItemStoreOffers":null,"SingleItemOffersRemainingDurationInSeconds":0},"AccessoryStore":null,"FeaturedBundle":{"Bundles":null,"BundleRemainingDurationInSeconds":0},"BonusStore":{"BonusStoreOffers":null,"BonusStoreRemainingDurationInSeconds":0}}""";
    var parsed = StorefrontParser.Parse(payload);
    Equal(0, parsed.DailySkins.Offers.Count); Equal(0, parsed.Accessories.Offers.Count);
    Equal(0, parsed.FeaturedBundles.Bundles.Count); Equal(0, parsed.NightMarket!.Offers.Count);
    var withAccessories = payload.Replace("\"AccessoryStore\":null", "\"AccessoryStore\":{\"AccessoryStoreOffers\":null,\"AccessoryStoreRemainingDurationInSeconds\":0}");
    Equal(0, StorefrontParser.Parse(withAccessories).Accessories.Offers.Count);
    return Task.CompletedTask;
}));
tests.Add(("log tail does not reuse stale startup state", () => {
    var path = Path.GetTempFileName();
    try {
        File.WriteAllText(path, "LogGameFlowStateManager: Broadcasting state changed to MainMenu\n" + new string('x', 600000));
        Equal<string?>(null, RiotApi.GameFlowStateFromLog(RiotApi.ReadTailShared(path, 512 * 1024)));
        File.AppendAllText(path, "\nLogGameFlowStateManager: Broadcasting state changed to Pregame\n");
        Equal("Pregame", RiotApi.GameFlowStateFromLog(RiotApi.ReadTailShared(path, 512 * 1024)));
    } finally { File.Delete(path); }
    return Task.CompletedTask;
}));
tests.Add(("match history requests an exclusive end index", async () => {
    var transport = new Transport();
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    await api.GetMatchHistory(0, 10, default);
    Equal("?startIndex=0&endIndex=10", transport.Calls[^1].Uri.Query);
    await api.GetMatchHistory(10, 10, default);
    Equal("?startIndex=10&endIndex=20", transport.Calls[^1].Uri.Query);
    transport.HistoryResponse = """{"Total":11,"History":[{"MatchID":"bad","GameStartTime":1},{"MatchID":"22222222-2222-2222-2222-222222222222","GameStartTime":1}]}""";
    var page = await api.GetMatchHistory(0, 10, default);
    Equal(1, page.Entries.Count); Equal(2, page.RawCount); Equal<int?>(11, page.Total);
}));
tests.Add(("wallet and competitive updates use authenticated player-data endpoints", async () => {
    var transport = new Transport(); using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    await api.GetWallet(default);
    Equal("pd.na.a.pvp.net", transport.Calls[^1].Uri.Host);
    Equal("/store/v1/wallet/11111111-1111-1111-1111-111111111111", transport.Calls[^1].Uri.AbsolutePath);
    Equal(HttpMethod.Get, transport.Calls[^1].Method); Equal("Bearer fake-access", transport.Calls[^1].Authorization);
    await api.GetCompetitiveUpdates(default);
    Equal("pd.na.a.pvp.net", transport.Calls[^1].Uri.Host);
    Equal("/mmr/v1/players/11111111-1111-1111-1111-111111111111/competitiveupdates", transport.Calls[^1].Uri.AbsolutePath);
    Equal("?startIndex=0&endIndex=20&queue=competitive", transport.Calls[^1].Uri.Query);
}));
tests.Add(("match history paging handles refresh, short pages and server totals", () => {
    Equal((10, false), MatchHistoryPaging.Advance(0, true, true, 0, 10, 0, null));
    Equal((10, false), MatchHistoryPaging.Advance(0, true, true, 0, 10, 9, null));
    Equal((10, true), MatchHistoryPaging.Advance(0, true, true, 0, 10, 10, null));
    Equal((20, false), MatchHistoryPaging.Advance(10, true, false, 10, 10, 7, null));
    Equal((20, true), MatchHistoryPaging.Advance(10, true, false, 10, 10, 10, 21));
    Equal((20, false), MatchHistoryPaging.Advance(10, true, false, 10, 10, 10, 20));
    Equal((20, false), MatchHistoryPaging.Advance(20, false, true, 0, 10, 10, null));
    return Task.CompletedTask;
}));
tests.Add(("trial reconciles read-only machine records and persists user replicas", () => {
    var folder = Path.Combine(Path.GetTempPath(), "SpikeSide-trial-readonly-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "usage.json");
    try {
        var initial = new TrialUsage(path, true);
        Equal(true, initial.Reserve("first"));
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        File.SetAttributes(path + ".machine", File.GetAttributes(path + ".machine") | FileAttributes.ReadOnly);
        var reopened = new TrialUsage(path, true);
        Equal(2, reopened.Remaining());
        Equal(true, reopened.Reserve("second"));
        Equal(1, new TrialUsage(path, true).Remaining());
        Equal(true, reopened.Reserve("third"));
        Equal(false, reopened.Reserve("fourth"));
    } finally {
        if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
        if (File.Exists(path + ".machine")) File.SetAttributes(path + ".machine", FileAttributes.Normal);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }
    return Task.CompletedTask;
}));
tests.Add(("archive skips malformed match alongside valid matches", () => {
    var root = Path.Combine(Path.GetTempPath(), "SpikeSide-archive-" + Guid.NewGuid().ToString("N"));
    var subject = Guid.NewGuid().ToString();
    try {
        var archive = new MatchHistoryArchive(root);
        var match = MatchDetailsParser.Parse("""{"matchInfo":{"matchId":"valid"},"players":[],"teams":[],"roundResults":[]}""").Match!;
        archive.Save(subject, [MatchAnalyticsEngine.Analyze(match)], new Dictionary<string,string>(), default);
        var folder = Path.Combine(root, subject, "matches");
        var path = Directory.GetFiles(folder, "*.json").Single();
        var damaged = File.ReadAllText(path).Replace("\"Teams\":[]", "\"Teams\":null");
        var damagedId = "broken";
        var damagedName = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(damagedId.ToUpperInvariant()))) + ".json";
        File.WriteAllText(Path.Combine(folder, damagedName), damaged.Replace("\"valid\"", "\"broken\""));
        var loaded = archive.Load(subject, default);
        Equal(1, loaded.Matches.Count); Equal(1, loaded.UnreadableCount);
    } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    return Task.CompletedTask;
}));
tests.Add(("theme settings default, normalize, and survive JSON round trip", () => {
    Equal("dark", Storage.Parse("{}").Theme);
    Equal("dark", Storage.Parse("{\"Theme\":\"invalid\"}").Theme);
    var settings = Storage.Parse("{\"Theme\":\"LIGHT\",\"StartOnLaunch\":true}");
    Equal("light", settings.Theme); Equal(true, settings.StartOnLaunch);
    var restored = Storage.Parse(System.Text.Json.JsonSerializer.Serialize(settings));
    Equal("light", restored.Theme); Equal(true, restored.StartOnLaunch);
    return Task.CompletedTask;
}));
tests.Add(("round parsing merges duplicate kills and analyzes damage and first kills", () => {
    const string json = """
    {"matchInfo":{"matchId":"sample","queueID":"competitive"},
     "players":[{"subject":"a","teamId":"Blue","stats":{"kills":1,"deaths":0,"roundsPlayed":2}},
                {"subject":"b","teamId":"Red","stats":{"kills":0,"deaths":1,"roundsPlayed":2}}],
     "teams":[{"teamId":"Blue","won":true},{"teamId":"Red","won":false}],
     "kills":[{"round":0,"killer":"a","victim":"b","roundTime":120,"finishingDamage":{"damageItem":"weapon"}}],
     "roundResults":[
       {"roundNum":1,"playerStats":[{"subject":"a","damage":[]}]},
       {"roundNum":0,"winningTeam":"Blue","playerStats":[
         {"subject":"a","kills":[{"victim":"b","roundTime":120,"finishingDamage":{"damageItem":"weapon"}}],
          "damage":[{"receiver":"b","damage":100,"headshots":1,"bodyshots":3,"legshots":0}]},
         {"subject":"b"}],
        "kills":[{"killer":"a","victim":"b","roundTime":120,"finishingDamage":{"damageItem":"weapon"}}]}
     ]}
    """;
    var parsed = MatchDetailsParser.Parse(json).Match ?? throw new Exception("Match did not parse");
    Equal(2, parsed.Rounds.Count); Equal<int?>(0, parsed.Rounds[0].RoundNum);
    Equal(1, parsed.Rounds[0].Kills.Count); Equal(1, parsed.Rounds[0].Damage.Count);
    var analysis = MatchAnalyticsEngine.Analyze(parsed);
    Equal(true, analysis.HasKillTimeline); Equal("a", analysis.Rounds[0].FirstKiller);
    var a = analysis.FindPlayer("a")!; var b = analysis.FindPlayer("b")!;
    Equal<int?>(100, a.DamageDealt); Equal<int?>(100, b.DamageReceived);
    Equal<int?>(1, a.FirstKills); Equal<int?>(1, b.FirstDeaths);
    Equal(1, a.WeaponKills.Single().Kills);
    var history = MatchAnalyticsEngine.AnalyzeHistory([analysis, analysis], "a", "competitive");
    Equal(1, history.MatchCount); Equal(1, history.Wins); Equal<double?>(1, history.OverallKillDeathRatio);
    Equal(0, MatchAnalyticsEngine.AnalyzeHistory([analysis], "a", "deathmatch").MatchCount);
    return Task.CompletedTask;
}));
tests.Add(("local client region and version resolution preserve deployment, log and PBE fallbacks", () => {
    using var game = System.Text.Json.JsonDocument.Parse("""{"version":"release-10.01","launchConfiguration":{"arguments":["-ares-deployment=latam"]}}""");
    Equal(("latam", "na"), RiotApi.ResolveLocalRegion(game.RootElement, "auto", ""));
    Equal(("eu", "eu"), RiotApi.ResolveLocalRegion(game.RootElement, "eu", ""));
    Equal("release-10.01", RiotApi.ResolveLocalVersion(game.RootElement, "CI server version: release-old"));
    using var fallback = System.Text.Json.JsonDocument.Parse("""{"version":"unknown","patchlineId":"pbe"}""");
    using var noDeployment = System.Text.Json.JsonDocument.Parse("{}");
    const string log = "https://glz-ap-1.ap.a.pvp.net CI server version: release-log";
    Equal(("na", "pbe"), RiotApi.ResolveLocalRegion(fallback.RootElement, "auto", log));
    Equal(("ap", "ap"), RiotApi.ResolveLocalRegion(noDeployment.RootElement, "auto", log));
    Equal("release-log", RiotApi.ResolveLocalVersion(fallback.RootElement, log));
    return Task.CompletedTask;
}));
tests.Add(("trial persists three distinct matches and denies a fourth after reopening", async () => {
    var folder = Path.Combine(Path.GetTempPath(), "QuickPickerTrialTest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "usage.json");
    try {
        var usage = new TrialUsage(path); Equal(3, usage.Remaining());
        var api = new Fake(); string? status = null;
        var engine = new PickEngine(api, message => status = message, authorizePick: id => new TrialUsage(path).Reserve(id) ? null : "exhausted");
        await engine.Tick(Config(), now, default); Equal(1, api.Locks); Equal(2, new TrialUsage(path).Remaining());
        Equal(true, new TrialUsage(path).Reserve("match-1")); Equal(2, new TrialUsage(path).Remaining());
        Equal(true, new TrialUsage(path).CanUse("match-2")); Equal(2, new TrialUsage(path).Remaining());
        for (var i = 2; i <= 4; i++) { api.MatchId = "match-" + i; api.SelfState = ""; await engine.Tick(Config(), now, default); }
        Equal(3, api.Locks); Equal(0, new TrialUsage(path).Remaining()); Equal("exhausted", status);
        Equal(true, new TrialUsage(path).Reserve("match-3")); Equal(false, new TrialUsage(path).Reserve("match-5"));
        Equal(true, new TrialUsage(path).CanUse("match-3")); Equal(false, new TrialUsage(path).CanUse("match-5"));
    } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}));
tests.Add(("trial exhaustion is shown consistently even after a fourth match is polled again", async () => {
    var api = new Fake { MatchId = "fourth", SelfState = "locked" }; var messages = new List<string>();
    var engine = new PickEngine(api, messages.Add, checkMatchAllowed: _ => "製品版をご利用ください");
    await engine.Tick(Config(), now, default); await engine.Tick(Config(), now.AddSeconds(1), default);
    Equal("製品版をご利用ください", messages[^1]); Equal("製品版をご利用ください", messages[^2]); Equal(0, api.Selects); Equal(0, api.Locks);
}));
tests.Add(("unowned agent never consumes a trial or sends a pick", async () => {
    var api = new Fake(); var reservations = 0; string message = "";
    var engine = new PickEngine(api, value => message = value, authorizePick: _ => { reservations++; return null; }, agentAllowed: _ => false);
    await engine.Tick(Config(), now, default);
    Equal(0, reservations); Equal(0, api.Selects); Equal(0, api.Locks); Equal(true, message.Contains("未解放"));
}));
tests.Add(("owned agent response uses the account shard and includes five base agents", async () => {
    var transport = new Transport { OwnedAgentsResponse = """{"ItemTypeID":"01bb38e1-da47-4e6a-9b3d-945fe4655707","Entitlements":[{"ItemID":"707eab51-4836-f488-046a-cda6bf494859"}]}""" };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    var owned = await api.GetOwnedAgents(default);
    Equal(6, owned.Count); Equal(true, owned.Contains("707eab51-4836-f488-046a-cda6bf494859"));
    Equal(true, owned.Contains("add6443a-41bd-e414-f6ad-e58d267f4e95"));
    Equal("pd.na.a.pvp.net", transport.Calls[^1].Uri.Host);
    Equal(true, transport.Calls[^1].Uri.AbsolutePath.EndsWith("/01bb38e1-da47-4e6a-9b3d-945fe4655707"));
    Equal("Bearer fake-access", transport.Calls[^1].Authorization); Equal("fake-entitlement", transport.Calls[^1].Entitlement);
    api.Logout(); try { await api.GetOwnedAgents(default); throw new Exception("Allowed access after logout"); } catch (InvalidOperationException) { }
}));
tests.Add(("agent ownership accepts grouped response and rejects malformed data", () => {
    using var grouped = System.Text.Json.JsonDocument.Parse("""{"EntitlementsByTypes":[{"ItemTypeID":"01bb38e1-da47-4e6a-9b3d-945fe4655707","Entitlements":[{"ItemID":"707eab51-4836-f488-046a-cda6bf494859"}]}]}""");
    Equal(1, RiotApi.ParseOwnedAgents(grouped.RootElement).Count);
    using var malformed = System.Text.Json.JsonDocument.Parse("""{"Entitlements":[{"ItemID":"invalid"}]}""");
    try { RiotApi.ParseOwnedAgents(malformed.RootElement); throw new Exception("Accepted malformed ownership"); } catch (InvalidDataException) { }
    var extraBase = new Agent("11111111-2222-3333-4444-555555555555", "追加基本", "", IsBaseContent: true);
    Equal(true, AgentAccess.WithBaseAgents([], [extraBase]).Contains(extraBase.Id));
    return Task.CompletedTask;
}));
tests.Add(("trial charges once before a failed select and rejects damaged records", async () => {
    var folder = Path.Combine(Path.GetTempPath(), "QuickPickerTrialTest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "usage.json");
    try {
        var usage = new TrialUsage(path); var api = new Fake { SelectError = 400 };
        var engine = new PickEngine(api, _ => { }, authorizePick: id => usage.Reserve(id) ? null : "exhausted");
        await engine.Tick(Config(), now, default); await engine.Tick(Config(), now, default);
        Equal(2, usage.Remaining()); Equal(2, api.Selects); Equal(0, api.Locks);
        File.WriteAllText(path, "invalid");
        try { usage.Reserve("other"); throw new Exception("Accepted damaged record"); } catch (System.Security.Cryptography.CryptographicException) { }
    } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}));
tests.Add(("trial restores deleted and rolled-back copies without restoring attempts", () => {
    var folder = Path.Combine(Path.GetTempPath(), "QuickPickerTrialTest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "usage.json");
    try {
        var usage = new TrialUsage(path);
        Equal(true, usage.Reserve("first"));
        var oldLegacy = File.ReadAllBytes(path);
        var oldMirror = File.ReadAllBytes(path + ".machine");
        Equal(true, usage.Reserve("second"));
        File.WriteAllBytes(path, oldLegacy);
        File.WriteAllBytes(path + ".machine", oldMirror);
        File.Delete(path + ".user");
        Equal(1, new TrialUsage(path).Remaining());
        Equal(true, File.Exists(path + ".user"));
        Equal(true, new TrialUsage(path).Reserve("third"));
        File.Delete(path);
        File.Delete(path + ".machine");
        Equal(0, new TrialUsage(path).Remaining());
        Equal(false, new TrialUsage(path).Reserve("fourth"));
    } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    return Task.CompletedTask;
}));
tests.Add(("trial imports old records and rejects corrupted protected copies", () => {
    var folder = Path.Combine(Path.GetTempPath(), "QuickPickerTrialTest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "usage.json");
    try {
        Directory.CreateDirectory(folder);
        var oldHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("old-match")));
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new[] { oldHash }));
        var usage = new TrialUsage(path); Equal(2, usage.Remaining());
        Equal(true, usage.Reserve("old-match")); Equal(2, usage.Remaining());
        var migrated = File.ReadAllBytes(path);
        if (migrated[0] == (byte)'[') throw new Exception("Legacy trial record was not protected");
        File.WriteAllText(path + ".registry", "invalid");
        try { usage.Reserve("new-match"); throw new Exception("Accepted corrupted protected record"); }
        catch (System.Security.Cryptography.CryptographicException) { }
        Equal(true, migrated.SequenceEqual(File.ReadAllBytes(path)));
    } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    return Task.CompletedTask;
}));
tests.Add(("all supported modes map IDs resolve to names", () => {
    foreach (var (key, name) in new[] { ("HURM_Alley", "ディストリクト"), ("HURM_Bowl", "カスバ"), ("HURM_Helix", "ドリフト"), ("HURM_HighTide", "グリッチ"), ("HURM_Yard", "ピアッツァ") })
        Equal(name, MapCatalog.Name("/Game/Maps/Mode/" + key));
    Equal(MapCatalog.Maps.Length, MapCatalog.Maps.Select(m => m.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count()); return Task.CompletedTask;
}));
tests.Add(("map override is selected, displayed and locked", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent" }; var config = Config(); config.MapAgents["ascent"] = "agent-b"; string seen = "";
    await new PickEngine(api, _ => { }, mapChanged: map => seen = map).Tick(config, now, default);
    Equal("agent-b", api.Selected); Equal(1, api.Locks); Equal("アセント", MapCatalog.Name(seen));
}));
tests.Add(("missing map waits, unknown map uses default", async () => {
    var api = new Fake(); var config = Config(); config.MapAgents["Ascent"] = "agent-b"; var engine = new PickEngine(api, _ => { });
    await engine.Tick(config, now, default); Equal(0, api.Selects);
    api.MapId = "/Game/Maps/NewMap/NewMap"; await engine.Tick(config, now, default); Equal("agent-a", api.Selected);
}));
tests.Add(("map configuration normalizes and preserves legacy default", () => {
    var id = Guid.NewGuid().ToString(); var agent = Guid.NewGuid().ToString();
    var settings = Storage.Parse("{\"AgentId\":\"" + id + "\",\"MapAgents\":{\"/Game/Maps/Ascent/Ascent\":\"" + agent + "\",\"Bad\":\"bad\"}}");
    Equal(id, settings.AgentId); Equal(agent, settings.MapAgents["ascent"]); Equal(1, settings.MapAgents.Count); return Task.CompletedTask;
}));
tests.Add(("map events reset on new matches and when leaving pregame", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent", State = "provisioned" }; var changes = new List<string>();
    var engine = new PickEngine(api, _ => { }, mapChanged: changes.Add);
    await engine.Tick(Config(), now, default); Equal("", changes[0]); Equal("Ascent", MapCatalog.Key(changes[1]));
    api.MatchId = "match-2"; api.MapId = "/Game/Maps/Bonsai/Bonsai";
    await engine.Tick(Config(), now, default); Equal("", changes[2]); Equal("Bonsai", MapCatalog.Key(changes[3]));
    api.MatchId = null; await engine.Tick(Config(), now, default); Equal(4, changes.Count);
    await engine.Tick(Config(), now.AddSeconds(6), default); Equal("", changes[4]);
}));
tests.Add(("auto queue map observer displays match and never picks", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent" }; var changes = new List<string>(); var observer = new MapObserver(api, changes.Add);
    await observer.Tick(default); Equal("Ascent", MapCatalog.Key(changes[^1])); Equal(0, api.Selects); Equal(0, api.Locks);
    api.MatchId = null; await observer.Tick(default, now); Equal("Ascent", MapCatalog.Key(changes[^1]));
    await observer.Tick(default, now.AddSeconds(6)); Equal("", changes[^1]);
}));
tests.Add(("completed match can restore map display after monitoring resumes", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent" }; var changes = new List<string>(); var engine = new PickEngine(api, _ => { }, mapChanged: changes.Add);
    await engine.Tick(Config(), now, default); changes.Clear(); await engine.Tick(Config(), now, default);
    Equal("Ascent", MapCatalog.Key(changes[^1])); Equal(1, api.Locks);
}));
tests.Add(("pregame map remains during transition and core game then clears in lobby", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent", State = "provisioned" }; var seen = new List<string>(); var engine = new PickEngine(api, _ => { }, mapChanged: seen.Add);
    await engine.Tick(Config(), now, default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    api.MatchId = null; api.PartyState = "MATCHMADE_GAME_STARTING";
    await engine.Tick(Config(), now.AddSeconds(2), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    await engine.Tick(Config(), now.AddSeconds(15), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    api.CoreMatchId = "match-1"; api.PartyState = "IN_GAME";
    await engine.Tick(Config(), now.AddSeconds(17), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    await engine.Tick(Config(), now.AddMinutes(5), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    api.CoreMatchId = null; api.PartyState = "DEFAULT"; api.LocalFlow = "MainMenu";
    await engine.Tick(Config(), now.AddMinutes(5).AddSeconds(2), default); Equal("", seen[^1]);
}));
tests.Add(("match-ended callback fires once only after a confirmed core-game return", async () => {
    var api = new Fake { MatchId = null, CoreMatchId = "match-1", PartyState = "IN_GAME" }; var count = 0;
    var lifecycle = new MapLifecycle(api, null, () => count++);
    await lifecycle.ObserveWithoutPregame(now, default); Equal(true, lifecycle.InCoreGame); Equal(0, count);
    api.CoreMatchId = null; api.PartyState = "DEFAULT"; api.LocalFlow = "MainMenu";
    await lifecycle.ObserveWithoutPregame(now.AddSeconds(2), default); Equal(1, count);
    await lifecycle.ObserveWithoutPregame(now.AddSeconds(4), default); Equal(1, count);
}));
tests.Add(("queue-only observer retains map during match and clears after return", async () => {
    var api = new Fake { MapId = "/Game/Maps/Pitt/Pitt" }; var seen = new List<string>(); var observer = new MapObserver(api, seen.Add);
    await observer.Tick(default, now); api.MatchId = null; api.CoreMatchId = "match-1"; api.PartyState = "IN_GAME";
    await observer.Tick(default, now.AddSeconds(2)); Equal("Pitt", MapCatalog.Key(seen[^1]));
    api.CoreMatchId = null; await observer.Tick(default, now.AddSeconds(4)); Equal("Pitt", MapCatalog.Key(seen[^1]));
    api.PartyState = "DEFAULT"; api.LocalFlow = "MainMenu"; await observer.Tick(default, now.AddSeconds(6)); Equal("", seen[^1]);
    Equal(0, api.Selects); Equal(0, api.Locks);
}));
tests.Add(("start monitoring during game retrieves core map and retries unavailable data", async () => {
    var api = new Fake { MatchId = null, CoreMatchId = "core-1", PartyState = "IN_GAME" }; var seen = new List<string>(); var engine = new PickEngine(api, _ => { }, mapChanged: seen.Add);
    await engine.Tick(Config(), now, default); Equal(0, seen.Count);
    api.CoreMapId = "/Game/Maps/Port/Port"; await engine.Tick(Config(), now.AddSeconds(2), default); Equal("Port", MapCatalog.Key(seen[^1])); Equal(0, api.Locks);
    api.CoreMatchId = null; api.PartyState = null; await engine.Tick(Config(), now.AddSeconds(4), default); Equal("Port", MapCatalog.Key(seen[^1]));
    api.PartyState = "DEFAULT"; api.LocalFlow = "MainMenu"; await engine.Tick(Config(), now.AddSeconds(6), default); Equal("", seen[^1]);
}));
tests.Add(("core-game API reads match ID map and current party state", async () => {
    var transport = new Transport { PregameAvailable = false, CoregameAvailable = true }; using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    var coreId = await api.GetCoreMatchId(default); Equal("22222222-2222-2222-2222-222222222222", coreId);
    Equal("/Game/Maps/Ascent/Ascent", await api.GetCoreMapId(coreId!, default)); Equal("DEFAULT", await api.GetPartyState(default));
    transport.CoregameAvailable = false; Equal<string?>(null, await api.GetCoreMatchId(default));
}));
tests.Add(("live roster preserves privacy flags and rejects a different match", () => {
    const string id = "22222222-2222-2222-2222-222222222222";
    using var json = System.Text.Json.JsonDocument.Parse("""{"MatchID":"22222222-2222-2222-2222-222222222222","MapID":"Ascent","ModeID":"competitive","Players":[{"Subject":"11111111-1111-1111-1111-111111111111","TeamID":"Blue","CharacterID":"agent-a","PlayerIdentity":{"Incognito":true,"HideAccountLevel":true,"AccountLevel":99}},{"Subject":"33333333-3333-3333-3333-333333333333","TeamID":"Red","CharacterID":"agent-b","PlayerIdentity":{"Incognito":false,"HideAccountLevel":false,"AccountLevel":21}},{"Subject":"44444444-4444-4444-4444-444444444444","IsCoach":true}]}""");
    var match = RiotApi.ParseCoreLiveRoster(json.RootElement, id);
    Equal(2, match.Players.Count); Equal(true, match.Players[0].Incognito); Equal<int?>(null, match.Players[0].AccountLevel);
    Equal(false, match.Players[1].Incognito); Equal<int?>(21, match.Players[1].AccountLevel);
    var state = new LiveMatchState();
    state.ReplaceRoster(match, "33333333-3333-3333-3333-333333333333", "自分", [new Agent("agent-a", "ジェット", ""), new Agent("agent-b", "セージ", "")]);
    Equal("非表示", LiveMatchState.Text(state.Players["0"], "name")); Equal("自分", LiveMatchState.Text(state.Players["1"], "name"));
    Equal("", LiveMatchState.Text(state.Players["0"], "account_level")); Equal("21", LiveMatchState.Text(state.Players["1"], "account_level"));
    Equal("agent-a", LiveMatchState.Text(state.Players["0"], "agent_id")); Equal("agent-b", LiveMatchState.Text(state.Players["1"], "agent_id"));
    Equal("false", LiveMatchState.Text(state.Players["0"], "teammate")); Equal("true", LiveMatchState.Text(state.Players["1"], "teammate"));
    var failed = false; try { RiotApi.ParseCoreLiveRoster(json.RootElement, "another"); } catch (InvalidDataException) { failed = true; }
    Equal(true, failed); return Task.CompletedTask;
}));
tests.Add(("live tracker moves from pregame to core game and then clears", async () => {
    var source = new FakeLiveTrackerSource();
    var agents = new[] { new Agent("agent-a", "ジェット", "デュエリスト") };
    source.PregameId = "pregame";
    source.Pregame = new MatchSnapshot("pregame", "character_select_active", [new Player("self", "agent-a", "locked"), new Player("ally", "", "")], "Ascent");
    var first = await LiveTrackerReader.ReadAsync(source, "self", default);
    Equal(true, first.Pregame != null); Equal<LiveRosterMatch?>(null, first.Game);
    var state = new LiveMatchState(); state.ReplacePregame(first.Pregame!, "self", "自分#JP", agents);
    Equal("pregame", state.Values["stage"]); Equal(2, state.Players.Count);
    var self = state.Players.Values.Single(p => LiveMatchState.Text(p, "player_id") == "self");
    var ally = state.Players.Values.Single(p => LiveMatchState.Text(p, "player_id") == "ally");
    Equal("自分#JP", LiveMatchState.Text(self, "name")); Equal("確定", LiveMatchState.Text(self, "selection"));
    Equal("未選択", LiveMatchState.Text(ally, "character")); Equal("未確定", LiveMatchState.Text(ally, "selection"));
    Equal("agent-a", LiveMatchState.Text(self, "agent_id")); Equal("", LiveMatchState.Text(ally, "agent_id"));
    state.ApplyNames(new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase) { ["ally"] = ("Player", "JP1"), ["not-in-match"] = ("Other", "1") });
    Equal("Player#JP1", LiveMatchState.Text(ally, "name")); Equal(2, state.Players.Count);
    source.CoreId = "game";
    source.Game = new LiveRosterMatch("game", "Ascent", "competitive", [new LiveRosterPlayer("self", "Blue", "agent-a", false, true, null)]);
    var second = await LiveTrackerReader.ReadAsync(source, "self", default);
    Equal(true, second.Game != null); Equal<MatchSnapshot?>(null, second.Pregame);
    state.ReplaceRoster(second.Game!, "self", "自分#JP", agents); Equal("game", state.Values["stage"]); Equal(1, state.Players.Count);
    source.CoreId = null; source.PregameId = null;
    var idle = await LiveTrackerReader.ReadAsync(source, "self", default);
    Equal<LiveRosterMatch?>(null, idle.Game); Equal<MatchSnapshot?>(null, idle.Pregame);
}));
tests.Add(("live player name lookup batches IDs and parses Riot IDs", async () => {
    const string first = "11111111-1111-1111-1111-111111111111", second = "33333333-3333-3333-3333-333333333333";
    var transport = new Transport { NameResponse = """[{"Subject":"11111111-1111-1111-1111-111111111111","GameName":"First","TagLine":"JP1"},{"Subject":"33333333-3333-3333-3333-333333333333","GameName":"Second","TagLine":"ABC"}]""" };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    var names = await api.GetPlayerNames([first, second, first, "invalid"], default);
    Equal(2, names.Count); Equal(("Second", "ABC"), names[second]);
    Equal(1, transport.Calls.Count(call => call.Uri.AbsolutePath == "/name-service/v2/players" && call.Method == HttpMethod.Put));
}));
tests.Add(("live tracker parses and displays the most recent competitive rank", async () => {
    const string subject = "11111111-1111-1111-1111-111111111111";
    var transport = new Transport { RankResponse = """{"Matches":[{"TierAfterUpdate":20,"RankedRatingAfterUpdate":74}]}""" };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    var rank = await api.GetPlayerRecentRank(subject, default);
    Equal("ダイヤモンド 3", rank!.DisplayName); Equal<int?>(74, rank.Rating);
    Equal(true, transport.Calls.Any(call => call.Uri.AbsolutePath == $"/mmr/v1/players/{subject}/competitiveupdates" && call.Uri.Query.Contains("endIndex=1")));
    var state = new LiveMatchState();
    state.ReplacePregame(new MatchSnapshot("match", "character_select_active", [new Player(subject, "", "")]), subject, "self", []);
    state.ApplyRanks(new Dictionary<string, LiveRecentRank>(StringComparer.OrdinalIgnoreCase) { [subject] = rank });
    Equal("ダイヤモンド 3", LiveMatchState.Text(state.Players["0"], "rank")); Equal("74", LiveMatchState.Text(state.Players["0"], "rank_rr"));
    Equal("20", LiveMatchState.Text(state.Players["0"], "rank_tier"));
    using var missing = System.Text.Json.JsonDocument.Parse("""{"Matches":[]}"""); Equal<LiveRecentRank?>(null, LiveRecentRank.Parse(missing.RootElement));
    using var malformed = System.Text.Json.JsonDocument.Parse("""{"Matches":[{"TierAfterUpdate":"bad"}]}"""); Equal<LiveRecentRank?>(null, LiveRecentRank.Parse(malformed.RootElement));
}));
tests.Add(("Overwolf scoreboard only applies validated current match and participant data", () => {
    const string match = "22222222-2222-2222-2222-222222222222", subject = "11111111-1111-1111-1111-111111111111";
    var payload = System.Text.Json.JsonSerializer.Serialize(new { info = new { match_info = new Dictionary<string, object> {
        ["match_id"] = match,
        ["scoreboard_0"] = System.Text.Json.JsonSerializer.Serialize(new { player_id = subject, kills = 7, deaths = 3, assists = 2 }),
        ["scoreboard_1"] = new { player_id = "other", kills = 5, deaths = 2, assists = 1 }
    } } });
    var scores = LiveScoreboard.Parse(payload, match, [subject], subject);
    Equal(1, scores.Count); Equal(new LiveScore(7, 3, 2), scores[subject]);
    Equal(0, LiveScoreboard.Parse(payload, "33333333-3333-3333-3333-333333333333", [subject], subject).Count);
    Equal(0, LiveScoreboard.Parse(payload, match, ["other-player"], subject).Count);
    Equal(0, LiveScoreboard.Parse("not-json", match, [subject], subject).Count);
    var pseudo = System.Text.Json.JsonSerializer.Serialize(new { info = new { match_info = new Dictionary<string, object> {
        ["pseudo_match_id"] = "session", ["scoreboard_0"] = new { player_id = subject, kills = 0, deaths = 0, assists = 0 },
        ["scoreboard_1"] = new { player_id = "ally", kills = 1, deaths = 2, assists = 3 }
    } } });
    Equal(2, LiveScoreboard.Parse(pseudo, match, [subject, "ally"], subject).Count);
    Equal(0, LiveScoreboard.Parse(pseudo, match, [subject, "different"], subject).Count);
    var state = new LiveMatchState();
    state.ReplaceRoster(new LiveRosterMatch(match, "Ascent", "", [new LiveRosterPlayer(subject, "Blue", "", false, false, null)]), subject, "self", []);
    state.ApplyScores(scores); Equal("7", LiveMatchState.Text(state.Players["0"], "kills"));
    state.ClearScores(); Equal("", LiveMatchState.Text(state.Players["0"], "kills"));
    return Task.CompletedTask;
}));
tests.Add(("final match results replace the live roster values only for the same match", () => {
    const string match = "22222222-2222-2222-2222-222222222222", self = "11111111-1111-1111-1111-111111111111", enemy = "33333333-3333-3333-3333-333333333333";
    var json = $$$"""
    {"matchInfo":{"matchId":"{{{match}}}","queueID":"competitive"},
     "players":[{"subject":"{{{self}}}","teamId":"Blue","stats":{"score":4800,"kills":21,"deaths":12,"assists":5,"roundsPlayed":20}},
                {"subject":"{{{enemy}}}","teamId":"Red","stats":{"score":3000,"kills":10,"deaths":18,"assists":2,"roundsPlayed":20}}],
     "teams":[{"teamId":"Blue","won":true,"roundsWon":13,"roundsPlayed":20},{"teamId":"Red","won":false,"roundsWon":7,"roundsPlayed":20}],
     "roundResults":[]}
    """;
    var analysis = MatchAnalyticsEngine.Analyze(MatchDetailsParser.Parse(json).Match ?? throw new Exception("Match did not parse"));
    var state = new LiveMatchState();
    state.ReplaceRoster(new LiveRosterMatch(match, "Ascent", "", [new LiveRosterPlayer(self, "Blue", "", false, false, null), new LiveRosterPlayer(enemy, "Red", "", false, false, null)]), self, "self", []);
    state.ApplyScores(new Dictionary<string, LiveScore>(StringComparer.OrdinalIgnoreCase) { [self] = new LiveScore(3, 1, 0) { Money = 900 } });
    state.MarkEnded();
    Equal(true, state.MatchEnded); Equal("game", state.Values["stage"]);
    Equal(true, state.ApplyFinalStats(analysis, self));
    var me = state.Players.Values.First(p => LiveMatchState.Text(p, "player_id") == self);
    Equal("21", LiveMatchState.Text(me, "kills")); Equal("12", LiveMatchState.Text(me, "deaths")); Equal("5", LiveMatchState.Text(me, "assists"));
    Equal("240", LiveMatchState.Text(me, "acs")); Equal("", LiveMatchState.Text(me, "money"));
    Equal("final", state.Values["stage"]); Equal("victory", state.Values["match_outcome"]);
    Equal("""{"won":13,"lost":7}""", state.Values["score"]);
    // Results of a different match never apply to the roster on screen.
    var other = new LiveMatchState();
    other.ReplaceRoster(new LiveRosterMatch("44444444-4444-4444-4444-444444444444", "Ascent", "", [new LiveRosterPlayer(self, "Blue", "", false, false, null)]), self, "self", []);
    Equal(false, other.ApplyFinalStats(analysis, self)); Equal("game", other.Values["stage"]);
    return Task.CompletedTask;
}));
tests.Add(("live party groups come from the own party and shared presences, and need two members in the match", () => {
    const string self = "11111111-1111-1111-1111-111111111111", mate = "22222222-2222-2222-2222-222222222222", friend = "33333333-3333-3333-3333-333333333333",
        friendMate = "44444444-4444-4444-4444-444444444444", solo = "55555555-5555-5555-5555-555555555555", outsider = "66666666-6666-6666-6666-666666666666";
    const string ownParty = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", friendParty = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", soloParty = "cccccccc-cccc-cccc-cccc-cccccccccccc";
    string Private(object value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(value)));
    var presences = System.Text.Json.JsonSerializer.Serialize(new { presences = new object[] {
        new { puuid = friend, product = "valorant", @private = Private(new { partyPresenceData = new { partyId = friendParty } }) },
        new { puuid = friendMate, product = "valorant", @private = Private(new { partyId = friendParty }) },
        new { puuid = solo, product = "valorant", @private = Private(new { partyPresenceData = new { partyId = soloParty } }) },
        new { puuid = outsider, product = "valorant", @private = Private(new { partyPresenceData = new { partyId = soloParty } }) },
        new { puuid = mate, product = "league_of_legends", @private = Private(new { partyId = friendParty }) },
        new { puuid = friendMate, product = "valorant", @private = "not base64" }
    } });
    using var document = System.Text.Json.JsonDocument.Parse(presences);
    var roster = new[] { self, mate, friend, friendMate, solo };
    var groups = RiotApi.ParsePartyGroups(document.RootElement, roster, self, ownParty, [self, mate]);
    Equal(4, groups.Count);
    Equal(groups[self], groups[mate]); Equal(groups[friend], groups[friendMate]);
    Equal(false, groups[self] == groups[friend]);
    // A party with only one member in this match (the other is not playing here) is not a group.
    Equal(false, groups.ContainsKey(solo));
    Equal(0, RiotApi.ParsePartyGroups(default, roster, self, "", []).Count);
    var state = new LiveMatchState();
    state.ReplaceRoster(new LiveRosterMatch("m", "Ascent", "", [new LiveRosterPlayer(self, "Blue", "", false, false, null), new LiveRosterPlayer(solo, "Red", "", false, false, null)]), self, "self", []);
    state.ApplyParties(groups);
    Equal(ownParty, state.Players.Values.Select(p => LiveMatchState.Text(p, "party")).First(text => text.Length > 0));
    state.ApplyParties(new Dictionary<string, string>());
    Equal(true, state.Players.Values.All(p => LiveMatchState.Text(p, "party").Length == 0));
    return Task.CompletedTask;
}));
tests.Add(("Overwolf scoreboard falls back to Riot ID and local flag and keeps live extras", () => {
    const string match = "22222222-2222-2222-2222-222222222222", self = "11111111-1111-1111-1111-111111111111", ally = "44444444-4444-4444-4444-444444444444";
    // GEP's player_id is not guaranteed to be Riot's PUUID: these entries can only be matched by name or by is_local.
    var payload = System.Text.Json.JsonSerializer.Serialize(new { info = new { match_info = new Dictionary<string, object> {
        ["match_id"] = match,
        ["scoreboard_0"] = System.Text.Json.JsonSerializer.Serialize(new { player_id = "gep-1", name = "Me #JP1", is_local = true, kills = 4, deaths = 1, assists = 2,
            money = 3900, ult_points = 7, ult_max = 7, alive = true, shield = 2, weapon = "TX_Hud_Rifles_Volcano", spike = true }),
        ["scoreboard_1"] = new { player_id = "gep-2", name = "Friend #Tag", kills = 2, deaths = 3, assists = 0, alive = false }
    }, kill = new { kills = "4", assists = "2", headshots = "3" } } });
    var scores = LiveScoreboard.Parse(payload, match, [new LiveScoreTarget(self, "Me#JP1"), new LiveScoreTarget(ally, "friend#tag")], self);
    Equal(2, scores.Count);
    Equal(3900, scores[self].Money); Equal(7, scores[self].UltPoints); Equal(true, scores[self].Spike); Equal(3, scores[self].Headshots);
    Equal(false, scores[ally].Alive); Equal(new LiveScore(2, 3, 0) { Alive = false }, scores[ally]);
    // A name shared by two roster entries is ambiguous and is never used.
    var ambiguous = LiveScoreboard.Parse(payload, match, [new LiveScoreTarget(self, ""), new LiveScoreTarget(ally, "Friend#Tag"), new LiveScoreTarget("x", "friend #tag")], self);
    Equal(false, ambiguous.ContainsKey(ally)); Equal(true, ambiguous.ContainsKey(self));
    // The kill/death counters alone fill in the local player only when the snapshot carries Riot's match ID.
    var counters = System.Text.Json.JsonSerializer.Serialize(new { info = new { match_info = new { match_id = match }, kill = new { kills = 6, assists = 1 }, death = new { deaths = 2 } } });
    Equal(new LiveScore(6, 2, 1), LiveScoreboard.Parse(counters, match, [self], self)[self]);
    var countersNoId = System.Text.Json.JsonSerializer.Serialize(new { info = new { match_info = new { round_number = "3" }, kill = new { kills = 6 } } });
    Equal(0, LiveScoreboard.Parse(countersNoId, match, [self], self).Count);
    var state = new LiveMatchState();
    state.ReplaceRoster(new LiveRosterMatch(match, "Ascent", "", [new LiveRosterPlayer(self, "Blue", "", false, false, null)]), self, "Me#JP1", []);
    state.ApplyScores(scores);
    Equal("3900", LiveMatchState.Text(state.Players["0"], "money")); Equal("true", LiveMatchState.Text(state.Players["0"], "alive"));
    state.ApplyScores(new Dictionary<string, LiveScore>(StringComparer.OrdinalIgnoreCase) { [self] = new LiveScore(5, 1, 2) });
    Equal("", LiveMatchState.Text(state.Players["0"], "money"));
    state.ApplyScores(scores); state.ClearScores();
    Equal("", LiveMatchState.Text(state.Players["0"], "weapon")); Equal("", LiveMatchState.Text(state.Players["0"], "kills"));
    return Task.CompletedTask;
}));
tests.Add(("Overwolf local event bridge accepts authenticated loopback snapshots", async () => {
    var folder = Path.Combine(Path.GetTempPath(), "SpikeSideBridge-" + Guid.NewGuid().ToString("N"));
    var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    try {
        using var bridge = new OverwolfEventBridge(folder, message => received.TrySetResult(message));
        using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "spikeside-overwolf-bridge.json")));
        var port = config.RootElement.GetProperty("port").GetInt32(); var token = config.RootElement.GetProperty("token").GetString();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var response = await client.PostAsync($"http://127.0.0.1:{port}/events?token={token}", new StringContent("{\"info\":{}}", System.Text.Encoding.UTF8, "text/plain"));
        Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode); Equal("{\"info\":{}}", await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    } finally {
        var path = Path.Combine(folder, "spikeside-overwolf-bridge.json"); if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(folder)) Directory.Delete(folder);
    }
}));
tests.Add(("live tracker rejects mismatched rosters and handles pregame ending during a poll", async () => {
    var source = new FakeLiveTrackerSource { PregameId = "match", Pregame = new MatchSnapshot("wrong", "character_select_active", [new Player("self", "", "")]) };
    try { await LiveTrackerReader.ReadAsync(source, "self", default); throw new Exception("Accepted another match"); } catch (InvalidDataException) { }
    source.Pregame = new MatchSnapshot("match", "character_select_active", [new Player("other", "", "")]);
    try { await LiveTrackerReader.ReadAsync(source, "self", default); throw new Exception("Accepted a roster without self"); } catch (InvalidDataException) { }
    source.PregameNotFound = true;
    var ended = await LiveTrackerReader.ReadAsync(source, "self", default);
    Equal<LiveRosterMatch?>(null, ended.Game); Equal<MatchSnapshot?>(null, ended.Pregame);
    source.CoreId = "core"; source.Game = new LiveRosterMatch("core", "Ascent", "", [new LiveRosterPlayer("other", "", "", true, true, null)]);
    try { await LiveTrackerReader.ReadAsync(source, "self", default); throw new Exception("Accepted another core roster"); } catch (InvalidDataException) { }
}));
tests.Add(("live tracker reads pregame through authenticated Riot API", async () => {
    var transport = new Transport { CoregameAvailable = false, PregameAvailable = true };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    var snapshot = await LiveTrackerReader.ReadAsync(api, api.Subject, default);
    Equal(true, snapshot.Pregame != null); Equal(1, snapshot.Pregame!.Allies.Count);
    Equal(true, transport.Calls.Any(call => call.Uri.AbsolutePath.Contains("/pregame/v1/matches/") && call.Authorization == "Bearer fake-access"));
    transport.PregameAvailable = false;
    var idle = await LiveTrackerReader.ReadAsync(api, api.Subject, default);
    Equal<MatchSnapshot?>(null, idle.Pregame); Equal<LiveRosterMatch?>(null, idle.Game);
}));
tests.Add(("live score uses only matching local in-game presence and map", () => {
    const string subject = "11111111-1111-1111-1111-111111111111";
    var payload = System.Text.Json.JsonSerializer.Serialize(new { matchPresenceData = new { sessionLoopState = "INGAME", matchMap = "/Game/Maps/Ascent/Ascent" }, partyOwnerMatchScoreAllyTeam = 4, partyOwnerMatchScoreEnemyTeam = 3 });
    var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload));
    using var document = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new { presences = new[] { new { puuid = subject, product = "valorant", @private = encoded } } }));
    Equal<(int, int)?>((4, 3), RiotApi.ParseLocalLiveScore(document.RootElement, subject, "Ascent"));
    Equal<(int, int)?>(null, RiotApi.ParseLocalLiveScore(document.RootElement, subject, "Port"));
    Equal<(int, int)?>(null, RiotApi.ParseLocalLiveScore(document.RootElement, "another", "Ascent"));
    Equal<(int, int)?>(null, RiotApi.ParseLocalLiveScore(document.RootElement, subject, ""));
    var nestedPayload = System.Text.Json.JsonSerializer.Serialize(new
    {
        sessionLoopState = "INGAME",
        matchPresenceData = new { matchMap = "/Game/Maps/Ascent/Ascent", partyOwnerMatchScoreAllyTeam = 7, partyOwnerMatchScoreEnemyTeam = 5 }
    });
    var nestedEncoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(nestedPayload));
    using var nestedDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new { presences = new[] { new { puuid = subject, product = "valorant", @private = nestedEncoded } } }));
    Equal<(int, int)?>((7, 5), RiotApi.ParseLocalLiveScore(nestedDoc.RootElement, subject, "Ascent"));
    return Task.CompletedTask;
}));
tests.Add(("live snapshot grace period never expires a healthy poll cycle and always expires an old snapshot", () => {
    // Invariants only, so the exact grace period stays a tunable choice: a fresh snapshot and the slowest legitimate
    // poll (two 8 s remote calls plus the 4 s local call) must survive, and a snapshot minutes old must not.
    Equal(false, LiveMatchState.IsExpired(TimeSpan.Zero));
    Equal(false, LiveMatchState.IsExpired(TimeSpan.FromSeconds(5)));
    Equal(false, LiveMatchState.IsExpired(TimeSpan.FromSeconds(20)));
    Equal(true, LiveMatchState.IsExpired(TimeSpan.FromMinutes(10)));
    return Task.CompletedTask;
}));
tests.Add(("local game flow prevents transient lobby state from clearing the map", async () => {
    var api = new Fake { MapId = "/Game/Maps/Ascent/Ascent", State = "provisioned" }; var seen = new List<string>(); var engine = new PickEngine(api, _ => { }, mapChanged: seen.Add);
    await engine.Tick(Config(), now, default); api.MatchId = null; api.PartyState = "DEFAULT"; api.LocalFlow = "TransitionToInGame";
    await engine.Tick(Config(), now.AddSeconds(1), default); await engine.Tick(Config(), now.AddSeconds(60), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    api.LocalFlow = "InGame"; await engine.Tick(Config(), now.AddSeconds(62), default); Equal("Ascent", MapCatalog.Key(seen[^1]));
    api.LocalFlow = "MainMenu"; await engine.Tick(Config(), now.AddSeconds(64), default);
    await engine.Tick(Config(), now.AddSeconds(70), default); Equal("", seen[^1]);
}));
tests.Add(("game flow parser reads most recent state", () => {
    Equal("InGame", RiotApi.GameFlowStateFromLog("LogGameFlowStateManager: Broadcasting state changed to Pregame\nLogGameFlowStateManager: Broadcasting state changed to InGame"));
    Equal<string?>(null, RiotApi.GameFlowStateFromLog("no state")); return Task.CompletedTask;
}));
tests.Add(("temporary core-game outage does not clear map before lobby confirmation", async () => {
    var api = new Fake { MatchId = null, CoreMatchId = "core-1", CoreMapId = "/Game/Maps/Pitt/Pitt", PartyState = "IN_GAME" }; var seen = new List<string>(); var engine = new PickEngine(api, _ => { }, mapChanged: seen.Add);
    await engine.Tick(Config(), now, default); api.CoreMatchId = null; api.PartyState = "DEFAULT";
    await engine.Tick(Config(), now.AddSeconds(2), default); Equal("Pitt", MapCatalog.Key(seen[^1]));
    api.CoreMatchId = "core-1"; api.PartyState = "IN_GAME"; await engine.Tick(Config(), now.AddSeconds(4), default); Equal("Pitt", MapCatalog.Key(seen[^1]));
    api.CoreMatchId = null; api.PartyState = "DEFAULT"; await engine.Tick(Config(), now.AddSeconds(6), default); Equal("Pitt", MapCatalog.Key(seen[^1]));
    await engine.Tick(Config(), now.AddSeconds(10), default); Equal("", seen[^1]);
}));
tests.Add(("core-game rejects a different match and retries absent map", async () => {
    var transport = new Transport { CoregameAvailable = true }; using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    const string id = "22222222-2222-2222-2222-222222222222";
    transport.MatchResponse = """{"MatchID":"33333333-3333-3333-3333-333333333333","MapID":"/Game/Maps/Port/Port"}""";
    try { await api.GetCoreMapId(id, default); throw new Exception("Accepted a different match"); } catch (InvalidDataException) { }
    transport.MatchResponse = """{"MatchID":"22222222-2222-2222-2222-222222222222","MapID":""}""";
    Equal<string?>(null, await api.GetCoreMapId(id, default));
}));
tests.Add(("idle never selects", async () => { var api = new Fake { MatchId = null }; await new PickEngine(api, _ => { }).Tick(Config(), now, default); Equal(0, api.Selects); }));
tests.Add(("two consecutive matches and duplicate suppression", async () =>
{
    var api = new Fake(); var engine = new PickEngine(api, _ => { });
    await engine.Tick(Config(), now, default); Equal(1, api.Locks);
    api.SelfState = ""; await engine.Tick(Config(), now.AddMilliseconds(100), default); Equal(1, api.Locks);
    api.MatchId = null; await engine.Tick(Config(), now.AddMilliseconds(200), default);
    api.MatchId = "match-2"; await engine.Tick(Config(), now.AddMilliseconds(300), default); Equal(2, api.Locks);
    api.MatchId = "match-1"; api.SelfState = ""; await engine.Tick(Config(), now.AddMilliseconds(400), default); Equal(2, api.Locks);
}));
tests.Add(("agent is selected and locked immediately when selection becomes active", async () =>
{
    var api = new Fake { State = "provisioned" }; var engine = new PickEngine(api, _ => { });
    await engine.Tick(Config(), now, default); Equal(0, api.Selects); Equal(0, api.Locks);
    api.State = "character_select_active";
    await engine.Tick(Config(), now.AddMilliseconds(1), default); Equal(1, api.Selects); Equal(1, api.Locks);
    await engine.Tick(Config(), now.AddMilliseconds(2), default); Equal(1, api.Selects); Equal(1, api.Locks);
}));
tests.Add(("pick waits until the game has entered the selection screen", async () =>
{
    var ready = false; var api = new Fake();
    var engine = new PickEngine(api, _ => { }, (_, _) => Task.FromResult<bool?>(ready));
    await engine.Tick(Config(), now, default); Equal(0, api.Selects); Equal(0, api.Locks);
    await engine.Tick(Config(), now.AddSeconds(20), default); Equal(0, api.Selects); Equal(0, api.Locks);
    ready = true;
    await engine.Tick(Config(), now.AddSeconds(20).AddMilliseconds(250), default); Equal(1, api.Selects); Equal(1, api.Locks);
}));
tests.Add(("unavailable local readiness uses a bounded fallback", async () =>
{
    var api = new Fake(); var engine = new PickEngine(api, _ => { }, (_, _) => Task.FromResult<bool?>(null));
    await engine.Tick(Config(), now, default); Equal(0, api.Selects);
    await engine.Tick(Config(), now.AddSeconds(11.9), default); Equal(0, api.Selects);
    await engine.Tick(Config(), now.AddSeconds(12.1), default); Equal(1, api.Locks);
}));
tests.Add(("game log readiness requires the current match and entered Pregame state", () =>
{
    const string id = "22222222-2222-2222-2222-222222222222";
    var initial = $"RMS /pregame/v1/matches/{id}\nLogGameFlowStateManager: Broadcasting state changed to TransitionToPregame";
    Equal<bool?>(false, RiotApi.CharacterSelectReadyFromLog(initial, id));
    var ready = initial + "\nLogGameFlowStateManager: [PlatformTime: 42] Broadcasting state changed to Pregame";
    Equal<bool?>(true, RiotApi.CharacterSelectReadyFromLog(ready, id));
    Equal<bool?>(false, RiotApi.CharacterSelectReadyFromLog(ready, "33333333-3333-3333-3333-333333333333"));
    Equal<bool?>(false, RiotApi.CharacterSelectReadyFromLog(ready + "\nLogGameFlowStateManager: Broadcasting state changed to TransitionToInGame", id));
    Equal<bool?>(null, RiotApi.CharacterSelectReadyFromLog("no state", id));
    return Task.CompletedTask;
}));
tests.Add(("a teammate picking the configured agent requires manual action", async () =>
{
    var api = new Fake { Others = [new("other", "agent-a", "locked")] };
    var engine = new PickEngine(api, _ => { });
    await engine.Tick(Config(), now, default); Equal(0, api.Selects); Equal(0, api.Locks);
}));
tests.Add(("taken agents are retried when freed", async () =>
{
    var api = new Fake { Others = [new("other", "agent-a", "locked")] }; var config = Config();
    var engine = new PickEngine(api, _ => { }); await engine.Tick(config, now, default); Equal(0, api.Selects);
    api.Others = []; await engine.Tick(config, now.AddMilliseconds(1), default); Equal(1, api.Locks);
}));
tests.Add(("manual lock is preserved", async () => { var api = new Fake { SelfState = "locked", Selected = "manual" }; var engine = new PickEngine(api, _ => { }); await engine.Tick(Config(), now, default); Equal(0, api.Selects); Equal("manual", api.Selected); }));
tests.Add(("select and lock on first active match check", async () => { var api = new Fake(); var engine = new PickEngine(api, _ => { }); await engine.Tick(Config(), now, default); Equal(1, api.Selects); Equal(1, api.Locks); }));
tests.Add(("inactive or missing self never writes", async () =>
{
    var api = new Fake { State = "provisioned" }; var engine = new PickEngine(api, _ => { }); await engine.Tick(Config(), now, default); Equal(0, api.Selects);
    api.State = "character_select_active"; api.IncludeSelf = false; await engine.Tick(Config(), now.AddMilliseconds(1), default); Equal(0, api.Selects);
}));
tests.Add(("rejected agent is reported without selecting a different agent", async () =>
{
    var api = new Fake { RejectAgent = "agent-a" }; var engine = new PickEngine(api, _ => { });
    await engine.Tick(Config(), now, default); Equal("", api.Selected); Equal(0, api.Locks); Equal(1, api.Selects);
    for (var i = 1; i <= 7; i++) await engine.Tick(Config(), now.AddMilliseconds(i), default);
    Equal(6, api.Selects); Equal(0, api.Locks);
}));
tests.Add(("selection is retried after a temporary rejection as the screen opens", async () =>
{
    var api = new Fake { RejectAgent = "agent-a" }; var engine = new PickEngine(api, _ => { });
    await engine.Tick(Config(), now, default); Equal(0, api.Locks);
    api.RejectAgent = null;
    await engine.Tick(Config(), now.AddMilliseconds(1), default); Equal(1, api.Locks);
}));
tests.Add(("cancel after selection prevents lock", async () =>
{
    using var cts = new CancellationTokenSource(); var api = new Fake { AfterSelect = cts.Cancel }; var engine = new PickEngine(api, _ => { });
    try { await engine.Tick(Config(), now, cts.Token); throw new Exception("Should cancel"); } catch (OperationCanceledException) { }
    Equal(0, api.Locks);
}));
tests.Add(("lock response lost is not sent twice", async () =>
{
    var api = new Fake { LoseLockResponse = true }; var engine = new PickEngine(api, _ => { });
    try { await engine.Tick(Config(), now, default); } catch (HttpRequestException) { }
    await engine.Tick(Config(), now.AddMilliseconds(1), default); Equal(1, api.Locks);
}));
tests.Add(("write retries are bounded", async () =>
{
    var api = new Fake { SelectError = 500 }; var engine = new PickEngine(api, _ => { });
    for (var i = 0; i < 12; i++) try { await engine.Tick(Config(), now.AddMilliseconds(i * 10), default); } catch (ApiException) { }
    Equal(6, api.Selects); Equal(0, api.Locks);
}));
tests.Add(("rate limit is surfaced for worker backoff", async () =>
{
    var api = new Fake { SelectError = 429 }; var engine = new PickEngine(api, _ => { });
    try { await engine.Tick(Config(), now, default); throw new Exception("Expected rate limit"); }
    catch (ApiException e) { Equal(429, e.Status); }
    Equal(1, api.Selects);
}));
tests.Add(("rate limit preserves retry budget and succeeds once throttling clears", async () =>
{
    var api = new Fake { SelectError = 429 }; var engine = new PickEngine(api, _ => { });
    for (var i = 0; i < 8; i++)
    {
        try { await engine.Tick(Config(), now.AddSeconds(i), default); throw new Exception("Expected 429"); }
        catch (ApiException e) { Equal(429, e.Status); }
    }
    api.SelectError = 0;
    await engine.Tick(Config(), now.AddSeconds(10), default);
    Equal(1, api.Locks);
}));
tests.Add(("readiness wait checks local state at high frequency without hammering remote pregame APIs", async () =>
{
    var ready = false; var readyChecks = 0; var api = new Fake();
    var engine = new PickEngine(api, _ => { }, (_, _) => { readyChecks++; return Task.FromResult<bool?>(ready); });
    await engine.Tick(Config(), now, default);
    Equal(1, api.MatchIdCalls); Equal(1, api.MatchCalls); Equal(1, readyChecks);
    Equal(true, engine.IsAwaitingSelectionReady); Equal(40, engine.SuggestedPollIntervalMs);
    await engine.Tick(Config(), now.AddMilliseconds(40), default);
    await engine.Tick(Config(), now.AddMilliseconds(80), default);
    Equal(1, api.MatchIdCalls); Equal(1, api.MatchCalls); Equal(3, readyChecks);
    ready = true;
    await engine.Tick(Config(), now.AddMilliseconds(120), default);
    Equal(1, api.MatchIdCalls); Equal(1, api.Selects); Equal(1, api.Locks); Equal(false, engine.IsAwaitingSelectionReady);
}));
tests.Add(("direct lock response confirms immediately without an extra GetMatch round trip", async () =>
{
    var events = new List<PickDiagnosticEvent>();
    var api = new Fake { DirectLockConfirm = true };
    var engine = new PickEngine(api, _ => { }, diagnostic: events.Add);
    await engine.Tick(Config(), now, default);
    Equal(1, api.Selects); Equal(1, api.Locks); Equal(1, api.MatchCalls);
    Equal("locked-direct", events.Single().Outcome);
}));
tests.Add(("RiotApi LockAndConfirm parses locked player directly from lock response", async () =>
{
    var transport = new Transport
    {
        MatchResponse = """{"ID":"22222222-2222-2222-2222-222222222222","PregameState":"character_select_active","MapID":"/Game/Maps/Ascent/Ascent","AllyTeam":{"Players":[{"Subject":"11111111-1111-1111-1111-111111111111","CharacterID":"33333333-3333-3333-3333-333333333333","CharacterSelectionState":"locked"}]}}"""
    };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    var confirmed = await api.LockAndConfirm("22222222-2222-2222-2222-222222222222", "33333333-3333-3333-3333-333333333333", default);
    Equal("locked", confirmed?.Allies.Single().CharacterSelectionState);
}));
tests.Add(("local events classify pregame RMS and PREGAME presence for instant wake", () =>
{
    const string subject = "11111111-1111-1111-1111-111111111111";
    string? lastPresence = null;
    byte[] Frame(string uri, object data) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new object[] { 8, "OnJsonApiEvent", new { uri, data } });
    string Encode(string state, string party = "DEFAULT") => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{{\"sessionLoopState\":\"{state}\",\"partyState\":\"{party}\"}}"));
    var rmsPregame = Frame("/riot-messaging-service/v1/message/ares-pregame/pregame/v1/matches/id", new { });
    Equal(RiotLocalEvents.Notification.PregameChanged, RiotLocalEvents.Classify(rmsPregame, subject, ref lastPresence));
    var presencePregame = Frame("/chat/v4/presences", new { puuid = subject, product = "valorant", @private = Encode("PREGAME") });
    Equal(RiotLocalEvents.Notification.PregameChanged, RiotLocalEvents.Classify(presencePregame, subject, ref lastPresence));
    Equal(RiotLocalEvents.Notification.None, RiotLocalEvents.Classify(presencePregame, subject, ref lastPresence));
    var matchStarting = Frame("/chat/v4/presences", new { puuid = subject, product = "valorant", @private = Encode("MENUS", "MATCHMADE_GAME_STARTING") });
    Equal(RiotLocalEvents.Notification.PregameChanged, RiotLocalEvents.Classify(matchStarting, subject, ref lastPresence));
    return Task.CompletedTask;
}));
tests.Add(("log tracker remembers match ID across heavy log growth and falls back when log is unreadable", () =>
{
    const string id = "22222222-2222-2222-2222-222222222222";
    var path = Path.GetTempFileName();
    try
    {
        var tracker = new CharacterSelectLogTracker();
        File.WriteAllText(path, $"RMS /pregame/v1/matches/{id}\nLogGameFlowStateManager: Broadcasting state changed to TransitionToPregame\n");
        Equal<bool?>(false, tracker.Check(path, id));
        // Push the match ID past the 512KB tail window before Pregame arrives.
        File.AppendAllText(path, new string('z', 600 * 1024) + "\nLogGameFlowStateManager: Broadcasting state changed to Pregame\n");
        Equal<bool?>(true, tracker.Check(path, id));
        var missing = Path.Combine(Path.GetTempPath(), "missing-shooter-" + Guid.NewGuid().ToString("N") + ".log");
        var missingTracker = new CharacterSelectLogTracker();
        for (var i = 0; i < 5; i++) Equal<bool?>(false, missingTracker.Check(missing, id));
        Equal<bool?>(null, missingTracker.Check(missing, id));
    }
    finally { if (File.Exists(path)) File.Delete(path); }
    return Task.CompletedTask;
}));
tests.Add(("pick diagnostics writes redacted timing lines and rotates oversized logs", () =>
{
    var folder = Path.Combine(Path.GetTempPath(), "SpikeSide-diag-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "pick-diagnostics.log");
    try
    {
        var logger = new PickDiagnosticsLogger(path);
        logger.Record(new PickDiagnosticEvent("22222222-2222-2222-2222-222222222222", "Ascent", "locked-direct", 310, 42, 38, 390, 1));
        var text = File.ReadAllText(path);
        Equal(true, text.Contains("match=22222222"));
        Equal(true, text.Contains("outcome=locked-direct"));
        Equal(false, text.Contains("22222222-2222-2222-2222-222222222222"));
        File.WriteAllText(path, new string('a', 260 * 1024));
        logger.Record(new PickDiagnosticEvent("33333333-3333-3333-3333-333333333333", "Bonsai", "taken", null, null, null, 120, 0));
        Equal(true, File.Exists(path + ".old"));
        Equal(true, File.ReadAllText(path).Contains("match=33333333"));
    }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    return Task.CompletedTask;
}));
tests.Add(("auto queue joins only the selected eligible queue from the idle lobby", async () =>
{
    var api = new FakeQueue(); var engine = new AutoQueueEngine(api, _ => { });
    await engine.Tick(now, default); Equal(1, api.Joins); Equal(api.Snapshot.PartyId, api.JoinedParty);
    await engine.Tick(now.AddSeconds(1), default); Equal(1, api.Joins);
    await engine.Tick(now.AddSeconds(3), default); Equal(1, api.Joins);
    await engine.LeaveActiveQueue(default); Equal(1, api.Leaves); Equal("DEFAULT", api.Snapshot.State);
}));
tests.Add(("party notification checks immediately and joins only after returning to an eligible lobby", async () =>
{
    var api = new FakeQueue(); var engine = new AutoQueueEngine(api, _ => { });
    api.Snapshot = api.Snapshot with { State = "IN_GAME" };
    await engine.Tick(now, default); Equal(0, api.Joins);
    await engine.Tick(now.AddMilliseconds(50), default, stateChanged: true); Equal(0, api.Joins);
    api.Snapshot = api.Snapshot with { State = "DEFAULT" };
    await engine.Tick(now.AddMilliseconds(100), default); Equal(0, api.Joins);
    await engine.Tick(now.AddMilliseconds(100), default, stateChanged: true); Equal(1, api.Joins);
    api.Snapshot = api.Snapshot with { State = "DEFAULT" }; // A stale update must not send the join twice.
    await engine.Tick(now.AddMilliseconds(200), default, stateChanged: true); Equal(1, api.Joins);
}));
tests.Add(("stopping auto queue while fetching state prevents a notification-triggered join", async () =>
{
    var enabled = true;
    var api = new FakeQueue { OnSnapshot = () => enabled = false };
    await new AutoQueueEngine(api, _ => { }).Tick(now, default, stateChanged: true, enabled: () => enabled);
    Equal(0, api.Joins);
}));
tests.Add(("only relevant local events wake the queue monitor", () =>
{
    const string subject = "11111111-1111-1111-1111-111111111111";
    string? lastPresence = null;
    byte[] Frame(string uri, object data) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new object[] { 8, "OnJsonApiEvent", new { uri, data } });
    string Encode(string state) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{{\"sessionLoopState\":\"{state}\",\"partyState\":\"DEFAULT\"}}"));
    var other = Frame("/chat/v4/presences", new { puuid = "22222222-2222-2222-2222-222222222222", product = "valorant", @private = Encode("MENUS") });
    Equal(RiotLocalEvents.Notification.None, RiotLocalEvents.Classify(other, subject, ref lastPresence));
    var own = Frame("/chat/v4/presences", new { puuid = subject, product = "valorant", @private = Encode("INGAME") });
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(own, subject, ref lastPresence));
    Equal(RiotLocalEvents.Notification.None, RiotLocalEvents.Classify(own, subject, ref lastPresence));
    var lobby = Frame("/chat/v4/presences", new { puuid = subject, product = "valorant", @private = Encode("MENUS") });
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(lobby, subject, ref lastPresence));
    var party = Frame("/riot-messaging-service/v1/message/ares-parties/parties/v1/parties/id", new { });
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(party, subject, ref lastPresence));
    var relativeParty = Frame("/riot-messaging-service/v1/message", new { resource = "parties/v1/parties/id" });
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(relativeParty, subject, ref lastPresence));
    return Task.CompletedTask;
}));
tests.Add(("nested current client presence wakes queue monitoring when the match ends", () =>
{
    const string subject = "11111111-1111-1111-1111-111111111111";
    string? lastPresence = null;
    byte[] Frame(string phase, string party) => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new object[]
    {
        8, "OnJsonApiEvent", new { uri = "/chat/v4/presences", data = new { puuid = subject, product = "valorant",
            @private = Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            { matchPresenceData = new { sessionLoopState = phase }, partyPresenceData = new { partyState = party } })) } }
    });
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(Frame("INGAME", "DEFAULT"), subject, ref lastPresence));
    Equal(RiotLocalEvents.Notification.None, RiotLocalEvents.Classify(Frame("INGAME", "DEFAULT"), subject, ref lastPresence));
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(Frame("MENUS", "DEFAULT"), subject, ref lastPresence));
    Equal(RiotLocalEvents.Notification.QueueChanged, RiotLocalEvents.Classify(Frame("MENUS", "MATCHMAKING"), subject, ref lastPresence));
    var malformed = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new object[] { 8, "OnJsonApiEvent", new { uri = "/chat/v4/presences", data = new { puuid = subject, product = "valorant", @private = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("[]")) } } });
    Equal(RiotLocalEvents.Notification.None, RiotLocalEvents.Classify(malformed, subject, ref lastPresence));
    return Task.CompletedTask;
}));
tests.Add(("lobby party state does not cause queue entry during an active match", async () =>
{
    var api = new FakeQueue { InMatch = true };
    var engine = new AutoQueueEngine(api, _ => { });
    await engine.Tick(now, default); Equal(0, api.Joins);
    api.InMatch = false;
    await engine.Tick(now.AddSeconds(1), default, stateChanged: true); Equal(1, api.Joins);
}));
tests.Add(("stopping auto queue while checking match state prevents joining", async () =>
{
    var enabled = true;
    var api = new FakeQueue { OnMatchCheck = () => enabled = false };
    await new AutoQueueEngine(api, _ => { }).Tick(now, default, enabled: () => enabled);
    Equal(0, api.Joins);
}));
tests.Add(("LAN relay authenticates the account and forwards a state change", async () =>
{
    const string subject = "11111111-1111-1111-1111-111111111111";
    var code = RelayProtocol.NewCode();
    Equal(true, RelayProtocol.TryParseCode(code, out var key));
    Equal(false, RelayProtocol.TryParseCode("1234", out _));
    using var server = new NotificationRelayServer(System.Net.IPAddress.Loopback, 0, key);
    server.SetSubject(subject); server.Start();
    using var cts = new CancellationTokenSource();
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var events = 0; var connected = false;
    var listener = NotificationRelayClient.Listen(new RelayOptions(System.Net.IPAddress.Loopback, key, server.Port), () => subject,
        () => { if (Interlocked.Increment(ref events) == 1) first.TrySetResult(); else next.TrySetResult(); },
        state => { if (state) connected = true; else if (connected) disconnected.TrySetResult(); }, cts.Token);
    await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
    server.Publish(subject);
    await next.Task.WaitAsync(TimeSpan.FromSeconds(3));
    server.SetSubject("22222222-2222-2222-2222-222222222222");
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cts.Cancel();
    try { await listener; } catch (OperationCanceledException) { }
}));
tests.Add(("LAN relay proof rejects a different account or pairing code", () =>
{
    var nonce1 = new byte[32]; var nonce2 = new byte[32];
    var key = new byte[16]; var wrongKey = new byte[16]; wrongKey[0] = 1;
    var proof = RelayProtocol.Mac(key, "server", nonce1, nonce2, "11111111-1111-1111-1111-111111111111");
    Equal(false, System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(proof, RelayProtocol.Mac(wrongKey, "server", nonce1, nonce2, "11111111-1111-1111-1111-111111111111")));
    Equal(false, System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(proof, RelayProtocol.Mac(key, "server", nonce1, nonce2, "22222222-2222-2222-2222-222222222222")));
    return Task.CompletedTask;
}));
tests.Add(("LAN relay closes a connection with an incorrect code", async () =>
{
    const string subject = "11111111-1111-1111-1111-111111111111";
    var key = new byte[16]; var wrongKey = new byte[16]; wrongKey[0] = 1;
    using var server = new NotificationRelayServer(System.Net.IPAddress.Loopback, 0, key);
    server.SetSubject(subject); server.Start();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var client = new System.Net.Sockets.TcpClient();
    await client.ConnectAsync(System.Net.IPAddress.Loopback, server.Port, timeout.Token);
    var stream = client.GetStream(); var clientNonce = new byte[32]; var serverNonce = new byte[32]; var proof = new byte[32];
    await stream.WriteAsync(clientNonce, timeout.Token);
    await stream.ReadExactlyAsync(serverNonce, timeout.Token); await stream.ReadExactlyAsync(proof, timeout.Token);
    await stream.WriteAsync(RelayProtocol.Mac(wrongKey, "client", clientNonce, serverNonce, subject), timeout.Token);
    Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
}));
tests.Add(("auto queue stop leaves an active search but not a found match or another leader's queue", async () =>
{
    var found = new FakeQueue { Snapshot = new("44444444-4444-4444-4444-444444444444", "MATCHMADE_GAME_STARTING", "competitive", true, 0, ["competitive"], [], true) };
    await new AutoQueueEngine(found, _ => { }).LeaveActiveQueue(default); Equal(0, found.Leaves);
    var notLeader = new FakeQueue { Snapshot = new("44444444-4444-4444-4444-444444444444", "MATCHMAKING", "competitive", false, 0, ["competitive"], [], true) };
    await new AutoQueueEngine(notLeader, _ => { }).LeaveActiveQueue(default); Equal(0, notLeader.Leaves);
    var active = new FakeQueue { Snapshot = new("44444444-4444-4444-4444-444444444444", "MATCHMAKING", "competitive", true, 0, ["competitive"], [], true) };
    await new AutoQueueEngine(active, _ => { }).LeaveActiveQueue(default); Equal(1, active.Leaves); Equal("DEFAULT", active.Snapshot.State);
}));
tests.Add(("auto queue does not join during matches or when party requirements fail", async () =>
{
    var blocked = new[]
    {
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "MATCHMAKING", "competitive", true, 0, ["competitive"], []),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", false, 0, ["competitive"], []),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", true, 0, [], []),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", true, 0, ["competitive"], [], true),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", true, 0, ["competitive"], ["restricted"]),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "", true, 0, ["competitive"], []),
        new PartyQueueSnapshot("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", true, 45, ["competitive"], [])
    };
    foreach (var snapshot in blocked)
    {
        var api = new FakeQueue { Snapshot = snapshot };
        await new AutoQueueEngine(api, _ => { }).Tick(now, default); Equal(0, api.Joins);
    }
}));
tests.Add(("auto queue cancellation prevents a join", async () =>
{
    using var cts = new CancellationTokenSource(); cts.Cancel(); var api = new FakeQueue();
    try { await new AutoQueueEngine(api, _ => { }).Tick(now, cts.Token); throw new Exception("Should cancel"); }
    catch (OperationCanceledException) { }
    Equal(0, api.Joins);
}));
tests.Add(("OAuth callback state and origin validation", () =>
{
    var state = AuthFlow.NewState();
    var fragment = $"#access_token=test-access&id_token=test-id&expires_in=3600&token_type=Bearer&state={state}";
    var valid = new Uri("https://playvalorant.com/opt_in" + fragment);
    Equal("test-access", AuthFlow.ParseCallback(valid, state, now).AccessToken);
    foreach (var invalid in new[] { new Uri("https://playvalorant.com.evil.example/opt_in" + fragment), new Uri("http://playvalorant.com/opt_in" + fragment), new Uri("https://playvalorant.com:8443/opt_in" + fragment), new Uri(valid + "&state=duplicate") })
        try { AuthFlow.ParseCallback(invalid, state, now); throw new Exception("Accepted invalid callback"); } catch (InvalidDataException) { }
    try { AuthFlow.ParseCallback(valid, "wrong", now); throw new Exception("Accepted wrong state"); } catch (InvalidDataException) { }
    Equal(false, AuthFlow.AllowedNavigation(new Uri("https://riotgames.com.evil.example/login")));
    Equal(true, AuthFlow.AllowedNavigation(new Uri("https://authenticate.riotgames.com/login")));
    Equal(true, AuthFlow.AllowedNavigation(new Uri("https://accounts.google.com/o/oauth2/auth")));
    Equal(true, AuthFlow.AllowedNavigation(new Uri("https://appleid.apple.com/auth/authorize")));
    Equal(true, AuthFlow.AllowedNavigation(new Uri("https://www.facebook.com/v20.0/dialog/oauth")));
    Equal(false, AuthFlow.AllowedNavigation(new Uri("https://accounts.google.com.evil.example/login")));
    Equal(false, AuthFlow.AllowedNavigation(new Uri("https://google.com/login")));
    Equal(false, AuthFlow.AllowedNavigation(new Uri("http://accounts.google.com/login")));
    return Task.CompletedTask;
}));
tests.Add(("system browser login accepts only its matching loopback callback", async () =>
{
    var state = AuthFlow.NewState();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var session = new SystemBrowserAuth(state, 0);
    var result = await session.Run(async (url, port) =>
    {
        Equal("auth.riotgames.com", url.Host);
        Equal(true, Uri.UnescapeDataString(url.Query).Contains("redirect_uri=http://localhost/redirect"));
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var baseUrl = $"http://localhost:{port}";
        using var page = await client.GetAsync(baseUrl + "/redirect", timeout.Token);
        Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
        var pageText = await page.Content.ReadAsStringAsync(timeout.Token);
        Equal(true, pageText.Contains("location.hash"));
        using var invalid = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/auth-result");
        invalid.Headers.Add("Origin", baseUrl);
        invalid.Content = new StringContent("#access_token=bad&id_token=bad&expires_in=3600&token_type=Bearer&state=wrong");
        using var refused = await client.SendAsync(invalid, timeout.Token);
        Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        using var foreign = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/auth-result");
        foreign.Headers.Add("Origin", "https://unrelated.example");
        foreign.Content = new StringContent($"#access_token=bad&id_token=bad&expires_in=3600&token_type=Bearer&state={state}");
        try { using var ignored = await client.SendAsync(foreign, timeout.Token); throw new Exception("Accepted unrelated origin"); }
        catch (HttpRequestException) { }
        using var valid = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/auth-result");
        valid.Headers.Add("Origin", baseUrl);
        valid.Content = new StringContent($"#access_token=test-access&id_token=test-id&expires_in=3600&token_type=Bearer&state={state}");
        using var accepted = await client.SendAsync(valid, timeout.Token);
        Equal(System.Net.HttpStatusCode.OK, accepted.StatusCode);
    }, timeout.Token);
    Equal("test-access", result?.AccessToken);
}));
tests.Add(("canceling browser login releases its local listener", async () =>
{
    var portReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var stop = new CancellationTokenSource();
    var run = new SystemBrowserAuth(AuthFlow.NewState(), 0).Run((_, port) => { portReady.TrySetResult(port); return Task.CompletedTask; }, stop.Token);
    var port = await portReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
    stop.Cancel();
    try { await run; throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
    try { listener.Start(); } finally { listener.Stop(); }
}));
tests.Add(("browser callback only uses loopback addresses", async () =>
{
    Equal(true, SystemBrowserAuth.SafeLocalAddresses([System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback]));
    Equal(false, SystemBrowserAuth.SafeLocalAddresses([]));
    Equal(false, SystemBrowserAuth.SafeLocalAddresses([System.Net.IPAddress.Loopback, System.Net.IPAddress.Parse("192.0.2.1")]));
    if (!System.Net.Sockets.Socket.OSSupportsIPv6) return;
    var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.IPv6Loopback, 0) { ExclusiveAddressUse = true };
    blocker.Start();
    try
    {
        var port = ((System.Net.IPEndPoint)blocker.LocalEndpoint).Port;
        var opened = false;
        try
        {
            await new SystemBrowserAuth(AuthFlow.NewState(), port).Run((_, _) => { opened = true; return Task.CompletedTask; }, CancellationToken.None);
            throw new Exception("Started without securing both loopback addresses");
        }
        catch (System.Net.Sockets.SocketException) { }
        Equal(false, opened);
    }
    finally { blocker.Stop(); }
}));
tests.Add(("system browser callback validates state on OAuth errors", () =>
{
    var state = AuthFlow.NewState();
    Equal<AuthResult?>(null, AuthFlow.ParseSystemBrowserFragment($"#error=access_denied&state={state}", state, now));
    try { AuthFlow.ParseSystemBrowserFragment("#error=access_denied&state=wrong", state, now); throw new Exception("Accepted wrong state"); }
    catch (InvalidDataException) { }
    return Task.CompletedTask;
}));
tests.Add(("default browser login uses a separate private profile", () =>
{
    var browser = @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe";
    Equal(browser, IsolatedBrowser.ExtractExecutable('"' + browser + "\" --single-argument %1"));
    var profile = Path.Combine(Path.GetTempPath(), "ValoAutoPick-PrivateLogin", Guid.NewGuid().ToString("N"));
    var url = new Uri("https://auth.riotgames.com/authorize?state=test");
    var start = IsolatedBrowser.CreateStartInfo(browser, profile, url);
    Equal(false, start.UseShellExecute);
    Equal(browser, start.FileName);
    Equal(true, start.ArgumentList.Contains("--user-data-dir=" + profile));
    Equal(true, start.ArgumentList.Contains("--incognito"));
    Equal(true, start.ArgumentList.Contains("--disable-sync"));
    Equal(url.AbsoluteUri, start.ArgumentList[^1]);
    var edge = IsolatedBrowser.CreateStartInfo(@"C:\Program Files\Microsoft\Edge\Application\msedge.exe", profile, url);
    Equal(true, edge.ArgumentList.Contains("--inprivate"));
    var firefox = IsolatedBrowser.CreateStartInfo(@"C:\Program Files\Mozilla Firefox\firefox.exe", profile, url);
    Equal(true, firefox.ArgumentList.Contains("-no-remote"));
    Equal(true, firefox.ArgumentList.Contains("-private-window"));
    Equal(true, firefox.ArgumentList.Contains(profile));
    try { IsolatedBrowser.CreateStartInfo(@"C:\Other\unknown.exe", profile, url); throw new Exception("Accepted an unsupported browser"); }
    catch (BrowserIsolationException) { }
    return Task.CompletedTask;
}));
tests.Add(("private browser cleanup is restricted to a generated profile", () =>
{
    var root = Path.Combine(Path.GetTempPath(), "ValoAutoPick-PrivateLogin");
    Equal(true, IsolatedBrowser.IsOwnedProfilePath(root, Path.Combine(root, Guid.NewGuid().ToString("N"))));
    Equal(false, IsolatedBrowser.IsOwnedProfilePath(root, root));
    Equal(false, IsolatedBrowser.IsOwnedProfilePath(root, Path.Combine(root, "not-a-generated-profile")));
    Equal(false, IsolatedBrowser.IsOwnedProfilePath(root, Path.Combine(root, "..", Guid.NewGuid().ToString("N"))));
    return Task.CompletedTask;
}));
tests.Add(("persistent login uses an isolated non-private profile and silent authorization", () =>
{
    var profile = Path.Combine(Path.GetTempPath(), "account-browser-test");
    var state = AuthFlow.NewState();
    var url = new Uri(AuthFlow.SystemBrowserUrl(state, true));
    Equal(true, url.Query.Contains("prompt=none"));
    Equal(false, new Uri(AuthFlow.SystemBrowserUrl(state)).Query.Contains("prompt=none"));
    var chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";
    var interactive = PersistentBrowser.CreateStartInfo(chrome, profile, url, false);
    Equal(true, interactive.ArgumentList.Contains("--user-data-dir=" + profile));
    Equal(true, interactive.ArgumentList.Contains("--restore-last-session"));
    Equal(false, interactive.ArgumentList.Contains("--incognito"));
    Equal(false, interactive.ArgumentList.Any(a => a.StartsWith("--remote-debugging", StringComparison.OrdinalIgnoreCase)));
    Equal(false, interactive.ArgumentList.Contains("--headless=new"));
    Equal(false, interactive.ArgumentList.Contains("--disable-extensions"));
    var background = PersistentBrowser.CreateStartInfo(chrome, profile, url, true);
    Equal(true, background.ArgumentList.Contains("--headless=new"));
    Equal(true, background.ArgumentList.Contains("--remote-debugging-port=0"));
    var firefox = PersistentBrowser.CreateStartInfo(@"C:\Program Files\Mozilla Firefox\firefox.exe", profile, url, true);
    Equal(System.Diagnostics.ProcessWindowStyle.Minimized, firefox.WindowStyle);
    Equal(false, firefox.ArgumentList.Contains("-private-window"));
    return Task.CompletedTask;
}));
tests.Add(("headless browser job stops its process when the owner closes", async () =>
{
    using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping.exe")
    {
        UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-n", "30", "127.0.0.1" }
    }) ?? throw new Exception("Could not start test process");
    using (var job = new BrowserProcessJob()) job.Add(child);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await child.WaitForExitAsync(timeout.Token);
}));
tests.Add(("automatic refresh rejects a different account", async () =>
{
    var transport = new Transport();
    using var api = new RiotApi(transport);
    try
    {
        await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default,
            "22222222-2222-2222-2222-222222222222");
        throw new Exception("Accepted another account");
    }
    catch (InvalidDataException) { }
    Equal(false, api.HasAccountSession);
    Equal(1, transport.Calls.Count);
}));
tests.Add(("local account token expiry is read without accepting malformed tokens", () =>
{
    var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"exp\":2000000000}"))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    Equal<DateTimeOffset?>(DateTimeOffset.FromUnixTimeSeconds(2000000000), RiotApi.TokenExpiry("a." + payload + ".b"));
    Equal<DateTimeOffset?>(null, RiotApi.TokenExpiry("not-a-jwt"));
    Equal<DateTimeOffset?>(null, RiotApi.TokenExpiry("a.invalid.b"));
    return Task.CompletedTask;
}));
tests.Add(("settings sanitize invalid values", () =>
{
    var guid = Guid.NewGuid().ToString(); var settings = new Settings { AgentId = guid, Region = "evil" }.Normalize();
    Equal(guid, settings.AgentId); Equal("auto", settings.Region); return Task.CompletedTask;
}));
tests.Add(("legacy settings ignore malformed priority values", () =>
{
    Equal("", Storage.Parse("""{"Priority":[123]}""").AgentId);
    var id = Guid.NewGuid().ToString();
    Equal(id, Storage.Parse("{\"Priority\":[\"" + id + "\"]}").AgentId);
    Equal(true, Storage.Parse("{\"SystemBrowserLogin\":true}").SystemBrowserLogin);
    return Task.CompletedTask;
}));
tests.Add(("incomplete party responses never join a queue", async () =>
{
    var invalidParties = new[]
    {
        """{"ID":"44444444-4444-4444-4444-444444444444","State":"DEFAULT"}""",
        """{"ID":"44444444-4444-4444-4444-444444444444","State":"DEFAULT","QueueEntryTime":"bad","RestrictedSeconds":0,"EligibleQueues":[],"QueueIneligibilities":[]}""",
        """{"ID":"44444444-4444-4444-4444-444444444444","State":"DEFAULT","QueueEntryTime":"0001-01-01T00:00:00Z","RestrictedSeconds":0,"EligibleQueues":[],"QueueIneligibilities":[{}]}""",
        """{"ID":"44444444-4444-4444-4444-444444444444","State":"DEFAULT","QueueEntryTime":"0001-01-01T00:00:00Z","RestrictedSeconds":"unknown","EligibleQueues":[],"QueueIneligibilities":[]}"""
    };
    foreach (var json in invalidParties)
    {
        var transport = new Transport { PartyResponse = json }; using var api = new RiotApi(transport);
        await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
        try { await new AutoQueueEngine(api, _ => { }).Tick(now, default); throw new Exception("Accepted incomplete party response"); }
        catch (InvalidDataException) { }
        Equal(false, transport.Calls.Any(call => call.Uri.AbsolutePath.EndsWith("/matchmaking/join")));
    }
}));
tests.Add(("a previous queue timestamp does not prevent requeueing from the lobby", async () =>
{
    var transport = new Transport { QueueEntryTime = "2026-11-05T12:00:00Z", PregameAvailable = false };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    var engine = new AutoQueueEngine(api, _ => { });
    Equal(false, (await api.GetQueueSnapshot(default)).IsInQueue);
    await engine.Tick(now, default);
    Equal(1, transport.Calls.Count(call => call.Uri.AbsolutePath.EndsWith("/matchmaking/join")));
    transport.PartyResponse = """{"ID":"44444444-4444-4444-4444-444444444444","State":"MATCHMAKING","Members":[{"Subject":"11111111-1111-1111-1111-111111111111","IsOwner":true}],"MatchmakingData":{"QueueID":"competitive"},"QueueEntryTime":"2026-11-05T12:00:00Z","RestrictedSeconds":0,"EligibleQueues":["competitive"],"QueueIneligibilities":[]}""";
    Equal(true, (await api.GetQueueSnapshot(default)).IsInQueue);
    await engine.Tick(now.AddSeconds(3), default);
    Equal(1, transport.Calls.Count(call => call.Uri.AbsolutePath.EndsWith("/matchmaking/join")));
}));
tests.Add(("queue match checks cover in-game, pregame, and idle", async () =>
{
    var transport = new Transport { CoregameAvailable = true, PregameAvailable = false };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    Equal(true, await api.IsInMatch(default));
    transport.CoregameAvailable = false; transport.PregameAvailable = true;
    Equal(true, await api.IsInMatch(default));
    transport.PregameAvailable = false;
    Equal(false, await api.IsInMatch(default));
    transport.GameStatus = 403;
    try { await api.IsInMatch(default); throw new Exception("Expected failure instead of an idle state"); }
    catch (ApiException e) { Equal(403, e.Status); }
}));
tests.Add(("malformed match players are reported as invalid data", async () =>
{
    var transport = new Transport { MatchResponse = """{"ID":"22222222-2222-2222-2222-222222222222","PregameState":"character_select_active","AllyTeam":{"Players":{}}}""" };
    using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    try { await api.GetMatch("22222222-2222-2222-2222-222222222222", default); throw new Exception("Accepted malformed players"); }
    catch (InvalidDataException) { }
}));
tests.Add(("region display uses understandable names and preserves PBE", () =>
{
    Equal("アジア太平洋（東京など）", RegionDisplay.Name("ap", "ap"));
    Equal("北アメリカ", RegionDisplay.Name("na", "na"));
    Equal("ブラジル", RegionDisplay.Name("br", "na"));
    Equal("テスト環境（PBE）", RegionDisplay.Name("na", "pbe"));
    Equal("ap", new Settings { Region = "ap" }.Normalize().Region);
    return Task.CompletedTask;
}));
tests.Add(("remote account login derives region and does not leak tokens to metadata API", async () =>
{
    var transport = new Transport(); using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "auto", default);
    Equal("11111111-1111-1111-1111-111111111111", api.Subject);
    Equal("ブラジル", api.RegionLabel); Equal("Test#0000", api.AccountName);
    Equal(true, api.HasAccountSession); Equal(4, transport.Calls.Count);
    Equal(HttpMethod.Put, transport.Calls[2].Method);
    Equal("", transport.Calls[3].Authorization);
    var match = await api.GetMatchId(default); Equal("22222222-2222-2222-2222-222222222222", match);
    Equal("glz-br-1.na.a.pvp.net", transport.Calls[^1].Uri.Host);
    Equal("Bearer fake-access", transport.Calls[^1].Authorization);
    Equal("fake-entitlement", transport.Calls[^1].Entitlement);
    var snapshot = await api.GetMatch(match!, default); Equal(1, snapshot.Allies.Count); Equal("/Game/Maps/Ascent/Ascent", snapshot.MapId);
    await api.Select(match!, "33333333-3333-3333-3333-333333333333", default);
    Equal(HttpMethod.Post, transport.Calls[^1].Method);
    await api.Lock(match!, "33333333-3333-3333-3333-333333333333", default);
    Equal(true, transport.Calls[^1].Uri.AbsolutePath.Contains("/lock/"));
    var queue = await api.GetQueueSnapshot(default);
    Equal("44444444-4444-4444-4444-444444444444", queue.PartyId); Equal("competitive", queue.QueueId);
    Equal(true, queue.IsLeader); Equal(true, queue.EligibleQueues.Contains("competitive")); Equal(false, queue.IsInQueue);
    transport.QueueEntryTime = "2026-11-05T12:00:00Z";
    Equal(false, (await api.GetQueueSnapshot(default)).IsInQueue);
    transport.QueueEntryTime = "0001-01-01T00:00:00Z";
    await api.EnterQueue(queue.PartyId, default);
    Equal(HttpMethod.Post, transport.Calls[^1].Method);
    Equal("/parties/v1/parties/44444444-4444-4444-4444-444444444444/matchmaking/join", transport.Calls[^1].Uri.AbsolutePath);
    await api.LeaveQueue(queue.PartyId, default);
    Equal(HttpMethod.Post, transport.Calls[^1].Method);
    Equal("/parties/v1/parties/44444444-4444-4444-4444-444444444444/matchmaking/leave", transport.Calls[^1].Uri.AbsolutePath);
    api.Logout(); Equal(false, api.HasAccountSession); Equal("", api.Subject);
}));
tests.Add(("remote 404 means idle and Retry-After is retained", async () =>
{
    var transport = new Transport(); using var api = new RiotApi(transport);
    await api.Login(new AuthResult("fake-access", "fake-id", now.AddHours(1)), "ap", default);
    transport.GameStatus = 404; Equal<string?>(null, await api.GetMatchId(default));
    transport.GameStatus = 429;
    try { await api.GetMatchId(default); throw new Exception("Expected 429"); }
    catch (ApiException e) { Equal(429, e.Status); Equal(17, e.RetrySeconds); }
    Equal("glz-ap-1.ap.a.pvp.net", transport.Calls[^1].Uri.Host);
}));
MatchDetailsData ParseMatch(string matchInfo) =>
    MatchDetailsParser.Parse($$"""{"matchInfo":{{matchInfo}},"players":[],"teams":[],"roundResults":[]}""").Match
    ?? throw new Exception("match-details payload did not parse");
tests.Add(("wishlist persists, tolerates corruption, matches offers and suppresses repeated cycles", () => {
    var root = Path.Combine(Path.GetTempPath(), "wishlist-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(root, "wishlist.json");
    try {
        var storage = new WishlistStorage(path); var state = storage.Load();
        Equal(true, state.NotificationsEnabled); state.SkinIds.Add("skin-a"); storage.Save(state);
        state = storage.Load(); Equal(true, state.SkinIds.Contains("SKIN-A"));
        var offer = new StorefrontOffer("offer", "level-a", "type", new Dictionary<string, long>());
        Equal("skin-a", WishlistStorage.MatchOffers(state, [offer], id => id == "level-a" ? "skin-a" : null).Single());
        Equal(0, WishlistStorage.MatchOffers(state, [offer], _ => "other").Count);
        Equal(true, WishlistStorage.ShouldNotify(state, "account:daily", "cycle1", true));
        state.NotifiedCycles["account:daily"] = "cycle1"; storage.Save(state); state = storage.Load();
        Equal(false, WishlistStorage.ShouldNotify(state, "account:daily", "cycle1", true));
        Equal(true, WishlistStorage.ShouldNotify(state, "account:daily", "cycle2", true));
        state.NotificationsEnabled = false; Equal(false, WishlistStorage.ShouldNotify(state, "account:daily", "cycle2", true));
        File.WriteAllText(path, "{invalid"); Equal(0, storage.Load().SkinIds.Count);
    } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    return Task.CompletedTask;
}));
tests.Add(("wallet accepts missing balances without inventing zeros", () => {
    using var json = System.Text.Json.JsonDocument.Parse("""{"Balances":{"85ad13f7-3d1b-5128-9eb2-7cd8ee0b5741":1200,"e59aa87c-4cbf-517a-5983-6e81511be9b7":35,"85ca954a-41f2-ce94-9b45-8ca3dd39a00d":987}}""");
    var wallet = WalletBalances.Parse(json.RootElement); Equal<long?>(1200, wallet.VP); Equal<long?>(35, wallet.RP); Equal<long?>(987, wallet.KC);
    using var missing = System.Text.Json.JsonDocument.Parse("""{"Balances":{"85ad13f7-3d1b-5128-9eb2-7cd8ee0b5741":0}}""");
    wallet = WalletBalances.Parse(missing.RootElement); Equal<long?>(0, wallet.VP); Equal<long?>(null, wallet.RP); Equal<long?>(null, wallet.KC);
    return Task.CompletedTask;
}));
tests.Add(("competitive updates attach by match ID and survive old and new archives", () => {
    using var json = System.Text.Json.JsonDocument.Parse("""{"Matches":[{"MatchID":"RANKED","RankedRatingEarned":21,"RankedRatingAfterUpdate":67,"TierAfterUpdate":15}]}""");
    var updates = CompetitiveUpdate.Parse(json.RootElement); var match = ParseMatch("""{"matchId":"ranked","queueID":"competitive"}""");
    var attached = CompetitiveUpdate.Attach(match, updates); Equal<int?>(21, attached.CompetitiveUpdate!.RankedRatingEarned);
    Equal<CompetitiveUpdate?>(null, CompetitiveUpdate.Attach(ParseMatch("""{"matchId":"other","queueID":"competitive"}"""), updates).CompetitiveUpdate);
    var root = Path.Combine(Path.GetTempPath(), "rr-" + Guid.NewGuid().ToString("N")); var subject = "11111111-1111-1111-1111-111111111111";
    try {
        var archive = new MatchHistoryArchive(root); var old = ParseMatch("""{"matchId":"old","queueID":"competitive"}""");
        archive.Save(subject, new[] { attached, old }.Select(MatchAnalyticsEngine.Analyze), new Dictionary<string,string>(), default);
        var oldPath = Directory.EnumerateFiles(Path.Combine(root, subject, "matches"), "*.json").Single(p => File.ReadAllText(p).Contains("\"old\""));
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(oldPath))!.AsObject(); node.Remove("CompetitiveUpdate"); File.WriteAllText(oldPath, node.ToJsonString());
        var loaded = archive.Load(subject, default); Equal(0, loaded.UnreadableCount); Equal<int?>(67, loaded.Matches.Single(m => m.Info.MatchId == "ranked").Match.CompetitiveUpdate!.RankedRatingAfterUpdate);
        Equal<CompetitiveUpdate?>(null, loaded.Matches.Single(m => m.Info.MatchId == "old").Match.CompetitiveUpdate);
    } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    return Task.CompletedTask;
}));
tests.Add(("trend orders samples and today uses the supplied local timezone", () => {
    var subject = "player"; var at = new DateTimeOffset(2026, 11, 25, 3, 0, 0, TimeSpan.Zero);
    MatchAnalytics Make(string id, DateTimeOffset start, bool win, int score) {
        var data = new MatchDetailsData(new MatchInfoData(id, "map", "competitive", start.ToUnixTimeMilliseconds(), null, ""),
            [new MatchPlayerData(subject, "", "", "blue", "agent", new MatchPlayerStatsData(score, 10, 5, 2, 10))],
            [new MatchTeamData("blue", win, win ? 13 : 5), new MatchTeamData("red", !win, win ? 5 : 13)], [], []);
        return MatchAnalyticsEngine.Analyze(data);
    }
    var matches = new[] { Make("new", at, true, 2200), Make("old", at.AddDays(-1), false, 1800) };
    var trend = MatchAnalyticsEngine.Trend(matches, subject, "ACS"); Equal("old,new", string.Join(',', trend.Select(p => p.MatchId))); Equal(220d, trend[1].Value);
    var today = MatchAnalyticsEngine.Today(matches, subject, at, TimeZoneInfo.Utc); Equal(1, today.MatchCount); Equal(1, today.Wins); Equal<double?>(220, today.AverageCombatScore);
    return Task.CompletedTask;
}));
tests.Add(("career analytics exclude other modes and retain RR tier and delta", () => {
    var subject = "player"; var at = new DateTimeOffset(2026, 11, 25, 3, 0, 0, TimeSpan.Zero);
    MatchAnalytics Make(string id, string queue, int score, bool win, int? tier, int? rr, int? delta) {
        var details = new MatchDetailsData(new MatchInfoData(id, "map", queue, at.ToUnixTimeMilliseconds(), null, ""),
            [new MatchPlayerData(subject, "", "", "blue", "agent", new MatchPlayerStatsData(score, 10, 5, 2, 10))],
            [new MatchTeamData("blue", win, win ? 13 : 5), new MatchTeamData("red", !win, win ? 5 : 13)], [], [])
            { CompetitiveUpdate = rr.HasValue ? new CompetitiveUpdate(id, delta, rr, tier) : null };
        return MatchAnalyticsEngine.Analyze(details);
    }
    var matches = new[] { Make("ranked", "competitive", 2200, true, 12, 24, 21), Make("unrated", "unrated", 5000, false, null, null, null) };
    var competitive = MatchAnalyticsEngine.CompetitiveOnly(matches).ToArray(); Equal(1, competitive.Length);
    var summary = MatchAnalyticsEngine.AnalyzeHistory(competitive, subject); Equal(1, summary.MatchCount); Equal(1, summary.Wins); Equal<double?>(220, summary.AverageCombatScore);
    var today = MatchAnalyticsEngine.Today(competitive, subject, at, TimeZoneInfo.Utc); Equal(1, today.MatchCount);
    var point = MatchAnalyticsEngine.Trend(competitive, subject, "RR推移").Single(); Equal(24d, point.Value); Equal<int?>(12, point.TierAfterUpdate); Equal<int?>(21, point.RankedRatingEarned);
    return Task.CompletedTask;
}));
tests.Add(("match parser keeps explicit custom indicator even when queueID is empty", () => {
    var custom = ParseMatch("""{"matchId":"m1","mapId":"/Game/Maps/Ascent/Ascent","queueID":"","isCustomGame":true}""");
    Equal<bool?>(true, custom.Info.IsCustomGame); Equal("", custom.Info.QueueId);
    Equal(MatchInfoData.CurrentFormatVersion, custom.Info.FormatVersion);
    Equal<bool?>(true, MatchAnalyticsEngine.IsCustomGame(custom)); Equal("custom", MatchAnalyticsEngine.DisplayQueueId(custom));
    var flowOnly = ParseMatch("""{"matchId":"m2","queueID":"","provisioningFlowID":"CustomGame"}""");
    Equal("custom", MatchAnalyticsEngine.DisplayQueueId(flowOnly));
    var notCustom = ParseMatch("""{"matchId":"m3","queueID":"","isCustomGame":false}""");
    Equal<bool?>(false, MatchAnalyticsEngine.IsCustomGame(notCustom)); Equal("", MatchAnalyticsEngine.DisplayQueueId(notCustom));
    var unreported = ParseMatch("""{"matchId":"m4","queueID":""}""");
    Equal<bool?>(null, unreported.Info.IsCustomGame); Equal<bool?>(null, MatchAnalyticsEngine.IsCustomGame(unreported));
    Equal("", MatchAnalyticsEngine.DisplayQueueId(unreported));
    var ranked = ParseMatch("""{"matchId":"m5","queueID":"competitive","isCustomGame":false}""");
    Equal("competitive", MatchAnalyticsEngine.DisplayQueueId(ranked));
    var noInfo = MatchDetailsParser.Parse("""{"players":[]}""").Match!;
    Equal<bool?>(null, MatchAnalyticsEngine.IsCustomGame(noInfo)); Equal("", MatchAnalyticsEngine.DisplayQueueId(noInfo));
    return Task.CompletedTask;
}));
tests.Add(("match archive preserves custom indicator and legacy empty-queue records show as custom", () => {
    var root = Path.Combine(Path.GetTempPath(), "QuickPickerArchiveTest-" + Guid.NewGuid().ToString("N"));
    var subject = "11111111-1111-1111-1111-111111111111";
    try {
        var archive = new MatchHistoryArchive(root);
        var current = ParseMatch("""{"matchId":"current-custom","queueID":"","isCustomGame":true}""");
        var explicitNotCustom = ParseMatch("""{"matchId":"explicit-not-custom","queueID":"","isCustomGame":false}""");
        var legacyCustom = ParseMatch("""{"matchId":"legacy-custom","mapId":"/Game/Maps/Ascent/Ascent","queueID":""}""");
        var legacyRanked = ParseMatch("""{"matchId":"legacy-ranked","queueID":"competitive"}""");
        var noInfo = MatchDetailsParser.Parse("""{"players":[]}""").Match!;
        var legacyNoInfo = noInfo with { Info = noInfo.Info with { MatchId = "legacy-no-info" } }; // as MatchHistoryForm does
        archive.Save(subject, new[] { current, explicitNotCustom, legacyCustom, legacyRanked, legacyNoInfo }.Select(MatchAnalyticsEngine.Analyze), new Dictionary<string, string>(), default);

        // Rewrite the legacy records exactly as builds before the indicator serialized them: no IsCustomGame / FormatVersion.
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, subject, "matches"), "*.json"))
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var info = node["Info"]!.AsObject();
            if (!((string)info["MatchId"]!).StartsWith("legacy-")) continue;
            Equal(true, info.Remove("IsCustomGame")); Equal(true, info.Remove("FormatVersion"));
            File.WriteAllText(path, node.ToJsonString());
        }

        var loaded = archive.Load(subject, default);
        Equal(0, loaded.UnreadableCount); Equal(5, loaded.Matches.Count);
        MatchDetailsData Loaded(string id) => loaded.Matches.Single(m => m.Info.MatchId == id).Match;
        Equal<bool?>(true, Loaded("current-custom").Info.IsCustomGame);
        Equal(MatchInfoData.CurrentFormatVersion, Loaded("current-custom").Info.FormatVersion);
        Equal("custom", MatchAnalyticsEngine.DisplayQueueId(Loaded("current-custom")));
        Equal<bool?>(false, Loaded("explicit-not-custom").Info.IsCustomGame);
        Equal("", MatchAnalyticsEngine.DisplayQueueId(Loaded("explicit-not-custom")));
        Equal<bool?>(null, Loaded("legacy-custom").Info.IsCustomGame); Equal(0, Loaded("legacy-custom").Info.FormatVersion);
        Equal("custom", MatchAnalyticsEngine.DisplayQueueId(Loaded("legacy-custom")));
        Equal("competitive", MatchAnalyticsEngine.DisplayQueueId(Loaded("legacy-ranked")));
        Equal<bool?>(null, MatchAnalyticsEngine.IsCustomGame(Loaded("legacy-no-info")));
        Equal("", MatchAnalyticsEngine.DisplayQueueId(Loaded("legacy-no-info")));
    } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    return Task.CompletedTask;
}));
const string SaveSubjectA = "11111111-1111-1111-1111-111111111111", SaveSubjectB = "33333333-3333-3333-3333-333333333333";
var noWeapons = new Dictionary<string, string>();
MatchAnalytics SaveAnalysis(string id) => MatchAnalyticsEngine.Analyze(ParseMatch($$"""{"matchId":"{{id}}","queueID":"competitive"}"""));
tests.Add(("match history save clears only the entries it wrote, keeping matches queued during the write", async () => {
    var fake = new FakeArchiveWrite { Block = true }; var queue = new MatchHistorySaveQueue(fake.Save);
    queue.Enqueue(SaveAnalysis("a"));
    var saving = queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default);
    Equal(true, fake.Started.Wait(5000));
    queue.Enqueue(SaveAnalysis("a")); queue.Enqueue(SaveAnalysis("b")); // a newer analysis of "a" and a new match
    fake.Release.Set();
    Equal(MatchHistorySaveOutcome.Saved, (await saving).Outcome);
    Equal(2, queue.PendingCount);
    Equal(MatchHistorySaveOutcome.Saved, (await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default)).Outcome);
    Equal(0, queue.PendingCount); Equal(2, fake.Written.Count);
    Equal("a,b", string.Join(",", fake.Written[1].Ids.Order()));
}));
tests.Add(("match history save timeout keeps entries pending and leaves no write running", async () => {
    var fake = new FakeArchiveWrite { Block = true }; var queue = new MatchHistorySaveQueue(fake.Save);
    queue.Enqueue(SaveAnalysis("a"));
    var result = await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromMilliseconds(100), default);
    Equal(MatchHistorySaveOutcome.TimedOut, result.Outcome);
    Equal(0, fake.Active); Equal(1, queue.PendingCount); Equal(0, fake.Written.Count);
    fake.Block = false;
    Equal(MatchHistorySaveOutcome.Saved, (await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default)).Outcome);
    Equal(0, queue.PendingCount); Equal(1, fake.MaxActive);
}));
tests.Add(("match history account switch cancels the old save and never writes its matches as the new account", async () => {
    var fake = new FakeArchiveWrite { Block = true }; var queue = new MatchHistorySaveQueue(fake.Save);
    queue.Enqueue(SaveAnalysis("old"));
    var oldSave = queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default);
    Equal(true, fake.Started.Wait(5000));
    queue.Reset();
    fake.Block = false;
    queue.Enqueue(SaveAnalysis("new"));
    var newResult = await queue.SaveAsync(SaveSubjectB, noWeapons, TimeSpan.FromSeconds(10), default);
    Equal(MatchHistorySaveOutcome.Superseded, (await oldSave).Outcome);
    Equal(MatchHistorySaveOutcome.Saved, newResult.Outcome);
    Equal(1, fake.MaxActive); Equal(0, queue.PendingCount);
    Equal(1, fake.Written.Count); Equal(SaveSubjectB, fake.Written[0].Subject); Equal("new", string.Join(",", fake.Written[0].Ids));
}));
tests.Add(("match history save failure is reported and the entries are retried by the next save", async () => {
    var fake = new FakeArchiveWrite { Throw = new IOException("disk full") }; var queue = new MatchHistorySaveQueue(fake.Save);
    queue.Enqueue(SaveAnalysis("a"));
    var failed = await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default);
    Equal(MatchHistorySaveOutcome.Failed, failed.Outcome); Equal(true, failed.Error is IOException); Equal(1, queue.PendingCount);
    fake.Throw = null;
    Equal(MatchHistorySaveOutcome.Saved, (await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default)).Outcome);
    Equal(0, queue.PendingCount); Equal("a", string.Join(",", fake.Written.Single().Ids));
}));
tests.Add(("match history save cancelled at shutdown does not touch the archive or the last account", async () => {
    var root = Path.Combine(Path.GetTempPath(), "QuickPickerSaveQueueTest-" + Guid.NewGuid().ToString("N"));
    try {
        var archive = new MatchHistoryArchive(root); var queue = new MatchHistorySaveQueue(archive);
        queue.Enqueue(SaveAnalysis("m1"));
        Equal(MatchHistorySaveOutcome.Saved, (await queue.SaveAsync(SaveSubjectA, noWeapons, TimeSpan.FromSeconds(10), default)).Outcome);
        Equal(SaveSubjectA, archive.LastSubject());
        queue.Reset(); queue.Enqueue(SaveAnalysis("m2"));
        using var shutdown = new CancellationTokenSource(); shutdown.Cancel();
        Equal(MatchHistorySaveOutcome.Superseded, (await queue.SaveAsync(SaveSubjectB, noWeapons, TimeSpan.FromSeconds(10), shutdown.Token)).Outcome);
        Equal(SaveSubjectA, archive.LastSubject()); Equal(false, Directory.Exists(Path.Combine(root, SaveSubjectB)));
        Equal(1, queue.PendingCount); Equal(1, archive.Load(SaveSubjectA, default).Matches.Count);
    } finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}));
const string CatalogA = "aaaaaaaa-0000-4000-8000-000000000001", CatalogB = "bbbbbbbb-0000-4000-8000-000000000002",
    CatalogC = "cccccccc-0000-4000-8000-000000000003", CatalogD = "dddddddd-0000-4000-8000-000000000004", CatalogE = "eeeeeeee-0000-4000-8000-000000000005";
List<Agent> CatalogEmbedded() => new() { new Agent(CatalogA, "Alpha", "Duelist", IsBaseContent: true), new Agent(CatalogB, "Bravo", "Sentinel"), new Agent(CatalogC, "Charlie", "Controller") };
List<Agent> CatalogFillerAgents(int count) => Enumerable.Range(0, count).Select(i => new Agent($"00000000-0000-4000-8000-{i:D12}", $"Filler {i}", "Duelist")).ToList();
object CatalogRemoteAgent(string uuid, string name, bool playable = true, bool isBase = false) =>
    new { uuid, displayName = name, isPlayableCharacter = playable, isBaseContent = isBase, role = new { uuid = "1b47567f-8f7b-444b-aae3-b0c634622d10", displayName = "イニシエーター" } };
List<object> CatalogRemoteFiller(int count) => CatalogFillerAgents(count).Select(a => CatalogRemoteAgent(a.Id, a.Name)).ToList();
string CatalogRemoteJson(IEnumerable<object> entries, int status = 200) => System.Text.Json.JsonSerializer.Serialize(new { status, data = entries });
void CatalogThrows<TException>(Action action) where TException : Exception
{ try { action(); } catch (TException) { return; } throw new Exception("Expected " + typeof(TException).Name); }
tests.Add(("agent catalogue merge keeps embedded agents a stale cache omits and appends new remote agents", () => {
    var embedded = CatalogEmbedded();
    // A stale cache from an older release: it lacks Alpha and Charlie, has an outdated name and an agent the release does not ship.
    var staleCache = new List<Agent> { new(CatalogB.ToUpperInvariant(), "Bravo (old)", ""), new(CatalogD, "Delta", "Initiator") };
    var remote = new List<Agent> { new(CatalogB, "Bravo 2", "Sentinel"), new(CatalogE, "Echo", "Duelist", IsBaseContent: true) };
    var merged = AgentCatalog.Merge(embedded, staleCache, remote);
    Equal(string.Join(",", CatalogA, CatalogB, CatalogC, CatalogD, CatalogE), string.Join(",", merged.Select(a => a.Id)));
    Equal("Bravo 2", merged[1].Name); Equal("Sentinel", merged[1].Role);
    Equal(true, merged[0].IsBaseContent); Equal(false, merged[4].IsBaseContent);
    // Remote or cached data must never grant access to an agent.
    var allowed = AgentAccess.WithBaseAgents([], merged);
    Equal(true, allowed.Contains(CatalogA)); Equal(false, allowed.Contains(CatalogE)); Equal(false, allowed.Contains(CatalogD));
    // A later refresh that omits agents never removes them from the live catalogue.
    var refreshed = AgentCatalog.Merge(embedded, merged, CatalogFillerAgents(10));
    Equal(true, AgentCatalog.ContainsAll(refreshed, merged)); Equal(15, refreshed.Count);
    Equal(false, AgentCatalog.ContainsAll(embedded, merged));
    return Task.CompletedTask;
}));
tests.Add(("remote agent catalogue parser keeps valid playable agents and rejects incomplete responses", () => {
    var entries = CatalogRemoteFiller(10);
    entries.Add(CatalogRemoteAgent(CatalogE.ToUpperInvariant(), "  Echo  ", isBase: true));
    entries.Add(CatalogRemoteAgent(CatalogE, "Echo duplicate"));
    entries.Add(CatalogRemoteAgent(CatalogA, "Alpha", playable: false));
    entries.Add(CatalogRemoteAgent("not-a-guid", "Broken"));
    entries.Add(CatalogRemoteAgent(CatalogB, "   "));
    entries.Add(CatalogRemoteAgent(CatalogC, "Bad\u0001Name"));
    entries.Add(CatalogRemoteAgent(CatalogD, new string('x', 65)));
    entries.Add("not an object");
    var parsed = AgentCatalog.ParseRemote(CatalogRemoteJson(entries));
    Equal(11, parsed.Count);
    var echo = parsed.Single(a => a.Id == CatalogE);
    Equal("Echo", echo.Name); Equal("イニシエーター", echo.Role); Equal("1b47567f-8f7b-444b-aae3-b0c634622d10", echo.RoleIconId); Equal(false, echo.IsBaseContent);
    CatalogThrows<InvalidDataException>(() => AgentCatalog.ParseRemote(CatalogRemoteJson(CatalogRemoteFiller(9))));
    CatalogThrows<InvalidDataException>(() => AgentCatalog.ParseRemote(CatalogRemoteJson(CatalogRemoteFiller(10), status: 500)));
    CatalogThrows<InvalidDataException>(() => AgentCatalog.ParseRemote("""{"status":200}"""));
    CatalogThrows<InvalidDataException>(() => AgentCatalog.ParseRemote("[]"));
    CatalogThrows<System.Text.Json.JsonException>(() => AgentCatalog.ParseRemote("""{"status":200,"data":["""));
    return Task.CompletedTask;
}));
tests.Add(("cached agent catalogue skips damaged entries and never trusts cached base access", () => {
    var json = $$"""[{"Id":"{{CatalogA}}","Name":"Alpha","IsBaseContent":true},{"Id":"bad","Name":"x"},42,{"Id":"{{CatalogB}}","Name":""},{"id":"{{CatalogC}}","name":"Charlie","roleIconId":"not-a-guid"}]""";
    var cached = AgentCatalog.ParseCatalogue(json, trustBaseContent: false);
    Equal(2, cached.Count); Equal(false, cached[0].IsBaseContent); Equal("Charlie", cached[1].Name); Equal("", cached[1].RoleIconId);
    Equal(true, AgentCatalog.ParseCatalogue(json, trustBaseContent: true)[0].IsBaseContent);
    CatalogThrows<InvalidDataException>(() => AgentCatalog.ParseCatalogue("{}", trustBaseContent: false));
    return Task.CompletedTask;
}));
tests.Add(("shipped agents.json passes catalogue validation without losing agents or base access", () => {
    string? path = null;
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null && path == null; dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, "src", "ValoAutoPick", "agents.json");
        if (File.Exists(candidate)) path = candidate;
    }
    if (path == null) throw new Exception("src/ValoAutoPick/agents.json was not found above the test output folder");
    var text = File.ReadAllText(path);
    var raw = System.Text.Json.JsonSerializer.Deserialize<List<Agent>>(text)!;
    var parsed = AgentCatalog.ParseCatalogue(text, trustBaseContent: true);
    Equal(raw.Count, parsed.Count); Equal(raw.Count(a => a.IsBaseContent), parsed.Count(a => a.IsBaseContent));
    Equal(raw.Count, AgentCatalog.Merge(parsed, [], CatalogFillerAgents(10)).Count - 10);
    return Task.CompletedTask;
}));
tests.Add(("agent cache update replaces damaged files atomically and keeps agents the remote omits", () => {
    var folder = Path.Combine(Path.GetTempPath(), "QuickPickerAgentCacheTest-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(folder, "agents.json");
    try {
        Directory.CreateDirectory(folder); File.WriteAllText(path, "{ not json");
        var firstRemote = CatalogFillerAgents(10); firstRemote.Add(new Agent(CatalogD, "Delta", "Initiator", IsBaseContent: true));
        Equal(11, AgentCatalog.UpdateCacheFile(path, [], firstRemote).Count);
        Equal(11, AgentCatalog.ReadCache(path)!.Count);
        // The next response drops Delta, renames an agent and adds Echo; the file alone must preserve Delta.
        var secondRemote = CatalogFillerAgents(10); secondRemote[0] = secondRemote[0] with { Name = "Renamed" }; secondRemote.Add(new Agent(CatalogE, "Echo", "Duelist"));
        var second = AgentCatalog.UpdateCacheFile(path, [], secondRemote);
        var onDisk = AgentCatalog.ReadCache(path)!;
        Equal(12, onDisk.Count); Equal(true, onDisk.Any(a => a.Id == CatalogD)); Equal("Renamed", onDisk[0].Name);
        Equal(false, onDisk.Any(a => a.IsBaseContent)); Equal(false, File.ReadAllText(path).Contains("\"IsBaseContent\": true"));
        // An identical refresh does not rewrite the file.
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        AgentCatalog.UpdateCacheFile(path, second, secondRemote);
        Equal(stamp, File.GetLastWriteTimeUtc(path));
        // If the file disappears, the in-memory cache still keeps every previously known agent.
        File.Delete(path);
        AgentCatalog.UpdateCacheFile(path, second, CatalogFillerAgents(10));
        Equal(12, AgentCatalog.ReadCache(path)!.Count);
        Equal(1, Directory.GetFiles(folder).Length);
        Equal(null, AgentCatalog.ReadCache(Path.Combine(folder, "missing.json")));
    } finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    return Task.CompletedTask;
}));
tests.Add(("agent and map choices survive a catalogue refresh without being replaced or cleared", () => {
    var embedded = CatalogEmbedded();
    var selected = new Agent(CatalogB.ToUpperInvariant(), "Bravo", "Sentinel");
    var refreshed = AgentCatalog.Merge(embedded, new List<Agent> { new Agent(CatalogB, "Bravo 2", "Sentinel") });
    var resolved = AgentCatalog.ResolveSelection(refreshed, selected)!;
    Equal(CatalogB, resolved.Id); Equal("Bravo 2", resolved.Name);
    var unknown = new Agent(CatalogD, "Delta", "");
    Equal(unknown, AgentCatalog.ResolveSelection(refreshed, unknown));
    Equal<Agent?>(null, AgentCatalog.ResolveSelection(refreshed, null));
    // Map choices are stored as IDs; every ID that was selectable before a refresh stays resolvable after it.
    var mapChoices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Ascent"] = CatalogD, ["Duality"] = CatalogC.ToUpperInvariant() };
    var current = AgentCatalog.Merge(embedded, new List<Agent> { unknown });
    var afterRefresh = AgentCatalog.Merge(embedded, current, CatalogFillerAgents(10));
    Equal(true, mapChoices.Values.All(id => afterRefresh.Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))));
    var saved = new Settings { AgentId = CatalogD, MapAgents = new(mapChoices, StringComparer.OrdinalIgnoreCase) }.Normalize();
    Equal(CatalogD, saved.AgentId); Equal(2, saved.MapAgents.Count);
    return Task.CompletedTask;
}));
var failures = 0;
foreach (var (name, test) in tests) try { await test(); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + ": " + e.Message); }
Console.WriteLine($"{tests.Count - failures}/{tests.Count} passed");
return failures == 0 ? 0 : 1;

sealed class Fake : IGameApi
{
    public string Subject => "me";
    public string? MatchId = "match-1", CoreMatchId, CoreMapId;
    public string? PartyState = "DEFAULT", LocalFlow;
    public string State = "character_select_active", SelfState = "", Selected = "", MapId = "";
    public bool IncludeSelf = true, LoseLockResponse, DirectLockConfirm;
    public List<Player> Others = [];
    public string? RejectAgent;
    public int Selects, Locks, SelectError, MatchIdCalls, MatchCalls;
    public Action? AfterSelect;
    public Task<string?> GetMatchId(CancellationToken ct) { ct.ThrowIfCancellationRequested(); MatchIdCalls++; return Task.FromResult(MatchId); }
    public Task<string?> GetCoreMatchId(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(CoreMatchId); }
    public Task<string?> GetCoreMapId(string id, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(CoreMapId); }
    public Task<string?> GetPartyState(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(PartyState); }
    public Task<string?> GetLocalGameFlowState(CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(LocalFlow); }
    public Task<MatchSnapshot> GetMatch(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); MatchCalls++; var players = new List<Player>(Others);
        if (IncludeSelf) players.Add(new(Subject, Selected, SelfState));
        return Task.FromResult(new MatchSnapshot(MatchId!, State, players, MapId));
    }
    public Task Select(string match, string agent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Selects++;
        if (agent == RejectAgent) throw new ApiException(400);
        if (SelectError > 0) throw new ApiException(SelectError);
        Selected = agent; SelfState = "selected"; AfterSelect?.Invoke(); return Task.CompletedTask;
    }
    public Task Lock(string match, string agent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Locks++; Selected = agent; SelfState = "locked";
        if (LoseLockResponse) throw new HttpRequestException();
        return Task.CompletedTask;
    }
    public Task<MatchSnapshot?> LockAndConfirm(string match, string agent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Locks++; Selected = agent; SelfState = "locked";
        if (LoseLockResponse) throw new HttpRequestException();
        if (!DirectLockConfirm) return Task.FromResult<MatchSnapshot?>(null);
        var players = new List<Player>(Others);
        if (IncludeSelf) players.Add(new(Subject, Selected, SelfState));
        return Task.FromResult<MatchSnapshot?>(new MatchSnapshot(MatchId!, State, players, MapId));
    }
}

sealed class FakeLiveTrackerSource : ILiveTrackerSource
{
    public string? CoreId, PregameId;
    public LiveRosterMatch? Game;
    public MatchSnapshot? Pregame;
    public bool PregameNotFound;
    public Task<string?> GetCoreMatchId(CancellationToken ct) => Task.FromResult(CoreId);
    public Task<LiveRosterMatch?> GetCoreLiveRoster(string matchId, CancellationToken ct) => Task.FromResult(Game);
    public Task<string?> GetMatchId(CancellationToken ct) => Task.FromResult(PregameId);
    public Task<MatchSnapshot> GetMatch(string matchId, CancellationToken ct) => PregameNotFound ? throw new ApiException(404) : Task.FromResult(Pregame!);
}

sealed class FakeArchiveWrite
{
    public readonly ManualResetEventSlim Started = new(false), Release = new(false);
    public volatile bool Block;
    public volatile Exception? Throw;
    public int Active, MaxActive;
    public readonly List<(string Subject, string[] Ids)> Written = [];
    public void Save(string subject, IReadOnlyList<MatchAnalytics> matches, IReadOnlyDictionary<string, string> weapons, CancellationToken token)
    {
        var active = Interlocked.Increment(ref Active);
        lock (Written) MaxActive = Math.Max(MaxActive, active);
        try
        {
            Started.Set();
            if (Block) Release.Wait(token);
            token.ThrowIfCancellationRequested();
            if (Throw is { } error) throw error;
            lock (Written) Written.Add((subject, matches.Select(match => match.Info.MatchId).ToArray()));
        }
        finally { Interlocked.Decrement(ref Active); }
    }
}

sealed class FakeQueue : IQueueApi
{
    public PartyQueueSnapshot Snapshot = new("44444444-4444-4444-4444-444444444444", "DEFAULT", "competitive", true, 0, ["competitive", "unrated"], []);
    public int Joins, Leaves;
    public bool InMatch;
    public string JoinedParty = "";
    public Action? OnSnapshot, OnMatchCheck;
    public Task<PartyQueueSnapshot> GetQueueSnapshot(CancellationToken ct) { ct.ThrowIfCancellationRequested(); OnSnapshot?.Invoke(); return Task.FromResult(Snapshot); }
    public Task<bool> IsInMatch(CancellationToken ct) { ct.ThrowIfCancellationRequested(); OnMatchCheck?.Invoke(); return Task.FromResult(InMatch); }
    public Task EnterQueue(string partyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Joins++; JoinedParty = partyId; Snapshot = Snapshot with { State = "MATCHMAKING" }; return Task.CompletedTask;
    }
    public Task LeaveQueue(string partyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Leaves++; Snapshot = Snapshot with { State = "DEFAULT", IsInQueue = false }; return Task.CompletedTask;
    }
}

sealed class Transport : HttpMessageHandler
{
    public List<(Uri Uri, HttpMethod Method, string Authorization, string Entitlement)> Calls = [];
    public int GameStatus = 200;
    public bool PregameAvailable = true, CoregameAvailable;
    public string QueueEntryTime = "0001-01-01T00:00:00Z";
    public string? PartyResponse, MatchResponse, OwnedAgentsResponse, HistoryResponse, NameResponse, RankResponse;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Calls.Add((req.RequestUri!, req.Method, req.Headers.Authorization?.ToString() ?? "", req.Headers.TryGetValues("X-Riot-Entitlements-JWT", out var headers) ? headers.Single() : ""));
        var json = req.RequestUri!.Host switch
        {
            "auth.riotgames.com" => """{"sub":"11111111-1111-1111-1111-111111111111","acct":{"game_name":"Test","tag_line":"0000"}}""",
            "entitlements.auth.riotgames.com" => """{"entitlements_token":"fake-entitlement"}""",
            "riot-geo.pas.si.riotgames.com" => """{"affinities":{"live":"br","pbe":"na"}}""",
            "valorant-api.com" => """{"data":{"riotClientVersion":"release-test"}}""",
            _ when req.RequestUri.AbsolutePath == "/name-service/v2/players" => NameResponse ?? "[]",
            _ when req.RequestUri.AbsolutePath.Contains("/competitiveupdates") => RankResponse ?? """{"Matches":[]}""",
            _ when req.RequestUri.AbsolutePath.Contains("/match-history/v1/history/") => HistoryResponse ?? """{"History":[]}""",
            _ when req.RequestUri.AbsolutePath.Contains("/store/v1/entitlements/") => OwnedAgentsResponse ?? """{"Entitlements":[]}""",
            _ when req.RequestUri.AbsolutePath.Contains("/parties/v1/players/") => """{"CurrentPartyID":"44444444-4444-4444-4444-444444444444"}""",
            _ when req.RequestUri.AbsolutePath.EndsWith("/matchmaking/join") => """{"ID":"44444444-4444-4444-4444-444444444444"}""",
            _ when req.RequestUri.AbsolutePath.EndsWith("/matchmaking/leave") => "{}",
            _ when req.RequestUri.AbsolutePath.Contains("/parties/v1/parties/") => PartyResponse ?? """{"ID":"44444444-4444-4444-4444-444444444444","State":"DEFAULT","Members":[{"Subject":"11111111-1111-1111-1111-111111111111","IsOwner":true}],"MatchmakingData":{"QueueID":"competitive"},"QueueEntryTime":"QUEUE_ENTRY_TIME","RestrictedSeconds":0,"EligibleQueues":["competitive","unrated"],"QueueIneligibilities":[]}""".Replace("QUEUE_ENTRY_TIME", QueueEntryTime),
            _ when req.RequestUri.AbsolutePath.Contains("/core-game/v1/matches/") => MatchResponse ?? """{"MatchID":"22222222-2222-2222-2222-222222222222","MapID":"/Game/Maps/Ascent/Ascent"}""",
            _ when req.RequestUri.AbsolutePath.Contains("/players/") => """{"MatchID":"22222222-2222-2222-2222-222222222222"}""",
            _ => MatchResponse ?? """{"ID":"22222222-2222-2222-2222-222222222222","PregameState":"character_select_active","MapID":"/Game/Maps/Ascent/Ascent","AllyTeam":{"Players":[{"Subject":"11111111-1111-1111-1111-111111111111","CharacterID":"","CharacterSelectionState":""}]}}"""
        };
        var status = req.RequestUri.Host.EndsWith(".pvp.net") ? GameStatus : 200;
        if (status == 200 && req.RequestUri.AbsolutePath.Contains("/core-game/v1/players/") && !CoregameAvailable) status = 404;
        if (status == 200 && req.RequestUri.AbsolutePath.Contains("/pregame/v1/players/") && !PregameAvailable) status = 404;
        var res = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(json) };
        if (status == 429) res.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
        return Task.FromResult(res);
    }
}
