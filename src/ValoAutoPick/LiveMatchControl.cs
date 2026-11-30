using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValoAutoPick;

internal sealed class LiveMatchControl : UserControl
{
    private readonly RiotApi? api;
    private IReadOnlyList<Agent> agents;
    private readonly CancellationTokenSource lifetime = new();
    private readonly LiveMatchState state = new();
    private readonly SpikeSideLiveEngine liveEngine;
    private readonly Label connection = NativePageStyle.Label("Riot 接続を確認中", NativePageStyle.Small, Theme.Muted);
    private readonly Label summary = NativePageStyle.Label("試合データを待っています", NativePageStyle.Subheading);
    private readonly Label details = new() { Visible = false };
    private readonly Label liveStatsLabel = new() { Visible = false };
    private readonly Label timelineLabel = new() { Visible = false };
    private readonly Label enginePerfLabel = new() { Visible = false };
    private readonly Label inspectorBadge = NativePageStyle.Label("待機中", NativePageStyle.SmallBold, Theme.Muted);
    private readonly ThemedButton playerDetailTab = new() { Text = "詳細", Compact = true, Variant = ButtonVariant.Tab, Selected = true, Size = new(76, 32) };
    private readonly ThemedButton liveStatsTab = new() { Text = "統計・交戦", Compact = true, Variant = ButtonVariant.Tab, Size = new(112, 32) };
    private readonly ThemedButton timelineTab = new() { Text = "履歴・R", Compact = true, Variant = ButtonVariant.Tab, Size = new(92, 32) };
    private readonly ThemedButton enginePerfTab = new() { Text = "Engine", Compact = true, Variant = ButtonVariant.Tab, Size = new(86, 32) };
    private readonly Panel playerDetailView = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface };
    private readonly Panel liveStatsView = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Visible = false };
    private readonly Panel timelineView = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Visible = false };
    private readonly Panel enginePerfView = new() { Dock = DockStyle.Fill, BackColor = Theme.Surface, Visible = false };
    private readonly LiveInspectorSurface playerDetailCanvas = new(LiveInspectorMode.PlayerDetail) { Dock = DockStyle.Fill, AccessibleName = "選択プレイヤーと対戦相手別の詳細" };
    private readonly LiveInspectorSurface liveStatsCanvas = new(LiveInspectorMode.LiveStats) { Dock = DockStyle.Fill, AccessibleName = "リアルタイム統計と対戦相手別の交戦成績" };
    private readonly LiveInspectorSurface timelineCanvas = new(LiveInspectorMode.Timeline) { Dock = DockStyle.Fill, AccessibleName = "キルタイムラインとラウンド履歴" };
    private readonly LiveInspectorSurface enginePerfCanvas = new(LiveInspectorMode.EnginePerf) { Dock = DockStyle.Fill, AccessibleName = "Live Engine パフォーマンス状態" };
    private readonly ThemedSelect perfModeSelect = new(["Ultra Light（超軽量・ログ中心）", "Balanced（標準・ログ＋限定認識）", "Precision（高精度・高頻度認識）"]) { AccessibleName = "Live Engine パフォーマンスモード" };
    private readonly SwitchToggle engineToggle = new("リアルタイム収集 (Live Engine) を有効化", true);
    private readonly SwitchToggle calibrationToggle = new("キルログ調整用サンプルを保存（PC 内のみ）", false);
    private int selectedDetailTab;
    private readonly Label emptyRoster = NativePageStyle.Label("マッチ待機中\n\nピック画面または試合が始まると、\nプレイヤーを表示します。", NativePageStyle.Reading, Theme.Muted);
    private readonly LiveRosterView roster = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer renderTimer = new() { Interval = 200 };
    private readonly System.Windows.Forms.Timer pollTimer = new() { Interval = 5000 };
    private bool dirty, connected;
    private bool polling;
    private int sessionGeneration;
    private DateTimeOffset nextRetry;
    // When the roster on screen was last confirmed by a successful refresh; null when nothing is on screen.
    private DateTimeOffset? lastSuccess;
    private string? selectedSlot;
    // Latest Live Engine snapshot; re-applied after each roster refresh, which rebuilds the players from the Riot client.
    private LiveMatchSnapshot engineSnapshot = LiveMatchSnapshot.Empty;
    private readonly Dictionary<string, (string GameName, string TagLine)> playerNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LiveRecentRank> playerRanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> rankRetries = new(StringComparer.OrdinalIgnoreCase);
    private string nameMatchId = "";
    private int nameGeneration;
    private bool resolvingNames;
    private bool resolvingRanks;
    private DateTimeOffset nextNameRetry;
    private DateTimeOffset nextRankRetry;
    // Party ID per player (only groups of two or more in this match) and a stable letter index per party.
    private readonly Dictionary<string, string> playerParties = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> partyIndexes = new(StringComparer.OrdinalIgnoreCase);
    private bool resolvingParties;
    private DateTimeOffset nextPartyLookup;
    // The match that just ended stays on screen until its final results arrive and the next match starts.
    private string endedMatchId = "";
    private DateTimeOffset endedAt;
    private DateTimeOffset nextFinalAttempt;
    private bool resolvingFinal, finalApplied, finalGaveUp;

    private static readonly TimeSpan FinalRetryInterval = TimeSpan.FromSeconds(10);
    // Riot usually publishes match details within a minute; stop asking after this long.
    private static readonly TimeSpan FinalGiveUpAfter = TimeSpan.FromMinutes(5);

    public LiveMatchControl() : this(null, []) { }
    public LiveMatchControl(RiotApi? api, IReadOnlyList<Agent> agents)
    {
        this.api = api; this.agents = agents;
        var cfg = Storage.Load();
        liveEngine = new SpikeSideLiveEngine(includeDefaultProviders: api is not null);
        liveEngine.Mode = cfg.LiveEngineMode switch
        {
            "ultralight" => LivePerformanceMode.UltraLight,
            "precision" => LivePerformanceMode.Precision,
            _ => LivePerformanceMode.Balanced
        };
        liveEngine.Enabled = cfg.LiveEngineEnabled;
        Dock = DockStyle.Fill; BackColor = Theme.Background;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Theme.Background, Padding = new Padding(0, UiMetrics.Px(this, 10), 0, 0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, UiMetrics.Px(this, 58)));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, UiMetrics.Px(this, 64)));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, UiMetrics.Px(this, 8)) };
        var title = NativePageStyle.Label("ライブトラッカー", NativePageStyle.Heading); title.Dock = DockStyle.Left; title.Width = UiMetrics.Px(this, 260);
        var refresh = new ThemedButton { Name = "liveRefresh", Text = "更新", Compact = true, Dock = DockStyle.Right, Width = UiMetrics.Px(this, 100) };
        refresh.Click += async (_, _) => await RefreshLiveAsync();
        connection.Dock = DockStyle.Fill; header.Controls.Add(connection); header.Controls.Add(refresh); header.Controls.Add(title);
        summary.Dock = DockStyle.Fill;
        summary.Padding = new Padding(UiMetrics.Px(this, 12), 0, UiMetrics.Px(this, 12), 0);
        var summaryCard = NativePageStyle.Card();
        summaryCard.Margin = new Padding(0, 0, 0, UiMetrics.Px(this, 10));
        summaryCard.Padding = Padding.Empty;
        summaryCard.Controls.Add(summary);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Theme.Background, Margin = Padding.Empty };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 61)); content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 39));
        var listCard = NativePageStyle.Card(); listCard.Margin = new Padding(0, 0, UiMetrics.Px(this, 10), 0);
        var detailCard = NativePageStyle.Card(); detailCard.Margin = Padding.Empty;
        roster.AccessibleName = "ピック中・試合中のプレイヤー";
        // Only a user selection (mouse, keyboard, accessibility) raises this; re-renders pass the slot back in without firing it.
        roster.SelectionChanged += (_, _) => { selectedSlot = roster.SelectedSlot; RenderDetails(); };
        listCard.Controls.Add(roster);
        emptyRoster.Dock = DockStyle.Fill; emptyRoster.TextAlign = ContentAlignment.MiddleCenter; emptyRoster.AutoEllipsis = false;
        emptyRoster.AccessibleName = "ライブトラッカーの待機状態";
        listCard.Controls.Add(emptyRoster);
        BuildDetailCard(detailCard, cfg);
        content.Controls.Add(listCard, 0, 0); content.Controls.Add(detailCard, 1, 0);
        root.Controls.Add(header, 0, 0); root.Controls.Add(summaryCard, 0, 1); root.Controls.Add(content, 0, 2); Controls.Add(root);
        // Raised on the engine's worker thread (and from the providers' timers): the roster state is only touched on the
        // UI thread, so the snapshot is handed over before it is applied.
        liveEngine.SnapshotUpdated += snap =>
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed || Disposing) return;
                    engineSnapshot = snap;
                    ApplyEngineSnapshot();
                    dirty = true;
                });
            }
            catch (InvalidOperationException) { }
        };
        if (api is not null && liveEngine.Enabled) liveEngine.Start();
        renderTimer.Tick += (_, _) => { if (ExpireStaleSnapshot()) dirty = true; if (dirty || selectedDetailTab == 3 && Visible) { dirty = false; RenderState(); } };
        renderTimer.Start();
        pollTimer.Tick += async (_, _) => await RefreshLiveAsync();
        // A roster that aged out while the tab was hidden must be gone before the tab is painted, not after the request returns.
        VisibleChanged += async (_, _) => { if (!Visible) return; if (ExpireStaleSnapshot()) { dirty = false; RenderState(); } if (api is not null) await RefreshLiveAsync(); };
        pollTimer.Start();
    }

    internal SpikeSideLiveEngine Engine => liveEngine;

    internal void SetWindowMinimized(bool minimized)
    {
        liveEngine.WindowMinimized = minimized;
        if (minimized) renderTimer.Stop();
        else if (!IsDisposed && !Disposing) renderTimer.Start();
    }

    private void BuildDetailCard(Control detailCard, Settings cfg)
    {
        var detailHeader = new Panel { Dock = DockStyle.Top, Height = UiMetrics.Px(this, 78), BackColor = Theme.Surface, Margin = Padding.Empty };
        var titleRow = new Panel { Dock = DockStyle.Top, Height = UiMetrics.Px(this, 32), BackColor = Theme.Surface, Margin = Padding.Empty };
        var detailTitle = NativePageStyle.Label("プレイヤー · 交戦データ", NativePageStyle.Subheading);
        detailTitle.Dock = DockStyle.Fill;
        inspectorBadge.Dock = DockStyle.Right;
        inspectorBadge.AutoSize = false;
        inspectorBadge.Width = UiMetrics.Px(this, 96);
        inspectorBadge.TextAlign = ContentAlignment.MiddleRight;
        titleRow.Controls.Add(detailTitle);
        titleRow.Controls.Add(inspectorBadge);

        var tabBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Surface,
            Margin = Padding.Empty,
            Padding = new Padding(0, UiMetrics.Px(this, 4), 0, UiMetrics.Px(this, 6))
        };
        var tabGap = new Padding(0, 0, UiMetrics.Px(this, 6), 0);
        playerDetailTab.Margin = tabGap;
        liveStatsTab.Margin = tabGap;
        timelineTab.Margin = tabGap;
        enginePerfTab.Margin = Padding.Empty;
        playerDetailTab.Click += (_, _) => SwitchDetailTab(0);
        liveStatsTab.Click += (_, _) => SwitchDetailTab(1);
        timelineTab.Click += (_, _) => SwitchDetailTab(2);
        enginePerfTab.Click += (_, _) => SwitchDetailTab(3);
        tabBar.Controls.AddRange([playerDetailTab, liveStatsTab, timelineTab, enginePerfTab]);
        var divider = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Theme.Border, Margin = Padding.Empty };
        detailHeader.Controls.Add(tabBar);
        detailHeader.Controls.Add(divider);
        detailHeader.Controls.Add(titleRow);

        void SelectPlayerBySubject(string playerId)
        {
            if (string.IsNullOrWhiteSpace(playerId)) return;
            var matchSlot = state.Players.FirstOrDefault(pair =>
                LiveMatchState.Text(pair.Value, "player_id").Equals(playerId, StringComparison.OrdinalIgnoreCase)).Key;
            if (matchSlot is not null) roster.SelectSlot(matchSlot);
        }
        playerDetailCanvas.OpponentClicked += SelectPlayerBySubject;
        liveStatsCanvas.OpponentClicked += SelectPlayerBySubject;

        playerDetailView.Controls.Add(playerDetailCanvas);
        liveStatsView.Controls.Add(liveStatsCanvas);
        timelineView.Controls.Add(timelineCanvas);

        var perfControls = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.Surface,
            Margin = Padding.Empty,
            Padding = new Padding(0, UiMetrics.Px(this, 6), 0, UiMetrics.Px(this, 6))
        };
        perfControls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        engineToggle.Checked = cfg.LiveEngineEnabled;
        engineToggle.Dock = DockStyle.Top;
        engineToggle.Height = UiMetrics.Px(this, 34);
        perfModeSelect.SelectedIndex = cfg.LiveEngineMode switch { "ultralight" => 0, "precision" => 2, _ => 1 };
        perfModeSelect.Dock = DockStyle.Top;
        perfModeSelect.Height = UiMetrics.Px(this, 38);

        engineToggle.CheckedChanged += (_, _) =>
        {
            liveEngine.Enabled = engineToggle.Checked;
            SaveLiveEnginePreferences();
            RenderEnginePanels();
        };
        perfModeSelect.SelectedIndexChanged += (_, _) =>
        {
            liveEngine.Mode = perfModeSelect.SelectedIndex switch
            {
                0 => LivePerformanceMode.UltraLight,
                2 => LivePerformanceMode.Precision,
                _ => LivePerformanceMode.Balanced
            };
            SaveLiveEnginePreferences();
            RenderEnginePanels();
        };

        // Opt-in, local only: saves killfeed crops and a game frame every 20 s so recognition can be tuned to the real screen.
        calibrationToggle.Dock = DockStyle.Top;
        calibrationToggle.Height = UiMetrics.Px(this, 34);
        calibrationToggle.CheckedChanged += (_, _) =>
        {
            liveEngine.SetCalibrationCapture(calibrationToggle.Checked);
            RenderEnginePanels();
        };

        perfControls.Controls.Add(engineToggle, 0, 0);
        perfControls.Controls.Add(perfModeSelect, 0, 1);
        perfControls.Controls.Add(calibrationToggle, 0, 2);
        enginePerfView.Controls.Add(enginePerfCanvas);
        enginePerfView.Controls.Add(perfControls);

        var bodyHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Margin = Padding.Empty, Padding = new Padding(0, UiMetrics.Px(this, 6), 0, 0) };
        bodyHost.Controls.Add(playerDetailView);
        bodyHost.Controls.Add(liveStatsView);
        bodyHost.Controls.Add(timelineView);
        bodyHost.Controls.Add(enginePerfView);

        detailCard.Controls.Add(bodyHost);
        detailCard.Controls.Add(detailHeader);
    }

    private void SwitchDetailTab(int index)
    {
        selectedDetailTab = index;
        playerDetailTab.Selected = index == 0;
        liveStatsTab.Selected = index == 1;
        timelineTab.Selected = index == 2;
        enginePerfTab.Selected = index == 3;
        playerDetailView.Visible = index == 0;
        liveStatsView.Visible = index == 1;
        timelineView.Visible = index == 2;
        enginePerfView.Visible = index == 3;
        playerDetailCanvas.ResetScroll();
        liveStatsCanvas.ResetScroll();
        timelineCanvas.ResetScroll();
        enginePerfCanvas.ResetScroll();
        RenderEnginePanels();
    }

    private void SaveLiveEnginePreferences()
    {
        try
        {
            var current = Storage.Load();
            current.LiveEngineEnabled = liveEngine.Enabled;
            current.LiveEngineMode = liveEngine.Mode switch
            {
                LivePerformanceMode.UltraLight => "ultralight",
                LivePerformanceMode.Precision => "precision",
                _ => "balanced"
            };
            Storage.Save(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void UpdateAgents(IReadOnlyList<Agent> updated)
    {
        agents = updated;
        if (state.Players.Count > 0) RenderState();
    }

    public void ResetSession()
    {
        sessionGeneration++;
        state.Reset();
        liveEngine.ResetSession();
        ClearEndedMatch();
        ResetNames();
        selectedSlot = null;
        lastSuccess = null;
        connected = false;
        nextRetry = DateTimeOffset.MinValue;
        connection.Text = "Riot にログインしてください";
        dirty = false;
        if (!IsDisposed && !Disposing) RenderState();
    }

    public Task NotifyAccountChangedAsync()
    {
        if (IsDisposed || Disposing) return Task.CompletedTask;
        if (api is null || !api.HasAccountSession)
        {
            ResetSession();
            return Task.CompletedTask;
        }
        sessionGeneration++;
        state.Reset();
        ClearEndedMatch();
        ResetNames();
        selectedSlot = null;
        lastSuccess = null;
        nextRetry = DateTimeOffset.MinValue;
        dirty = true;
        return Visible ? RefreshLiveAsync() : Task.CompletedTask;
    }

    internal Task RefreshLiveAsync(bool requireVisible = true)
    {
        if (api is null || IsDisposed || Disposing) return Task.CompletedTask;
        if (!api.HasAccountSession)
        {
            ResetSession();
            return Task.CompletedTask;
        }
        if ((requireVisible && !Visible) || polling || DateTimeOffset.UtcNow < nextRetry) return Task.CompletedTask;
        return RefreshLiveCoreAsync();
    }

    private async Task RefreshLiveCoreAsync()
    {
        if (api is null) return;
        polling = true;
        var generation = sessionGeneration;
        var subject = api.Subject;
        try
        {
            var snapshot = await LiveTrackerReader.ReadAsync(api, subject, lifetime.Token);
            var match = snapshot.Game;
            var pregame = snapshot.Pregame;
            if (IsDisposed || Disposing) return;
            if (generation != sessionGeneration || !api.HasAccountSession || !string.Equals(api.Subject, subject, StringComparison.OrdinalIgnoreCase))
            {
                if (!api.HasAccountSession) ResetSession();
                return;
            }
            connected = true;
            if (match is null && pregame is null && HoldEndedMatch())
            {
                StartFinalLookup(subject);
            }
            else if (match is null && pregame is null)
            {
                state.Reset();
                ClearEndedMatch();
                ResetNames();
                selectedSlot = null;
                connection.Text = "ピック画面・試合を待機中";
            }
            else
            {
                (int Allies, int Enemies)? score = null;
                if (match is not null)
                {
                    try { score = await api.GetLocalLiveScore(match.MapId, lifetime.Token); }
                    catch (Exception e) when (e is IOException or HttpRequestException or JsonException or InvalidOperationException or ClientUnavailableException) { }
                }
                if (IsDisposed || Disposing) return;
                if (generation != sessionGeneration || !api.HasAccountSession || !string.Equals(api.Subject, subject, StringComparison.OrdinalIgnoreCase))
                {
                    if (!api.HasAccountSession) ResetSession();
                    return;
                }
                var previousMatchId = state.Values.TryGetValue("match_id", out var prevId) ? prevId : "";
                var selectedPlayerId = selectedSlot is not null && state.Players.TryGetValue(selectedSlot, out var selectedPlayer)
                    ? LiveMatchState.Text(selectedPlayer, "player_id")
                    : "";
                var currentMatchId = match?.MatchId ?? pregame!.Id;
                if (!string.Equals(nameMatchId, currentMatchId, StringComparison.OrdinalIgnoreCase))
                {
                    ResetNames();
                    nameMatchId = currentMatchId;
                }
                ClearEndedMatch();
                if (match is not null) state.ReplaceRoster(match, subject, api.AccountName, agents);
                else state.ReplacePregame(pregame!, subject, api.AccountName, agents);
                state.ApplyNames(playerNames);
                state.ApplyRanks(playerRanks);
                state.ApplyParties(playerParties);
                if (!string.Equals(previousMatchId, currentMatchId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedSlot = null;
                }
                else if (selectedPlayerId.Length > 0)
                {
                    selectedSlot = state.Players.FirstOrDefault(pair =>
                        string.Equals(LiveMatchState.Text(pair.Value, "player_id"), selectedPlayerId, StringComparison.OrdinalIgnoreCase)).Key;
                }
                if (score is { } s)
                {
                    state.SetScore(s.Allies, s.Enemies);
                    liveEngine.ApplyLiveScore(currentMatchId, s.Allies, s.Enemies, LiveEventSource.ClientApi);
                }
                liveEngine.SyncRosterFromClient(
                    matchId: currentMatchId,
                    mapId: match?.MapId ?? pregame!.MapId,
                    modeId: match?.ModeId ?? "",
                    stage: match is not null ? "game" : "pregame",
                    selfSubject: subject,
                    selfName: api.AccountName,
                    gamePlayers: match?.Players,
                    pregameAllies: pregame?.Allies,
                    agentCatalog: agents,
                    resolvedNames: playerNames);
                // ReplaceRoster above rebuilt the players; put the engine's live values back on them.
                engineSnapshot = liveEngine.Snapshot;
                ApplyEngineSnapshot();
                connection.Text = match is not null
                    ? "試合情報 · 約5秒ごとに更新"
                    : "味方のピック · 約5秒ごとに更新";
                StartNameLookup(subject);
                StartRankLookup(subject);
                StartPartyLookup(subject);
            }
            lastSuccess = DateTimeOffset.UtcNow;
            dirty = true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (ApiException e) when (e.Status == 429)
        {
            nextRetry = DateTimeOffset.UtcNow.AddSeconds(e.RetrySeconds);
            if (!IsDisposed && !Disposing && generation == sessionGeneration) KeepOrDropSnapshot("通信制限のため、しばらく待って再試行します");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException or ClientUnavailableException or ApiException)
        {
            if (!IsDisposed && !Disposing && generation == sessionGeneration) KeepOrDropSnapshot("試合情報を取得できませんでした。再試行します");
        }
        finally { polling = false; }
    }

    private void ResetNames()
    {
        nameGeneration++;
        nameMatchId = "";
        playerNames.Clear();
        playerRanks.Clear();
        rankRetries.Clear();
        playerParties.Clear();
        partyIndexes.Clear();
        nextPartyLookup = DateTimeOffset.MinValue;
        nextNameRetry = DateTimeOffset.MinValue;
        nextRankRetry = DateTimeOffset.MinValue;
    }


    private void StartNameLookup(string subject)
    {
        if (api is null || resolvingNames || DateTimeOffset.UtcNow < nextNameRetry) return;
        var missing = state.Players.Values.Select(player => LiveMatchState.Text(player, "player_id"))
            .Where(id => Guid.TryParse(id, out _) && !id.Equals(subject, StringComparison.OrdinalIgnoreCase) && !playerNames.ContainsKey(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length == 0) return;
        _ = ResolveNamesAsync(missing, subject, nameGeneration);
    }

    private async Task ResolveNamesAsync(string[] ids, string subject, int generation)
    {
        if (api is null) return;
        resolvingNames = true;
        try
        {
            var names = await api.GetPlayerNames(ids, lifetime.Token);
            if (IsDisposed || Disposing || generation != nameGeneration || !api.HasAccountSession ||
                !string.Equals(subject, api.Subject, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var id in ids)
                if (names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name.GameName)) playerNames[id] = name;
            state.ApplyNames(playerNames);
            dirty = true;
            nextNameRetry = DateTimeOffset.UtcNow.AddSeconds(30);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        {
            if (generation == nameGeneration)
                nextNameRetry = DateTimeOffset.UtcNow.AddSeconds(e is ApiException { Status: 429 } limited ? limited.RetrySeconds : 15);
        }
        finally { resolvingNames = false; }
    }

    // True when the roster on screen is a match that has just ended (or already shows its final results) and should
    // stay visible instead of being cleared while no new match has started.
    private bool HoldEndedMatch()
    {
        if (!state.Values.TryGetValue("match_id", out var matchId) || !Guid.TryParse(matchId, out _) || state.Players.Count == 0) return false;
        var stage = state.Values.TryGetValue("stage", out var s) ? s : "";
        if (stage == "game" && endedMatchId.Length == 0)
        {
            endedMatchId = matchId; endedAt = DateTimeOffset.UtcNow; nextFinalAttempt = DateTimeOffset.UtcNow.AddSeconds(3);
            finalApplied = false; finalGaveUp = false;
            state.MarkEnded();
            dirty = true;
        }
        if (!endedMatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return false;
        connection.Text = finalApplied ? "試合終了 · 最終結果を表示中" : finalGaveUp ? "試合終了 · 結果を取得できませんでした" : "試合終了 · 結果を取得中";
        return true;
    }

    private void ClearEndedMatch()
    {
        endedMatchId = ""; finalApplied = false; finalGaveUp = false;
    }

    private void StartFinalLookup(string subject)
    {
        if (api is null || resolvingFinal || finalApplied || finalGaveUp || DateTimeOffset.UtcNow < nextFinalAttempt) return;
        if (DateTimeOffset.UtcNow - endedAt > FinalGiveUpAfter) { finalGaveUp = true; dirty = true; return; }
        _ = ResolveFinalAsync(endedMatchId, subject, sessionGeneration);
    }

    private async Task ResolveFinalAsync(string matchId, string subject, int generation)
    {
        if (api is null) return;
        resolvingFinal = true;
        nextFinalAttempt = DateTimeOffset.UtcNow + FinalRetryInterval;
        try
        {
            using var document = await api.GetMatchDetails(matchId, lifetime.Token);
            if (document is null) return; // Not published yet; try again on a later poll.
            var root = document.RootElement.Clone();
            var parsed = await Task.Run(() => MatchDetailsParser.Parse(root), lifetime.Token);
            if (IsDisposed || Disposing || generation != sessionGeneration || !api.HasAccountSession ||
                !string.Equals(subject, api.Subject, StringComparison.OrdinalIgnoreCase) || !endedMatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return;
            if (parsed.Match is not { } details || !details.Info.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return;
            var analytics = MatchAnalyticsEngine.Analyze(details);
            if (!state.ApplyFinalStats(analytics, subject)) return;
            liveEngine.ApplyPostMatchAnalytics(analytics, subject, agents);
            finalApplied = true;
            connection.Text = "試合終了 · 最終結果を表示中";
            dirty = true;
        }
        catch (ApiException e) when (e.Status == 429) { nextFinalAttempt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(10, e.RetrySeconds)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException or ClientUnavailableException) { }
        finally { resolvingFinal = false; }
    }

    // Parties rarely change during a match, so they are looked up every 30 s rather than on every 5 s poll.
    private void StartPartyLookup(string subject)
    {
        if (api is null || resolvingParties || DateTimeOffset.UtcNow < nextPartyLookup) return;
        var roster = state.Players.Values.Select(player => LiveMatchState.Text(player, "player_id"))
            .Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (roster.Length < 2) return;
        _ = ResolvePartiesAsync(roster, subject, nameGeneration);
    }

    private async Task ResolvePartiesAsync(string[] roster, string subject, int generation)
    {
        if (api is null) return;
        resolvingParties = true;
        nextPartyLookup = DateTimeOffset.UtcNow.AddSeconds(30);
        try
        {
            var groups = await api.GetLivePartyGroups(roster, lifetime.Token);
            if (generation != nameGeneration || IsDisposed || Disposing || !api.HasAccountSession ||
                !string.Equals(subject, api.Subject, StringComparison.OrdinalIgnoreCase)) return;
            playerParties.Clear();
            foreach (var pair in groups) playerParties[pair.Key] = pair.Value;
            // The local player's party takes the first letter; others follow in the order they were first seen.
            var ordered = groups.OrderByDescending(pair => pair.Key.Equals(subject, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Value).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var party in ordered)
                if (!partyIndexes.ContainsKey(party)) partyIndexes[party] = partyIndexes.Count;
            state.ApplyParties(playerParties);
            dirty = true;
        }
        catch (ApiException e) when (e.Status == 429) { if (generation == nameGeneration) nextPartyLookup = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, e.RetrySeconds)); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException or ClientUnavailableException) { }
        finally { resolvingParties = false; }
    }

    private int? PartyIndex(System.Text.Json.Nodes.JsonObject player) =>
        partyIndexes.TryGetValue(LiveMatchState.Text(player, "party"), out var index) ? index : null;

    private void StartRankLookup(string subject)
    {
        if (api is null || resolvingRanks || DateTimeOffset.UtcNow < nextRankRetry) return;
        var now = DateTimeOffset.UtcNow;
        var ids = state.Players.Values.Select(player => LiveMatchState.Text(player, "player_id"))
            .Where(id => Guid.TryParse(id, out _) && !playerRanks.ContainsKey(id) &&
                (!rankRetries.TryGetValue(id, out var retry) || now >= retry))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length > 0) _ = ResolveRanksAsync(ids, subject, nameGeneration);
    }

    private async Task ResolveRanksAsync(string[] ids, string subject, int generation)
    {
        if (api is null) return;
        resolvingRanks = true;
        try
        {
            foreach (var id in ids)
            {
                if (generation != nameGeneration || IsDisposed || Disposing || !api.HasAccountSession ||
                    !string.Equals(subject, api.Subject, StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    var rank = await api.GetPlayerRecentRank(id, lifetime.Token);
                    if (generation != nameGeneration || IsDisposed || Disposing || !api.HasAccountSession ||
                        !string.Equals(subject, api.Subject, StringComparison.OrdinalIgnoreCase)) return;
                    if (rank is not null) { playerRanks[id] = rank; state.ApplyRanks(playerRanks); dirty = true; }
                    else rankRetries[id] = DateTimeOffset.UtcNow.AddMinutes(1);
                }
                catch (ApiException e) when (e.Status == 429)
                {
                    if (generation == nameGeneration) nextRankRetry = DateTimeOffset.UtcNow.AddSeconds(e.RetrySeconds);
                    return;
                }
                catch (ApiException e) when (e.Status is 403 or 404)
                {
                    if (generation == nameGeneration) rankRetries[id] = DateTimeOffset.UtcNow.AddMinutes(1);
                }
                await Task.Delay(200, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e) when (e is ApiException or HttpRequestException or IOException or InvalidOperationException or JsonException or TaskCanceledException)
        {
            if (generation == nameGeneration) nextRankRetry = DateTimeOffset.UtcNow.AddSeconds(15);
        }
        finally { resolvingRanks = false; }
    }

    // After a failed refresh: keep the last confirmed roster only while LiveMatchState.IsExpired says it is still
    // trustworthy, and say when it was confirmed. Anything older is dropped together with the selection.
    private void KeepOrDropSnapshot(string reason)
    {
        connected = false;
        if (lastSuccess is { } at && state.Players.Count > 0 && !LiveMatchState.IsExpired(DateTimeOffset.UtcNow - at))
            connection.Text = $"{reason}（{at.ToLocalTime():HH:mm:ss} 時点の情報を表示中）";
        else
        {
            state.Reset(); ResetNames(); selectedSlot = null; lastSuccess = null;
            connection.Text = reason;
        }
        dirty = true;
    }

    // Runs on every render tick and when the tab is shown, so a retained roster also ages out during a 429 wait
    // or while the tab was hidden (no poll runs in either case). Returns true when it cleared the screen.
    private bool ExpireStaleSnapshot()
    {
        if (lastSuccess is not { } at || state.Players.Count == 0 || !LiveMatchState.IsExpired(DateTimeOffset.UtcNow - at)) return false;
        state.Reset(); ResetNames(); selectedSlot = null; lastSuccess = null; connected = false;
        connection.Text = "古い試合情報を消しました。再取得します";
        return true;
    }

    // Carries the Live Engine's in-match values into the tracker: round score, round number, phase and side, and the
    // local player's K/D/A (estimated from the kill feed, or confirmed). Only for the match on screen, and not once the
    // final match-details results have replaced the live values.
    private void ApplyEngineSnapshot()
    {
        var snap = engineSnapshot;
        if (api is null || !state.Values.TryGetValue("match_id", out var matchId) ||
            !snap.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase) ||
            !state.Values.TryGetValue("stage", out var stage) || stage != "game") return;
        if (snap.Score is { HasValue: true } score) state.SetScore(score.Value.Allies, score.Value.Enemies);
        int? round = snap.CurrentRound.HasValue ? snap.CurrentRound.Value : null;
        var phase = snap.RoundPhase switch
        {
            LiveRoundPhase.Buy => "buy", LiveRoundPhase.Combat => "combat", LiveRoundPhase.RoundEnd => "round_end",
            LiveRoundPhase.MatchEnd => "match_end", _ => ""
        };
        var side = snap.CurrentSide switch { LiveTeamSide.Attack => "attack", LiveTeamSide.Defense => "defense", _ => "" };
        state.SetRoundProgress(round, phase, side);
        if (snap.Kills.HasValue || snap.Deaths.HasValue || snap.Assists.HasValue)
        {
            var estimated = snap.Kills.Status != LiveDataStatus.Confirmed || snap.Deaths.Status != LiveDataStatus.Confirmed;
            state.SetLocalLiveKda(api.Subject,
                snap.Kills.HasValue ? snap.Kills.Value : null,
                snap.Deaths.HasValue ? snap.Deaths.Value : null,
                snap.Assists.HasValue ? snap.Assists.Value : null,
                estimated);
        }
    }

    private void RenderState()
    {
        string Field(string key) => state.Values.TryGetValue(key, out var value) && value.Length > 0 ? value : "—";
        var score = Field("score");
        try { if (JsonNode.Parse(score) is JsonObject s) score = $"{LiveMatchState.Text(s, "won")} : {LiveMatchState.Text(s, "lost")}"; } catch (JsonException) { }
        var map = Field("map");
        // While a failed refresh is holding the last roster, say so and hide the score: the score is the value that goes stale fastest.
        var holding = !connected && state.Players.Count > 0;
        var stateLabel = state.MatchEnded ? "試合終了" : holding ? "再接続待ち" : !connected ? "未接続" : state.Players.Count == 0 && map == "—" ? "試合待機中" : Field("stage") == "pregame" ? "ピック中" : "LIVE";
        var mode = ModeName(Field("game_mode"));
        var parts = new List<string> { stateLabel };
        if (map != "—") parts.Add(MapCatalog.Name(map));
        if (!string.IsNullOrEmpty(mode) && !Guid.TryParse(mode, out _)) parts.Add(mode);
        if (score != "—" && !holding) parts.Add(score);
        if (Field("stage") == "final")
        {
            var outcome = Field("match_outcome") switch { "victory" => "勝利", "defeat" => "敗北", "draw" => "引き分け", _ => "" };
            parts.Insert(1, outcome.Length > 0 ? $"最終結果 · {outcome}" : "最終結果");
        }
        else if (Field("stage") == "game")
        {
            // Team Deathmatch and Deathmatch have no rounds, phases or sides to show.
            var roundless = mode is "チームデスマッチ" or "デスマッチ";
            if (!state.MatchEnded && !holding && !roundless)
            {
                if (Field("round_number") is { } round && round != "—") parts.Add($"ラウンド {round}");
                var phase = Field("round_phase") switch { "buy" => "購入フェーズ", "combat" => "戦闘中", "round_end" => "ラウンド終了", "match_end" => "試合終了", _ => "" };
                if (phase.Length > 0) parts.Add(phase);
                var side = Field("team_side") switch { "attack" => "攻撃側", "defense" => "防衛側", _ => "" };
                if (side.Length > 0) parts.Add(side);
            }
            var localLive = state.Players.Values.Any(p => LiveMatchState.Text(p, "is_local") == "true" && LiveMatchState.Text(p, "kills").Length > 0);
            parts.Add(state.MatchEnded ? "結果を取得中" : localLive ? "自分の K/D/A を表示中 · 全員の成績は試合後" : "成績は試合終了後に表示");
        }
        summary.Text = string.Join("    ", parts);
        emptyRoster.Text = !connected && state.Players.Count == 0
            ? "接続を確認中\n\nRiot に接続すると、試合情報を表示します。"
            : "マッチ待機中\n\nピック画面または試合が始まると、\nプレイヤーを表示します。";
        emptyRoster.Visible = state.Players.Count == 0;
        roster.Visible = state.Players.Count > 0;
        if (emptyRoster.Visible) emptyRoster.BringToFront();
        var rows = BuildRosterRows(out var arrangement);
        roster.SetRows(rows, arrangement, selectedSlot);
        // A slot that is no longer in the roster cannot stay selected, or the details would describe a player who left.
        selectedSlot = roster.SelectedSlot;
        RenderDetails();
        RenderEnginePanels();
    }

    // One row per player actually present in the state: nothing is invented to fill a side, and players whose team
    // is unknown are kept in their own group instead of being dropped.
    private List<LiveRosterRow> BuildRosterRows(out LiveRosterLayout arrangement)
    {
        var stage = state.Values.TryGetValue("stage", out var s) ? s : "";
        var isPregame = stage == "pregame";
        var rows = new List<LiveRosterRow>();
        foreach (var pair in state.Players.OrderBy(p => int.TryParse(p.Key, out var n) ? n : int.MaxValue).ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            var p = pair.Value;
            string V(string key) { var text = LiveMatchState.Text(p, key); return text.Length == 0 ? "—" : text; }
            var side = V("teammate") switch { "true" => LiveRosterSide.Ally, "false" => LiveRosterSide.Enemy, _ => LiveRosterSide.Unknown };
            var agentName = AgentDisplayName(p);
            var kda = V("kills") == "—" && V("deaths") == "—" && V("assists") == "—" ? "—" : $"{V("kills")} / {V("deaths")} / {V("assists")}";
            // Values estimated from the kill feed during the match are marked so they are not read as final.
            if (kda != "—" && LiveMatchState.Text(p, "kda_estimated") == "true") kda = "≈ " + kda;
            int? tier = int.TryParse(LiveMatchState.Text(p, "rank_tier"), out var t) ? t : null;
            int? peakTier = int.TryParse(LiveMatchState.Text(p, "peak_rank_tier"), out var pt) ? pt : null;
            var status = isPregame ? V("selection") : FinalStatus(p) ?? side switch { LiveRosterSide.Ally => "味方", LiveRosterSide.Enemy => "相手", _ => "不明" };
            rows.Add(new LiveRosterRow(pair.Key, side, V("name"), agentName, AgentId(p, agentName), tier, V("rank"), kda, status,
                LiveMatchState.Text(p, "is_local") == "true", isPregame && V("selection") != "確定", PartyIndex(p), peakTier, V("peak_rank"),
                int.TryParse(V("kills"), out var kills) && int.TryParse(V("deaths"), out var deaths)
                    ? $"K/D {(deaths == 0 ? kills : kills / (double)deaths):0.00}" : ""));
        }
        var allies = rows.Count(r => r.Side == LiveRosterSide.Ally);
        var enemies = rows.Count(r => r.Side == LiveRosterSide.Enemy);
        var freeForAll = !isPregame && (ModeName(state.Values.TryGetValue("game_mode", out var mode) ? mode : "") == "デスマッチ" ||
            stage is "game" or "final" && Math.Max(allies, enemies) > 5 && Math.Min(allies, enemies) <= 1);
        arrangement = isPregame ? LiveRosterLayout.Pregame : freeForAll ? LiveRosterLayout.FreeForAll : LiveRosterLayout.Teams;
        if (freeForAll) rows = rows.Select(r => r.Status is "味方" or "相手" or "不明" ? r with { Status = r.IsLocal ? "自分" : "相手" } : r).ToList();
        return rows;
    }

    private string AgentDisplayName(System.Text.Json.Nodes.JsonObject player)
    {
        var id = LiveMatchState.Text(player, "agent_id");
        if (Guid.TryParse(id, out _) && agents.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } agent) return agent.Name;
        var character = LiveMatchState.Text(player, "character");
        return character.Length == 0 ? "—" : character;
    }

    private string AgentId(System.Text.Json.Nodes.JsonObject player, string agentName)
    {
        var id = LiveMatchState.Text(player, "agent_id");
        if (id.Length > 0) return id;
        // Without an ID, map the agent's name back so the embedded icon can still be shown.
        return agents.FirstOrDefault(a => a.Name.Equals(agentName, StringComparison.OrdinalIgnoreCase))?.Id ?? "";
    }

    private IReadOnlyList<LiveDuelRowModel> BuildDuelRowModels(LiveMatchSnapshot snap, string? selectedEnemySubject)
    {
        if (snap.Opponents.Count == 0) return [];
        var list = new List<LiveDuelRowModel>(snap.Opponents.Count);
        foreach (var d in snap.Opponents
            .OrderByDescending(o => o.KillsAgainst + o.DeathsAgainst)
            .ThenByDescending(o => o.KillsAgainst)
            .ThenBy(o => o.AgentName, StringComparer.Ordinal))
        {
            var resolvedAgentId = LiveAgentVisuals.ResolveAgentId(d.AgentId, d.PlayerId, d.AgentName, state, agents);
            var agentLabel = LiveAgentVisuals.ResolveAgentDisplayName(resolvedAgentId, d.AgentName, agents);
            var playerName = d.Name;
            if (string.IsNullOrWhiteSpace(playerName) && !string.IsNullOrWhiteSpace(d.PlayerId))
            {
                var rosterMatch = state.Players.Values.FirstOrDefault(p =>
                    LiveMatchState.Text(p, "player_id").Equals(d.PlayerId, StringComparison.OrdinalIgnoreCase));
                if (rosterMatch is not null) playerName = LiveMatchState.Text(rosterMatch, "name");
            }
            var isSelected = !string.IsNullOrEmpty(selectedEnemySubject) &&
                d.PlayerId.Equals(selectedEnemySubject, StringComparison.OrdinalIgnoreCase);
            list.Add(new LiveDuelRowModel(
                d.PlayerId,
                playerName,
                agentLabel,
                resolvedAgentId,
                d.KillsAgainst,
                d.DeathsAgainst,
                d.DamageDealt,
                d.DamageReceived,
                d.TopWeapon,
                d.Status,
                isSelected));
        }
        return list;
    }

    private void RenderDetails()
    {
        var snap = liveEngine.Snapshot;
        engineSnapshot = snap;
        var hasMatchingEngine = state.Values.TryGetValue("match_id", out var currentMatchId) &&
            currentMatchId.Length > 0 &&
            snap.MatchId.Equals(currentMatchId, StringComparison.OrdinalIgnoreCase);
        var activeSnap = hasMatchingEngine ? snap : LiveMatchSnapshot.Empty;
        var duelSource = activeSnap.Opponents.Any(d => d.Status == LiveDataStatus.Confirmed && (d.KillsAgainst > 0 || d.DeathsAgainst > 0))
            ? "確定"
            : "試合中の推定";

        var selfEntry = state.Players.Values.FirstOrDefault(pl => LiveMatchState.Text(pl, "is_local") == "true");
        var selfAgentName = selfEntry is not null ? AgentDisplayName(selfEntry) : "自分";
        var selfAgentId = selfEntry is not null ? LiveAgentVisuals.ResolveAgentId(AgentId(selfEntry, selfAgentName), LiveMatchState.Text(selfEntry, "player_id"), selfAgentName, state, agents) : "";

        if (selectedSlot is null || !state.Players.TryGetValue(selectedSlot, out var p))
        {
            details.Text = "プレイヤーを選択すると、試合中の情報を表示します。" + DuelSection(null);
            playerDetailCanvas.AccessibleDescription = details.Text;
            var idleDuels = BuildDuelRowModels(activeSnap, null);
            playerDetailCanvas.SetPlayerDetail(LivePlayerDetailModel.Empty(idleDuels, duelSource, selfAgentName, selfAgentId));
            return;
        }
        string V(string key) { var s = LiveMatchState.Text(p, key); return s.Length == 0 ? "—" : s; }
        var level = V("account_level");
        var isPregame = state.Values.TryGetValue("stage", out var stage) && stage == "pregame";
        var rank = V("rank") == "—" ? "取得中 / データなし" : V("rank") + (V("rank_rr") == "—" ? "" : $" · {V("rank_rr")} RR");
        var peakRank = V("peak_rank") == "—" ? "取得中 / データなし" : V("peak_rank");
        var team = V("teammate") switch { "true" => "味方", "false" => "相手", _ => "不明" };
        var pIndex = PartyIndex(p);
        var pCount = pIndex is not null ? state.Players.Values.Count(other => LiveMatchState.Text(other, "party") == LiveMatchState.Text(p, "party")) : 0;
        var party = pIndex is int partyIndex
            ? $"\n\nパーティ   {LiveRosterView.PartyLabel(partyIndex)}（{pCount}人）"
            : "";
        var playerSubject = LiveMatchState.Text(p, "player_id");
        var isLocal = LiveMatchState.Text(p, "is_local") == "true";
        details.Text = $"{V("name")}\n\nエージェント   {AgentDisplayName(p)}{party}\n\n直近コンペ後   {rank}\n\nピークランク   {peakRank}" +
            (isPregame ? $"\n\n選択状況   {V("selection")}" : $"\n\nチーム   {team}" + (level == "—" ? "" : $"\n\nアカウントレベル   {level}")) +
            (isPregame ? "\n\nピック中は味方を表示します。" : V("kills") == "—" ? "\n\nK/D/A などの成績は試合終了後に表示します。" : FinalDetails(p)) +
            (isPregame ? "" : DuelSection(isLocal ? null : playerSubject));
        playerDetailCanvas.AccessibleDescription = details.Text;

        var agentName = AgentDisplayName(p);
        var resolvedAgentId = LiveAgentVisuals.ResolveAgentId(AgentId(p, agentName), playerSubject, agentName, state, agents);
        int? rankTier = int.TryParse(LiveMatchState.Text(p, "rank_tier"), out var rt) ? rt : null;
        int? peakRankTier = int.TryParse(LiveMatchState.Text(p, "peak_rank_tier"), out var prt) ? prt : null;
        var side = V("teammate") switch { "true" => LiveRosterSide.Ally, "false" => LiveRosterSide.Enemy, _ => LiveRosterSide.Unknown };

        var statTiles = new List<(string Label, string Value, bool Highlight)>();
        if (!isPregame && V("kills") != "—")
        {
            var est = LiveMatchState.Text(p, "kda_estimated") == "true";
            statTiles.Add((est ? "K / D / A (推定)" : "K / D / A", $"{V("kills")} / {V("deaths")} / {V("assists")}", true));
            if (int.TryParse(V("kills"), out var k) && int.TryParse(V("deaths"), out var d))
                statTiles.Add(("K/D 比", $"{(d == 0 ? k : k / (double)d):0.00}", false));
            if (LiveMatchState.Text(p, "acs") is { Length: > 0 } acs) statTiles.Add(("ACS", acs, false));
            if (LiveMatchState.Text(p, "adr") is { Length: > 0 } adr) statTiles.Add(("ADR", adr, false));
            if (LiveMatchState.Text(p, "hs_percent") is { Length: > 0 } hs) statTiles.Add(("HS率", $"{hs}%", false));
            if (LiveMatchState.Text(p, "damage") is { Length: > 0 } dmg) statTiles.Add(("与ダメージ", dmg, false));
            var fk = LiveMatchState.Text(p, "first_kills");
            var fd = LiveMatchState.Text(p, "first_deaths");
            if (fk.Length > 0 || fd.Length > 0)
                statTiles.Add(("FK / FD", $"{(fk.Length > 0 ? fk : "—")} / {(fd.Length > 0 ? fd : "—")}", false));
        }

        var selectedEnemyId = !isPregame && !isLocal && side != LiveRosterSide.Ally ? playerSubject : null;
        var allDuels = isPregame ? [] : BuildDuelRowModels(activeSnap, selectedEnemyId);
        var selectedDuel = selectedEnemyId is not null
            ? allDuels.FirstOrDefault(d => d.PlayerId.Equals(selectedEnemyId, StringComparison.OrdinalIgnoreCase))
            : null;

        playerDetailCanvas.SetPlayerDetail(new LivePlayerDetailModel(
            HasSelection: true,
            PlayerId: playerSubject,
            Name: V("name"),
            AgentName: agentName,
            AgentId: resolvedAgentId,
            Side: side,
            IsLocal: isLocal,
            IsPregame: isPregame,
            SelectionState: V("selection"),
            AccountLevel: level == "—" ? "" : level,
            PartyIndex: pIndex,
            PartyCount: pCount,
            RankName: V("rank") == "—" ? "データなし" : V("rank"),
            RankRr: V("rank_rr") == "—" ? "" : $"{V("rank_rr")} RR",
            RankTier: rankTier,
            PeakRankName: V("peak_rank") == "—" ? "データなし" : V("peak_rank"),
            PeakRankTier: peakRankTier,
            Stats: statTiles,
            StatsHint: isPregame ? "ピック中は味方チームの選択状況とランクを表示します。" : "K/D/A・ダメージ等の詳細成績は取得され次第ここに表示されます。",
            SelfAgentName: selfAgentName,
            SelfAgentId: selfAgentId,
            SelectedEnemyDuel: selectedDuel,
            Duels: allDuels,
            DuelSource: duelSource));
    }

    // Head-to-head from the Live Engine for the match on screen: for the local player (or nobody selected) every
    // opponent with "倒した / 倒された" counts; for a selected opponent, the duel with that player only.
    private string DuelSection(string? opponentSubject)
    {
        var snap = engineSnapshot;
        if (!state.Values.TryGetValue("match_id", out var matchId) || !snap.MatchId.Equals(matchId, StringComparison.OrdinalIgnoreCase)) return "";
        var duels = snap.Opponents;
        var source = duels.Any(d => d.Status == LiveDataStatus.Confirmed && (d.KillsAgainst > 0 || d.DeathsAgainst > 0)) ? "確定" : "試合中の推定";
        string Label(OpponentDuelStat d)
        {
            var name = d.Name.Length > 0 && d.Name != d.AgentName ? $"{d.AgentName}  {d.Name}" : d.AgentName.Length > 0 ? d.AgentName : d.Name;
            return name.Length > 0 ? name : "不明";
        }
        if (opponentSubject is not null)
        {
            var duel = duels.FirstOrDefault(d => d.PlayerId.Equals(opponentSubject, StringComparison.OrdinalIgnoreCase));
            if (duel is null) return "";
            return $"\n\nあなたとの対戦（{source}）\n倒した {duel.KillsAgainst} 回 · 倒された {duel.DeathsAgainst} 回";
        }
        if (duels.Count == 0) return "";
        var lines = duels
            .OrderByDescending(d => d.KillsAgainst + d.DeathsAgainst).ThenBy(d => Label(d), StringComparer.Ordinal)
            .Select(d => $"{Label(d)}\n    倒した {d.KillsAgainst} · 倒された {d.DeathsAgainst}");
        var anyDuel = duels.Any(d => d.KillsAgainst > 0 || d.DeathsAgainst > 0);
        return $"\n\n対戦相手別（{source}）\n" + string.Join("\n", lines) +
            (anyDuel ? "" : "\n\n試合中のキルはまだ読み取れていません。試合後に確定値を表示します。");
    }

    // After the match the status column shows each player's ACS.
    private static string? FinalStatus(System.Text.Json.Nodes.JsonObject p) =>
        LiveMatchState.Text(p, "acs") is { Length: > 0 } acs ? $"ACS {acs}" : null;

    private void RenderEnginePanels()
    {
        if (IsDisposed || Disposing) return;
        var snap = liveEngine.Snapshot;
        engineSnapshot = snap;

        var statusBadge = LiveMetric<int>.StatusLabel(snap.OverallStatus);
        inspectorBadge.Text = snap.MatchId.Length == 0 && state.Players.Count == 0
            ? "待機中"
            : state.Values.TryGetValue("stage", out var stg) && stg == "pregame"
                ? "ピック中"
                : statusBadge;
        inspectorBadge.ForeColor = snap.OverallStatus switch
        {
            LiveDataStatus.Confirmed => Theme.Green,
            LiveDataStatus.Partial or LiveDataStatus.Estimated => Theme.Friendly,
            _ => Theme.Muted
        };

        var roundText = snap.CurrentRound.Format(r => $"R{r}");
        var phaseText = snap.RoundPhase switch
        {
            LiveRoundPhase.Warmup => "ウォームアップ",
            LiveRoundPhase.Buy => "購入フェーズ",
            LiveRoundPhase.Combat => "戦闘フェーズ",
            LiveRoundPhase.RoundEnd => "ラウンド終了",
            LiveRoundPhase.MatchEnd => "試合終了",
            _ => "待機中"
        };
        var sideText = snap.CurrentSide switch
        {
            LiveTeamSide.Attack => "攻撃側 (ATK)",
            LiveTeamSide.Defense => "防衛側 (DEF)",
            _ => "—"
        };

        // 1. Live Stats, Opponent Duel Matrix & Weapons
        var sb = new System.Text.StringBuilder(512);
        sb.AppendLine($"[データ状態: {statusBadge}]   ラウンド: {roundText} ({phaseText} · {sideText})");
        if (snap.StartedMidMatch && snap.Stage != "final")
            sb.AppendLine("※ 試合途中から取得を開始したため部分取得として表示しています");
        sb.AppendLine();
        sb.AppendLine($"K / D / A     {snap.Kills.Format(v => v.ToString())} / {snap.Deaths.Format(v => v.ToString())} / {snap.Assists.Format(v => v.ToString())}");
        sb.AppendLine($"K/D · KDA     {snap.KdRatio.Format(v => v.ToString("0.00"), true)}   ·   {snap.KdaRatio.Format(v => v.ToString("0.00"), true)}   (差 {snap.KillDiff.Format(v => v >= 0 ? $"+{v}" : v.ToString())})");
        sb.AppendLine($"ACS · ADR     {snap.Acs.Format(v => v.ToString("0"), true)}   ·   {snap.Adr.Format(v => v.ToString("0.0"), true)}");
        sb.AppendLine($"KAST          {snap.KastPercent.Format(v => $"{v:0.0}%", true)}");
        sb.AppendLine($"通常HS率      {snap.HeadshotPercent.Format(v => $"{v:0.0}%", true)}   (頭部命中 ÷ 全命中)");
        sb.AppendLine($"HSキル率      {snap.HeadshotKillPercent.Format(v => $"{v:0.0}%", true)}   (HSキル ÷ 総キル)");
        sb.AppendLine($"与/被ダメージ {snap.DamageDealt.Format(v => v.ToString("N0"), true)} / {snap.DamageReceived.Format(v => v.ToString("N0"), true)}");
        sb.AppendLine($"FK / FD / MK  {snap.FirstKills.Format(v => v.ToString())} / {snap.FirstDeaths.Format(v => v.ToString())} / {snap.MultiKills.Format(v => v.ToString())}");
        sb.AppendLine($"攻守戦績      ATK {snap.AttackRecord.Format(v => $"{v.Won}W-{v.Lost}L")}   ·   DEF {snap.DefenseRecord.Format(v => $"{v.Won}W-{v.Lost}L")}");
        sb.AppendLine();
        sb.AppendLine("── 対戦相手別 交戦統計 ──");
        foreach (var opp in snap.Opponents)
            sb.AppendLine($"{opp.AgentName} | 倒した {opp.KillsAgainst} · やられた {opp.DeathsAgainst} ({(opp.Diff >= 0 ? $"+{opp.Diff}" : opp.Diff.ToString())})");
        liveStatsLabel.Text = sb.ToString().TrimEnd();
        liveStatsCanvas.AccessibleDescription = liveStatsLabel.Text;

        var selectedPlayerId = selectedSlot is not null && state.Players.TryGetValue(selectedSlot, out var selPlayer)
            ? LiveMatchState.Text(selPlayer, "player_id")
            : null;
        var duelModels = BuildDuelRowModels(snap, selectedPlayerId);
        var kdaStr = $"{snap.Kills.Format(v => v.ToString())} / {snap.Deaths.Format(v => v.ToString())} / {snap.Assists.Format(v => v.ToString())}";
        var diffSub = snap.KillDiff.HasValue ? $"キル差 {(snap.KillDiff.Value >= 0 ? $"+{snap.KillDiff.Value}" : snap.KillDiff.Value.ToString())}" : "キル / デス / アシスト";
        var metrics = new (string Label, string Value, string Sub, LiveDataStatus Status)[]
        {
            ("K / D / A", kdaStr, diffSub, snap.Kills.Status),
            ("K/D · KDA", $"{snap.KdRatio.Format(v => v.ToString("0.00"))} · {snap.KdaRatio.Format(v => v.ToString("0.00"))}", "キルデス比 · KDA比", snap.KdRatio.Status),
            ("ACS · ADR", $"{snap.Acs.Format(v => v.ToString("0"))} · {snap.Adr.Format(v => v.ToString("0.0"))}", "戦闘スコア · 平均ダメージ", snap.Acs.Status),
            ("KAST", snap.KastPercent.Format(v => $"{v:0.0}%"), "関与ラウンド率", snap.KastPercent.Status),
            ("通常HS率", snap.HeadshotPercent.Format(v => $"{v:0.0}%"), "頭部命中 ÷ 全命中", snap.HeadshotPercent.Status),
            ("HSキル率", snap.HeadshotKillPercent.Format(v => $"{v:0.0}%"), "HSキル ÷ 総キル", snap.HeadshotKillPercent.Status),
            ("与 / 被ダメージ", $"{snap.DamageDealt.Format(v => v.ToString("N0"))} / {snap.DamageReceived.Format(v => v.ToString("N0"))}", "累計ダメージ収支", snap.DamageDealt.Status),
            ("FK · FD · 攻守", $"{snap.FirstKills.Format(v => v.ToString())} / {snap.FirstDeaths.Format(v => v.ToString())}", $"ATK {snap.AttackRecord.Format(v => $"{v.Won}-{v.Lost}")} · DEF {snap.DefenseRecord.Format(v => $"{v.Won}-{v.Lost}")}", snap.FirstKills.Status),
        };
        var weaponRows = snap.Weapons.Take(6).Select(w => new LiveWeaponRowModel(
            w.Weapon, w.Kills, w.Deaths,
            w.HeadshotKillPercent.HasValue ? $"HSキル {w.HeadshotKillPercent.Value:0}%" : "")).ToArray();
        liveStatsCanvas.SetLiveStats(new LiveStatsViewModel(
            statusBadge, snap.OverallStatus, roundText, phaseText, sideText,
            snap.StartedMidMatch && snap.Stage != "final",
            metrics, duelModels, weaponRows));

        // 2. Kill Timeline & Round Breakdown
        var tb = new System.Text.StringBuilder(512);
        tb.AppendLine("── ラウンド別履歴 ──");
        if (snap.Rounds.Count == 0) tb.AppendLine("ラウンド履歴はまだありません。");
        else
        {
            foreach (var r in snap.Rounds.TakeLast(12))
                tb.AppendLine($"R{r.RoundNumber} | {r.Kills}K {r.Deaths}D");
        }
        tb.AppendLine();
        tb.AppendLine("── キルタイムライン ──");
        var selfKillsOrDeaths = snap.KillTimeline.Where(k => k.IsLocalKiller || k.IsLocalVictim).TakeLast(12).ToArray();
        if (selfKillsOrDeaths.Length == 0) tb.AppendLine("キルイベントはまだ記録されていません。");
        else
        {
            foreach (var k in selfKillsOrDeaths)
            {
                var dir = k.IsLocalKiller ? "倒した" : "やられた";
                var other = k.IsLocalKiller ? (k.VictimAgent.Length > 0 ? k.VictimAgent : k.VictimName) : (k.KillerAgent.Length > 0 ? k.KillerAgent : k.KillerName);
                tb.AppendLine($"R{k.Round} {dir} vs {other}");
            }
        }
        timelineLabel.Text = tb.ToString().TrimEnd();
        timelineCanvas.AccessibleDescription = timelineLabel.Text;

        var timelineEvents = selfKillsOrDeaths.Reverse().Select(k =>
        {
            var otherId = k.IsLocalKiller ? k.VictimId : k.KillerId;
            var otherAgentRaw = k.IsLocalKiller ? k.VictimAgent : k.KillerAgent;
            var otherNameRaw = k.IsLocalKiller ? k.VictimName : k.KillerName;
            var resolvedId = LiveAgentVisuals.ResolveAgentId("", otherId, otherAgentRaw, state, agents);
            var agentDisp = LiveAgentVisuals.ResolveAgentDisplayName(resolvedId, otherAgentRaw, agents);
            return new LiveKillEventRowModel(
                k.Round, k.IsLocalKiller, agentDisp, otherNameRaw, resolvedId,
                k.Weapon, k.IsHeadshot, k.IsFirstKill, k.Status);
        }).ToArray();

        var roundModels = snap.Rounds.TakeLast(14).Select(r =>
        {
            var flags = new List<string>(4);
            if (r.FirstKill) flags.Add("FK");
            if (r.FirstDeath) flags.Add("FD");
            if (r.MultiKillCount >= 2) flags.Add($"{r.MultiKillCount}K");
            if (r.SpikeInteraction) flags.Add("Spike");
            return new LiveRoundRowModel(r.RoundNumber, r.Side, r.Outcome, r.Kills, r.Deaths, r.DamageDealt, flags);
        }).ToArray();
        timelineCanvas.SetTimeline(new LiveTimelineViewModel(timelineEvents, roundModels));

        // 3. Engine Performance Monitor
        var perf = liveEngine.GetPerformanceSnapshot();
        var pb = new System.Text.StringBuilder(384);
        pb.AppendLine($"状態          {(perf.EngineRunning ? "稼働中" : "停止中")} (VALORANT: {(perf.ValorantRunning ? "起動中" : "未起動")})");
        pb.AppendLine($"CPU 使用率    {perf.ProcessCpuPercent:0.00}%");
        pb.AppendLine($"メモリ使用量  WorkingSet {perf.ProcessWorkingSetMb:0.0} MB / Managed {perf.ManagedHeapMb:0.0} MB");
        pb.AppendLine($"Engine追加分  +{perf.EngineDeltaMb:0.00} MB (目標 30 MB 以下)");
        pb.AppendLine($"画像認識      {(perf.CaptureActive ? $"稼働中 ({perf.RecognitionFps:0.0} FPS)" : "休止中 (0 FPS)")}");
        pb.AppendLine($"イベント統計  処理 {perf.EventsProcessed} 件 / 重複排除 {perf.EventsDeduplicated} 件 / 遅延 {perf.LastEventLatencyMs:0.0} ms");
        enginePerfLabel.Text = pb.ToString().TrimEnd();
        enginePerfCanvas.AccessibleDescription = enginePerfLabel.Text;

        string? diagSummary = null;
        string? diagSub = null;
        if (liveEngine.RecognitionDiagnostics is { } recognition)
        {
            diagSummary = recognition.State;
            diagSub = $"取得 {recognition.Captured} 回 · 変化 {recognition.Changed} 回 · 黒画面 {recognition.Black} 回" +
                (recognition.Error is { } err ? $" · エラー: {err}" : "");
        }
        enginePerfCanvas.SetEnginePerf(new LiveEnginePerfViewModel(
            perf.EngineRunning, perf.ValorantRunning, perf.ProcessCpuPercent,
            perf.ProcessWorkingSetMb, perf.ManagedHeapMb, perf.EngineDeltaMb,
            perf.CaptureActive, perf.RecognitionFps,
            perf.EventsProcessed, perf.EventsDeduplicated, perf.LastEventLatencyMs,
            diagSummary, diagSub, liveEngine.CalibrationDirectory));
    }

    private static string FinalDetails(System.Text.Json.Nodes.JsonObject p)
    {
        string T(string key) { var s = LiveMatchState.Text(p, key); return s.Length == 0 && key is "kills" or "deaths" or "assists" ? "—" : s; }
        var estimated = T("kda_estimated") == "true";
        var lines = new List<string> { $"K / D / A   {T("kills")} / {T("deaths")} / {T("assists")}{(estimated ? "（試合中の推定値）" : "")}" };
        if (int.TryParse(T("kills"), out var k) && int.TryParse(T("deaths"), out var d))
            lines.Add($"K/D   {(d == 0 ? k : k / (double)d):0.00}");
        if (T("acs").Length > 0) lines.Add($"ACS   {T("acs")}");
        if (T("adr").Length > 0) lines.Add($"ADR   {T("adr")}");
        if (T("hs_percent").Length > 0) lines.Add($"ヘッドショット率   {T("hs_percent")}%");
        if (T("damage").Length > 0) lines.Add($"与ダメージ   {T("damage")}");
        if (T("first_kills").Length > 0 || T("first_deaths").Length > 0)
            lines.Add($"ファーストキル / デス   {(T("first_kills").Length > 0 ? T("first_kills") : "—")} / {(T("first_deaths").Length > 0 ? T("first_deaths") : "—")}");
        return "\n\n" + string.Join("\n\n", lines);
    }

    internal static string ModeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "—") return "";
        if (value.Contains("Swiftplay", StringComparison.OrdinalIgnoreCase) || value.Equals("swiftplay", StringComparison.OrdinalIgnoreCase) || value.Equals("swift", StringComparison.OrdinalIgnoreCase)) return "スイフトプレイ";
        if (value.Contains("QuickBomb", StringComparison.OrdinalIgnoreCase) || value.Equals("spikerush", StringComparison.OrdinalIgnoreCase)) return "スパイクラッシュ";
        if (value.Contains("HURM", StringComparison.OrdinalIgnoreCase) || value.Contains("TeamDeathmatch", StringComparison.OrdinalIgnoreCase) || value.Equals("team_deathmatch", StringComparison.OrdinalIgnoreCase)) return "チームデスマッチ";
        if (value.Contains("Deathmatch", StringComparison.OrdinalIgnoreCase)) return "デスマッチ";
        if (value.Contains("GunGame", StringComparison.OrdinalIgnoreCase) || value.Contains("Escalation", StringComparison.OrdinalIgnoreCase) || value.Equals("ggteam", StringComparison.OrdinalIgnoreCase)) return "エスカレーション";
        if (value.Contains("OneForAll", StringComparison.OrdinalIgnoreCase) || value.Contains("Replication", StringComparison.OrdinalIgnoreCase) || value.Equals("onefa", StringComparison.OrdinalIgnoreCase)) return "レプリケーション";
        if (value.Contains("Snowball", StringComparison.OrdinalIgnoreCase)) return "スノーボールファイト";
        if (value.Contains("ShootingRange", StringComparison.OrdinalIgnoreCase)) return "射撃場";
        if (value.Equals("competitive", StringComparison.OrdinalIgnoreCase)) return "コンペティティブ";
        if (value.Equals("unrated", StringComparison.OrdinalIgnoreCase)) return "アンレート";
        if (value.Equals("premier", StringComparison.OrdinalIgnoreCase)) return "プレミア";
        // BombGameMode_C is shared across competitive, unrated, premier and custom standard matches;
        // do not guess which queue it is when only the asset path is available.
        if (value.Contains("BombGameMode", StringComparison.OrdinalIgnoreCase) || value.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) return "";
        return value;
    }


    // A small two-player match built the same way as a real one: roster from the Riot client, names, round score.
    internal void ShowPreview()
    {
        Agent[] sample = [new("preview-jett", "Jett", "Duelist"), new("preview-sage", "Sage", "Sentinel")];
        state.ReplaceRoster(new LiveRosterMatch("preview", "Ascent", "", [
            new LiveRosterPlayer("one", "Blue", "preview-jett", false, false, null),
            new LiveRosterPlayer("two", "Red", "preview-sage", false, false, null)]), "one", "Player One", sample);
        state.ApplyNames(new Dictionary<string, (string GameName, string TagLine)>(StringComparer.OrdinalIgnoreCase) { ["two"] = ("Player Two", "") });
        state.SetScore(4, 3);
        connected = true; connection.Text = "プレビュー";
        selectedSlot = state.Players.First(pair => LiveMatchState.Text(pair.Value, "player_id") == "one").Key;
        RenderState();
    }

    internal void ShowFullPreview(bool pregame)
    {
        var sampleAgents = agents.Where(a => Guid.TryParse(a.Id, out _)).Take(10).ToArray();
        if (sampleAgents.Length < 10) { ShowPreview(); return; }
        liveEngine.ResetSession();
        var ids = Enumerable.Range(0, 10).Select(i => $"preview-{i}").ToArray();
        if (pregame)
            state.ReplacePregame(new MatchSnapshot("preview", "character_select_active", ids.Take(5)
                .Select((id, i) => new Player(id, sampleAgents[i].Id, i == 4 ? "selected" : "locked")).ToArray(), "Ascent"), ids[0], "Player 1#JP", sampleAgents);
        else
            state.ReplaceRoster(new LiveRosterMatch("preview", "Ascent", "competitive", ids
                .Select((id, i) => new LiveRosterPlayer(id, i < 5 ? "Blue" : "Red", sampleAgents[i].Id, false, false, 100 + i)).ToArray()), ids[0], "Player 1#JP", sampleAgents);
        var names = ids.Select((id, i) => (id, name: ($"Player {i + 1}", "JP")))
            .ToDictionary(item => item.id, item => item.name, StringComparer.OrdinalIgnoreCase);
        state.ApplyNames(names);
        playerParties.Clear(); partyIndexes.Clear();
        foreach (var (id, party) in new[] { (ids[0], "own"), (ids[1], "own"), (ids[3], "ally2"), (ids[4], "ally2"), (ids[6], "enemy"), (ids[7], "enemy"), (ids[8], "enemy") })
            if (!pregame || Array.IndexOf(ids, id) < 5) playerParties[id] = party;
        foreach (var party in new[] { "own", "ally2", "enemy" }) partyIndexes[party] = partyIndexes.Count;
        state.ApplyParties(playerParties);
        state.ApplyRanks(ids.Select((id, i) => (id, rank: new LiveRecentRank(15 + i % 10, 40 + i, Math.Min(27, 18 + i % 10))))
            .ToDictionary(item => item.id, item => item.rank, StringComparer.OrdinalIgnoreCase));
        if (!pregame)
        {
            state.SetScore(7, 5);
            state.SetRoundProgress(13, "combat", "attack");
            state.SetLocalLiveKda(ids[0], 11, 7, 4, true);
            var rosterPlayers = ids.Select((id, i) => new LiveRosterPlayer(id, i < 5 ? "Blue" : "Red", sampleAgents[i].Id, false, false, 100 + i)).ToArray();
            liveEngine.SyncRosterFromClient("preview", "Ascent", "competitive", "game", ids[0], "Player 1#JP", rosterPlayers, null, sampleAgents, names);
            liveEngine.ApplyLiveScore("preview", 7, 5, LiveEventSource.ClientApi);
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-8);
            (int enemyIdx, bool kill, bool hs, int round, string weapon)[] sampleDuels =
            [
                (5, true, true, 1, "Ghost"), (5, true, false, 3, "Vandal"), (5, false, true, 4, "Vandal"), (5, true, true, 8, "Vandal"),
                (6, false, false, 2, "Spectre"), (6, false, true, 5, "Phantom"), (6, true, false, 9, "Vandal"), (6, false, false, 11, "Operator"),
                (7, true, true, 3, "Vandal"), (7, true, false, 6, "Vandal"), (7, true, true, 10, "Vandal"),
                (8, true, false, 7, "Phantom"), (8, false, false, 8, "Vandal"),
                (9, true, true, 12, "Vandal"), (9, false, true, 6, "Sheriff"), (9, false, false, 10, "Vandal"),
            ];
            for (var idx = 0; idx < sampleDuels.Length; idx++)
            {
                var ev = sampleDuels[idx];
                var enemyId = ids[ev.enemyIdx];
                var enemyAgent = sampleAgents[ev.enemyIdx].Name;
                var enemyName = $"Player {ev.enemyIdx + 1}#JP";
                liveEngine.ProcessEventImmediate(new LiveEngineEvent(
                    $"preview-kf-{idx}", "preview", t0.AddSeconds(idx * 15), ev.round,
                    LiveEventType.KillFeed, LiveEventSource.ScreenRecognition, 0.85, LiveDataStatus.Estimated,
                    new LiveEventPayload
                    {
                        KillerSubject = ev.kill ? ids[0] : enemyId,
                        KillerName = ev.kill ? "Player 1#JP" : enemyName,
                        KillerAgent = ev.kill ? sampleAgents[0].Name : enemyAgent,
                        VictimSubject = ev.kill ? enemyId : ids[0],
                        VictimName = ev.kill ? enemyName : "Player 1#JP",
                        VictimAgent = ev.kill ? enemyAgent : sampleAgents[0].Name,
                        Weapon = ev.weapon,
                        IsHeadshot = ev.hs
                    }));
            }
            engineSnapshot = liveEngine.Snapshot;
        }
        connected = true; connection.Text = "プレビュー";
        selectedSlot = state.Players.First(pair => LiveMatchState.Text(pair.Value, "player_id") == ids[0]).Key;
        RenderState();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
            pollTimer.Stop(); pollTimer.Dispose();
            renderTimer.Stop(); renderTimer.Dispose();
            liveEngine.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal enum LiveRosterSide { Ally, Enemy, Unknown }
internal enum LiveRosterLayout { Teams, Pregame, FreeForAll }

internal sealed record LiveRosterRow(string Slot, LiveRosterSide Side, string Name, string Agent, string AgentId, int? RankTier,
    string Rank, string Kda, string Status, bool IsLocal, bool Tentative, int? Party = null, int? PeakRankTier = null, string PeakRank = "—", string KdRatio = "");

// Allies fill the top half and opponents the bottom half; each half is sized for five rows so a full team fills it.
// During agent select the bottom half only says that opponents are not available yet: no placeholder players are drawn.
// Larger groups (deathmatch, custom games) shrink rows down to a readable minimum and then scroll instead of being cut.
internal sealed class LiveRosterView : ScrollableControl
{
    private sealed record Section(string Title, LiveRosterSide Side, IReadOnlyList<LiveRosterRow> Rows, string Placeholder)
    {
        public int Weight => Math.Max(5, Rows.Count);
    }

    private IReadOnlyList<LiveRosterRow> rows = [];
    private IReadOnlyList<LiveRosterRow> ordered = [];
    private List<Section> sections = [];
    private readonly List<Rectangle> sectionRects = [];
    private readonly Dictionary<string, Rectangle> rowRects = new(StringComparer.Ordinal);
    private LiveRosterLayout arrangement;
    private string? selectedSlot, hoverSlot;
    private int headerHeight, rowHeight;
    private bool layingOut;

    public event EventHandler? SelectionChanged;

    public LiveRosterView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
            ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        AutoScroll = true;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Font = NativePageStyle.Reading;
    }

    /// <summary>Rows in display order (top section first).</summary>
    public IReadOnlyList<LiveRosterRow> Rows => ordered;
    public string? SelectedSlot => selectedSlot;
    public LiveRosterLayout Arrangement => arrangement;
    public bool ShowsPendingOpponents => arrangement == LiveRosterLayout.Pregame;
    public int SectionCount => sectionRects.Count;
    public int RowHeight => rowHeight;
    public Rectangle SectionBounds(int index) => index >= 0 && index < sectionRects.Count ? ToView(sectionRects[index]) : Rectangle.Empty;
    public Rectangle RowBounds(string slot) => rowRects.TryGetValue(slot, out var r) ? ToView(r) : Rectangle.Empty;
    public int ContentHeight => sectionRects.Count == 0 ? 0 : sectionRects[^1].Bottom;

    // Replaces the rows without raising SelectionChanged. Repaints only when something visible changed, so the 200 ms
    // render tick does not make the list flicker or lose its scroll position.
    public void SetRows(IReadOnlyList<LiveRosterRow> updated, LiveRosterLayout layout, string? selected)
    {
        if (selected is not null && !updated.Any(r => r.Slot == selected)) selected = null;
        if (hoverSlot is not null && !updated.Any(r => r.Slot == hoverSlot)) hoverSlot = null;
        var changed = layout != arrangement || !rows.SequenceEqual(updated);
        var selectionChanged = !string.Equals(selected, selectedSlot, StringComparison.Ordinal);
        selectedSlot = selected;
        if (changed)
        {
            rows = updated.ToArray();
            arrangement = layout;
            sections = BuildSections();
            ordered = sections.SelectMany(s => s.Rows).ToArray();
            LayoutRows();
        }
        if (changed || selectionChanged)
        {
            Invalidate();
            if (selectionChanged && selectedSlot is not null) NotifySelection();
        }
    }

    // Same path as a click: updates the view and raises SelectionChanged.
    public void SelectSlot(string slot)
    {
        if (!ordered.Any(r => r.Slot == slot)) return;
        EnsureVisible(slot);
        if (string.Equals(slot, selectedSlot, StringComparison.Ordinal)) return;
        selectedSlot = slot;
        Invalidate();
        NotifySelection();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private List<Section> BuildSections()
    {
        IReadOnlyList<LiveRosterRow> Of(params LiveRosterSide[] sides) => rows.Where(r => sides.Contains(r.Side)).OrderByDescending(r => r.IsLocal).ToArray();
        var list = new List<Section>();
        switch (arrangement)
        {
            case LiveRosterLayout.Pregame:
                // Agent select only exposes allies; anything else that arrives still stays visible in the top half.
                list.Add(new("味方チーム", LiveRosterSide.Ally, Of(LiveRosterSide.Ally, LiveRosterSide.Unknown, LiveRosterSide.Enemy), "味方の情報を待っています。"));
                list.Add(new("相手チーム", LiveRosterSide.Enemy, [], "ピック中は相手チームの情報を取得できません。\n試合が始まると表示します。"));
                break;
            case LiveRosterLayout.FreeForAll:
                list.Add(new("プレイヤー（個人戦）", LiveRosterSide.Unknown, Of(LiveRosterSide.Ally, LiveRosterSide.Enemy, LiveRosterSide.Unknown), "プレイヤー情報がありません。"));
                break;
            default:
                var allies = Of(LiveRosterSide.Ally); var enemies = Of(LiveRosterSide.Enemy); var unknown = Of(LiveRosterSide.Unknown);
                if (allies.Count > 0 || enemies.Count > 0 || unknown.Count == 0)
                {
                    list.Add(new("味方チーム", LiveRosterSide.Ally, allies, "味方の情報がありません。"));
                    list.Add(new("相手チーム", LiveRosterSide.Enemy, enemies, "相手チームの情報がありません。"));
                }
                if (unknown.Count > 0) list.Add(new("チーム不明", LiveRosterSide.Unknown, unknown, ""));
                break;
        }
        return list;
    }

    private int Px(int value) => UiMetrics.Px(this, value);
    private int MinRowHeight => Px(40);
    private int MaxRowHeight => Px(120);
    private int SectionGap => Px(10);

    private void LayoutRows()
    {
        if (layingOut) return;
        layingOut = true;
        try
        {
            if (sections.Count == 0) { sectionRects.Clear(); rowRects.Clear(); AutoScrollMinSize = Size.Empty; return; }
            headerHeight = Math.Max(Px(30), NativePageStyle.TextHeight(this, NativePageStyle.SmallBold, 1, 10));
            var height = Math.Max(0, ClientSize.Height);
            var content = Arrange(Math.Max(0, ClientSize.Width), height);
            AutoScrollMinSize = content > height ? new Size(0, content) : Size.Empty;
            // Showing or hiding the vertical scroll bar changes only the width; lay the rows out again to match it.
            if (ClientSize.Width != (sectionRects.Count > 0 ? sectionRects[0].Width : 0)) Arrange(Math.Max(0, ClientSize.Width), height);
        }
        finally { layingOut = false; }
    }

    private int Arrange(int width, int height)
    {
        sectionRects.Clear(); rowRects.Clear();
        var totalWeight = sections.Sum(s => s.Weight);
        var body = height - headerHeight * sections.Count - SectionGap * (sections.Count - 1);
        // unit is the row pitch that makes each section exactly weight/total of the height (50/50 for two teams).
        var unit = Math.Max(MinRowHeight, body / Math.Max(1, totalWeight));
        rowHeight = Math.Min(unit, MaxRowHeight);
        var y = 0;
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var sectionHeight = headerHeight + section.Weight * unit;
            if (i == sections.Count - 1) sectionHeight = Math.Max(sectionHeight, height - y);
            sectionRects.Add(new Rectangle(0, y, width, sectionHeight));
            var rowY = y + headerHeight;
            foreach (var row in section.Rows) { rowRects[row.Slot] = new Rectangle(0, rowY, width, rowHeight); rowY += rowHeight; }
            y += sectionHeight + SectionGap;
        }
        return y - SectionGap;
    }

    private Rectangle ToView(Rectangle content) { content.Offset(0, AutoScrollPosition.Y); return content; }

    private string? HitTest(Point point)
    {
        var content = point with { Y = point.Y - AutoScrollPosition.Y };
        foreach (var pair in rowRects) if (pair.Value.Contains(content)) return pair.Key;
        return null;
    }

    private void EnsureVisible(string slot)
    {
        if (!rowRects.TryGetValue(slot, out var r) || AutoScrollMinSize.Height == 0) return;
        var top = -AutoScrollPosition.Y;
        if (r.Top < top) AutoScrollPosition = new Point(0, r.Top);
        else if (r.Bottom > top + ClientSize.Height) AutoScrollPosition = new Point(0, r.Bottom - ClientSize.Height);
        Invalidate();
    }

    private void NotifySelection()
    {
        if (!IsHandleCreated || selectedSlot is null) return;
        var index = ordered.ToList().FindIndex(r => r.Slot == selectedSlot);
        if (index < 0) return;
        AccessibilityNotifyClients(AccessibleEvents.Selection, index);
        if (Focused) AccessibilityNotifyClients(AccessibleEvents.Focus, index);
    }

    internal static string Describe(LiveRosterRow row)
    {
        var side = row.Side switch { LiveRosterSide.Ally => "味方", LiveRosterSide.Enemy => "相手", _ => "チーム不明" };
        var party = row.Party is int index ? $"、パーティ {PartyLabel(index)}" : "";
        var peak = row.PeakRank != "—" ? $"、ピークランク {row.PeakRank}" : "";
        return $"{side}、{row.Name}{(row.IsLocal ? "（自分）" : "")}{party}、{row.Agent}、ランク {row.Rank}{peak}、K/D/A {row.Kda}、{row.Status}";
    }

    // Parties are told apart by a letter as well as a color, so the grouping never depends on color alone.
    internal static string PartyLabel(int index) => index < 26 ? ((char)('A' + index)).ToString() : (index + 1).ToString();

    // Fixed order, kept clear of the ally blue and opponent red used for teams. Past the palette, colors repeat
    // but the letter still differs.
    internal static Color PartyColor(int index)
    {
        Color[] light = [Color.FromArgb(98, 80, 214), Color.FromArgb(150, 100, 0), Color.FromArgb(0, 120, 90), Color.FromArgb(180, 50, 110), Color.FromArgb(90, 100, 115)];
        Color[] dark = [Color.FromArgb(164, 150, 255), Color.FromArgb(240, 190, 60), Color.FromArgb(60, 210, 170), Color.FromArgb(240, 120, 180), Color.FromArgb(190, 200, 212)];
        var palette = Theme.IsLight ? light : dark;
        return palette[index % palette.Length];
    }

    private static Color SideColor(LiveRosterSide side) => side switch
    {
        LiveRosterSide.Ally => Theme.Friendly,
        LiveRosterSide.Enemy => Theme.Opposing,
        _ => Theme.Muted
    };

    private static Color StatusColor(string status) => status switch
    {
        "確定" or "自分" or "ULT 準備完了" => Theme.Green,
        "味方" => Theme.Friendly,
        "相手" => Theme.Opposing,
        "選択中" => Theme.Text,
        _ => Theme.Muted
    };

    private const TextFormatFlags LineFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private static int LineHeight(Font font) => TextRenderer.MeasureText("国Ag", font, Size.Empty, TextFormatFlags.NoPadding).Height;

    private (Rectangle Icon, Rectangle Name, Rectangle Rank, Rectangle Kda, Rectangle Status) Columns(Rectangle row)
    {
        var left = row.X + Px(18);
        var right = row.Right - Px(12);
        var icon = Math.Clamp(rowHeight - Px(12), Px(22), Px(72));
        var iconRect = new Rectangle(left, row.Y + (row.Height - icon) / 2, icon, icon);
        var x = iconRect.Right + Px(12);
        var rest = Math.Max(0, right - x);
        var gap = Px(8);
        int status = rest * 15 / 100, kda = rest * 18 / 100, rank = rest * 29 / 100, name = rest - status - kda - rank;
        Rectangle Column(int start, int w) => new(start, row.Y, Math.Max(0, w), row.Height);
        var nameRect = Column(x, name - gap); x += name;
        var rankRect = Column(x, rank - gap); x += rank;
        var kdaRect = Column(x, kda - gap); x += kda;
        return (iconRect, nameRect, rankRect, kdaRect, Column(x, right - x));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Surface);
        for (var i = 0; i < sections.Count && i < sectionRects.Count; i++)
        {
            var bounds = ToView(sectionRects[i]);
            if (!bounds.IntersectsWith(e.ClipRectangle)) continue;
            DrawSection(g, sections[i], bounds, e.ClipRectangle);
        }
        if (Focused && ShowFocusCues && (selectedSlot is null || !rowRects.ContainsKey(selectedSlot)))
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -Px(2), -Px(2)), Theme.Text, Theme.Surface);
    }

    private void DrawSection(Graphics g, Section section, Rectangle bounds, Rectangle clip)
    {
        var header = new Rectangle(bounds.X, bounds.Y, bounds.Width, headerHeight);
        var accent = SideColor(section.Side);
        using (var bar = new SolidBrush(accent))
            g.FillRectangle(bar, header.X + Px(4), header.Y + Px(8), Math.Max(2, Px(4)), Math.Max(1, header.Height - Px(16)));
        var titleRect = new Rectangle(header.X + Px(14), header.Y, Math.Max(0, header.Width - Px(14)), header.Height);
        var title = section.Title;
        TextRenderer.DrawText(g, title, NativePageStyle.SmallBold, titleRect, section.Side == LiveRosterSide.Unknown ? Theme.Text : accent, LineFlags);
        var titleWidth = TextRenderer.MeasureText(g, title, NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width;
        var countText = section.Rows.Count == 0 ? "" : $"{section.Rows.Count}人";
        var columns = Columns(header);
        var countRect = new Rectangle(titleRect.X + titleWidth + Px(8), header.Y, Math.Max(0, columns.Rank.X - titleRect.X - titleWidth - Px(8)), header.Height);
        if (countText.Length > 0) TextRenderer.DrawText(g, countText, NativePageStyle.Small, countRect, Theme.Muted, LineFlags);
        if (section.Rows.Count > 0)
        {
            TextRenderer.DrawText(g, "ランク / ピーク", NativePageStyle.Small, columns.Rank, Theme.Muted, LineFlags);
            TextRenderer.DrawText(g, "K / D / A", NativePageStyle.Small, columns.Kda, Theme.Muted, LineFlags);
            TextRenderer.DrawText(g, arrangement == LiveRosterLayout.Pregame ? "選択状況" : "状態", NativePageStyle.Small, columns.Status, Theme.Muted, LineFlags);
        }
        using (var line = new Pen(Theme.Border))
            g.DrawLine(line, header.X + Px(4), header.Bottom - 1, header.Right - Px(4), header.Bottom - 1);

        var body = Rectangle.FromLTRB(bounds.X, header.Bottom, bounds.Right, bounds.Bottom);
        if (section.Rows.Count == 0)
        {
            if (section.Placeholder.Length > 0)
                TextRenderer.DrawText(g, section.Placeholder, NativePageStyle.Reading, Rectangle.Inflate(body, -Px(16), -Px(8)), Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return;
        }
        foreach (var row in section.Rows)
        {
            if (!rowRects.TryGetValue(row.Slot, out var rect)) continue;
            var view = ToView(rect);
            if (view.IntersectsWith(clip)) DrawRow(g, row, view);
        }
    }

    private void DrawRow(Graphics g, LiveRosterRow row, Rectangle bounds)
    {
        var selected = string.Equals(row.Slot, selectedSlot, StringComparison.Ordinal);
        var hovered = !selected && string.Equals(row.Slot, hoverSlot, StringComparison.Ordinal);
        var card = Rectangle.Inflate(bounds, -Px(4), -Math.Max(1, Px(3)));
        var fill = selected ? Theme.Selected : hovered ? Theme.Elevated : Theme.Surface;
        var smoothing = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (fill != Theme.Surface)
        {
            using var path = ThemedButton.Rounded(card, Px(8));
            using var brush = new SolidBrush(fill);
            g.FillPath(brush, path);
        }
        else
        {
            using var divider = new Pen(Theme.Elevated);
            g.DrawLine(divider, card.X + Px(14), bounds.Bottom - 1, card.Right, bounds.Bottom - 1);
        }
        using (var bar = new SolidBrush(SideColor(row.Side)))
            g.FillRectangle(bar, card.X, card.Y + Px(6), Math.Max(2, Px(4)), Math.Max(1, card.Height - Px(12)));

        var columns = Columns(bounds);
        DrawAgentIcon(g, row, columns.Icon);
        g.SmoothingMode = smoothing;

        // Name with the agent underneath when the row has room for two lines; the icon still identifies the agent otherwise.
        var large = rowHeight >= Px(64);
        var nameFont = large ? NativePageStyle.Subheading : NativePageStyle.ReadingBold;
        var subFont = large ? NativePageStyle.Body : NativePageStyle.Small;
        var nameHeight = LineHeight(nameFont);
        var subHeight = LineHeight(subFont);
        var subText = row.Agent + (row.IsLocal ? " · 自分" : "");
        // Party tag: a filled pill in the party's color with its letter, placed before the name.
        if (row.Party is int party && columns.Name.Width > Px(60))
        {
            var label = "PT " + PartyLabel(party);
            var tagFont = NativePageStyle.SmallBold;
            var tagHeight = Math.Min(LineHeight(tagFont) + Px(4), bounds.Height - Px(8));
            var tagWidth = TextRenderer.MeasureText(g, label, tagFont, Size.Empty, TextFormatFlags.NoPadding).Width + Px(12);
            var tag = new Rectangle(columns.Name.X, bounds.Y + (bounds.Height - tagHeight) / 2, tagWidth, tagHeight);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = ThemedButton.Rounded(tag, Math.Max(2, tagHeight / 2)))
            using (var brush = new SolidBrush(PartyColor(party)))
                g.FillPath(brush, path);
            g.SmoothingMode = smoothing;
            TextRenderer.DrawText(g, label, tagFont, tag, Theme.Background,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            columns = columns with { Name = Rectangle.FromLTRB(tag.Right + Px(8), columns.Name.Y, columns.Name.Right, columns.Name.Bottom) };
        }
        if (nameHeight + subHeight + Px(2) <= bounds.Height - Px(8))
        {
            var top = bounds.Y + (bounds.Height - nameHeight - subHeight - Px(2)) / 2;
            TextRenderer.DrawText(g, row.Name, nameFont, new Rectangle(columns.Name.X, top, columns.Name.Width, nameHeight), Theme.Text, LineFlags);
            TextRenderer.DrawText(g, subText, subFont, new Rectangle(columns.Name.X, top + nameHeight + Px(2), columns.Name.Width, subHeight), Theme.Muted, LineFlags);
        }
        else TextRenderer.DrawText(g, row.Name + (row.IsLocal ? "（自分）" : ""), nameFont, columns.Name, Theme.Text, LineFlags);

        var rankText = columns.Rank;
        if (row.RankTier is { } tier && RankImages.Get(tier) is { } rankImage && rankText.Width > Px(24))
        {
            var size = Math.Clamp(bounds.Height - Px(16), Px(18), Px(44));
            var iconRect = new Rectangle(rankText.X, bounds.Y + (bounds.Height - size) / 2, size, size);
            DrawContained(g, rankImage, iconRect, 1f);
            rankText = Rectangle.FromLTRB(iconRect.Right + Px(8), rankText.Y, rankText.Right, rankText.Bottom);
        }
        var valueFont = large ? NativePageStyle.Reading : NativePageStyle.Body;
        var valueHeight = LineHeight(valueFont);
        var hasPeak = row.PeakRank.Length > 0 && row.PeakRank != "—";
        if (hasPeak && valueHeight + subHeight + Px(2) <= bounds.Height - Px(8))
        {
            var top = bounds.Y + (bounds.Height - valueHeight - subHeight - Px(2)) / 2;
            TextRenderer.DrawText(g, row.Rank, valueFont, new Rectangle(rankText.X, top, rankText.Width, valueHeight), row.Rank == "—" ? Theme.Muted : Theme.Text, LineFlags);
            var peakRect = new Rectangle(rankText.X, top + valueHeight + Px(2), rankText.Width, subHeight);
            if (row.PeakRankTier is { } peakTier && RankImages.Get(peakTier) is { } peakImage && peakRect.Width > subHeight + Px(16))
            {
                var peakIconSize = Math.Max(Px(12), subHeight - Px(2));
                var peakIconRect = new Rectangle(peakRect.X, peakRect.Y + (peakRect.Height - peakIconSize) / 2, peakIconSize, peakIconSize);
                DrawContained(g, peakImage, peakIconRect, 0.9f);
                peakRect = Rectangle.FromLTRB(peakIconRect.Right + Px(4), peakRect.Y, peakRect.Right, peakRect.Bottom);
            }
            TextRenderer.DrawText(g, $"最高 {row.PeakRank}", subFont, peakRect, Theme.Muted, LineFlags);
        }
        else
        {
            var rankDisplay = hasPeak ? $"{row.Rank} (最高 {row.PeakRank})" : row.Rank;
            TextRenderer.DrawText(g, rankDisplay, valueFont, rankText, row.Rank == "—" && !hasPeak ? Theme.Muted : Theme.Text, LineFlags);
        }
        var kdaFont = SharedFonts.Get("Segoe UI", large ? 12f : 10.5f, FontStyle.Bold);
        if (row.KdRatio.Length > 0 && LineHeight(kdaFont) + subHeight + Px(2) <= bounds.Height - Px(8))
        {
            var top = bounds.Y + (bounds.Height - LineHeight(kdaFont) - subHeight - Px(2)) / 2;
            TextRenderer.DrawText(g, row.Kda, kdaFont, new Rectangle(columns.Kda.X, top, columns.Kda.Width, LineHeight(kdaFont)), Theme.Text, LineFlags);
            TextRenderer.DrawText(g, row.KdRatio, subFont, new Rectangle(columns.Kda.X, top + LineHeight(kdaFont) + Px(2), columns.Kda.Width, subHeight), Theme.Muted, LineFlags);
        }
        else
            TextRenderer.DrawText(g, row.Kda, kdaFont, columns.Kda, row.Kda == "—" ? Theme.Muted : Theme.Text, LineFlags);
        TextRenderer.DrawText(g, row.Status, large ? NativePageStyle.ReadingBold : NativePageStyle.BodyBold, columns.Status, StatusColor(row.Status), LineFlags);

        if (selected && Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(card, -Px(2), -Px(2)), Theme.Text, fill);
    }

    private void DrawAgentIcon(Graphics g, LiveRosterRow row, Rectangle rect)
    {
        using var frame = ThemedButton.Rounded(rect, Px(6));
        using (var back = new SolidBrush(Theme.Elevated)) g.FillPath(back, frame);
        var image = LiveAgentVisuals.GetIcon(row.AgentId, row.Agent);
        if (image is not null)
        {
            var saved = g.Save();
            g.SetClip(frame, CombineMode.Intersect);
            DrawContained(g, image, rect, row.Tentative ? .45f : 1f);
            g.Restore(saved);
        }
        else
        {
            var initial = row.Agent is { Length: > 0 } a && a != "—" && a != "未選択" && a != "不明" ? a[..1] : "?";
            TextRenderer.DrawText(g, initial, NativePageStyle.Subheading, rect, Theme.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    private static void DrawContained(Graphics g, Image image, Rectangle rect, float opacity)
    {
        if (image.Width <= 0 || image.Height <= 0 || rect.Width <= 0 || rect.Height <= 0) return;
        var scale = Math.Min(rect.Width / (float)image.Width, rect.Height / (float)image.Height);
        var w = Math.Max(1, (int)Math.Round(image.Width * scale));
        var h = Math.Max(1, (int)Math.Round(image.Height * scale));
        var target = new Rectangle(rect.X + (rect.Width - w) / 2, rect.Y + (rect.Height - h) / 2, w, h);
        var interpolation = g.InterpolationMode; var pixel = g.PixelOffsetMode;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (opacity >= 1f) g.DrawImage(image, target);
        else
        {
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
            g.DrawImage(image, target, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
        }
        g.InterpolationMode = interpolation; g.PixelOffsetMode = pixel;
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        LayoutRows();
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        LayoutRows();
        Invalidate();
    }

    protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }
    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); Invalidate(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var slot = HitTest(e.Location);
        if (string.Equals(slot, hoverSlot, StringComparison.Ordinal)) return;
        hoverSlot = slot;
        Cursor = slot is null ? Cursors.Default : Cursors.Hand;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverSlot is null) return;
        hoverSlot = null; Cursor = Cursors.Default; Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (CanFocus && !Focused) Focus();
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && HitTest(e.Location) is { } slot) SelectSlot(slot);
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (ordered.Count == 0 || e.Modifiers != Keys.None) return;
        var index = ordered.ToList().FindIndex(r => r.Slot == selectedSlot);
        var next = e.KeyCode switch
        {
            Keys.Up => index < 0 ? 0 : Math.Max(0, index - 1),
            Keys.Down => index < 0 ? 0 : Math.Min(ordered.Count - 1, index + 1),
            Keys.Home => 0,
            Keys.End => ordered.Count - 1,
            _ => -1
        };
        if (next < 0) return;
        SelectSlot(ordered[next].Slot);
        e.Handled = true;
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); DarkForm.ApplyDarkScrollBars(this); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); NotifySelection(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override AccessibleObject CreateAccessibilityInstance() => new RosterAccessible(this);

    private sealed class RosterAccessible : ControlAccessibleObject
    {
        private readonly LiveRosterView owner;
        public RosterAccessible(LiveRosterView view) : base(view) => owner = view;
        public override AccessibleRole Role => AccessibleRole.List;
        public override int GetChildCount() => owner.ordered.Count;
        public override AccessibleObject? GetChild(int index) =>
            index >= 0 && index < owner.ordered.Count ? new RowAccessible(owner, owner.ordered[index]) : null;
        public override AccessibleObject? GetSelected() =>
            owner.ordered.FirstOrDefault(r => r.Slot == owner.selectedSlot) is { } row ? new RowAccessible(owner, row) : null;
        public override AccessibleObject? GetFocused() => owner.Focused ? GetSelected() ?? this : null;
    }

    private sealed class RowAccessible(LiveRosterView owner, LiveRosterRow row) : AccessibleObject
    {
        public override string? Name => Describe(row);
        public override AccessibleRole Role => AccessibleRole.ListItem;
        public override AccessibleObject? Parent => owner.AccessibilityObject;
        public override Rectangle Bounds => owner.IsHandleCreated ? owner.RectangleToScreen(owner.RowBounds(row.Slot)) : Rectangle.Empty;
        public override string? DefaultAction => "選択";
        public override AccessibleStates State
        {
            get
            {
                var state = AccessibleStates.Selectable | AccessibleStates.Focusable;
                if (string.Equals(row.Slot, owner.selectedSlot, StringComparison.Ordinal))
                    state |= AccessibleStates.Selected | (owner.Focused ? AccessibleStates.Focused : 0);
                return state;
            }
        }
        public override void DoDefaultAction() => owner.SelectSlot(row.Slot);
        public override void Select(AccessibleSelection flags)
        {
            if ((flags & (AccessibleSelection.TakeSelection | AccessibleSelection.AddSelection | AccessibleSelection.TakeFocus)) != 0)
            {
                if ((flags & AccessibleSelection.TakeFocus) != 0) owner.Focus();
                owner.SelectSlot(row.Slot);
            }
        }
    }
}


internal enum LiveInspectorMode
{
    PlayerDetail = 0,
    LiveStats = 1,
    Timeline = 2,
    EnginePerf = 3
}

internal sealed record LiveDuelRowModel(
    string PlayerId,
    string PlayerName,
    string AgentName,
    string AgentId,
    int KillsAgainst,
    int DeathsAgainst,
    int? DamageDealt,
    int? DamageReceived,
    string TopWeapon,
    LiveDataStatus Status,
    bool IsSelectedOpponent)
{
    public int Diff => KillsAgainst - DeathsAgainst;
}

internal sealed record LivePlayerDetailModel(
    bool HasSelection,
    string PlayerId,
    string Name,
    string AgentName,
    string AgentId,
    LiveRosterSide Side,
    bool IsLocal,
    bool IsPregame,
    string SelectionState,
    string AccountLevel,
    int? PartyIndex,
    int PartyCount,
    string RankName,
    string RankRr,
    int? RankTier,
    string PeakRankName,
    int? PeakRankTier,
    IReadOnlyList<(string Label, string Value, bool Highlight)> Stats,
    string StatsHint,
    string SelfAgentName,
    string SelfAgentId,
    LiveDuelRowModel? SelectedEnemyDuel,
    IReadOnlyList<LiveDuelRowModel> Duels,
    string DuelSource)
{
    public static LivePlayerDetailModel Empty(IReadOnlyList<LiveDuelRowModel> duels, string duelSource, string selfAgentName, string selfAgentId) =>
        new(false, "", "", "", "", LiveRosterSide.Unknown, false, false, "", "", null, 0,
            "データなし", "", null, "データなし", null, [], "", selfAgentName, selfAgentId, null, duels, duelSource);
}

internal sealed record LiveWeaponRowModel(string Weapon, int Kills, int Deaths, string SubText);

internal sealed record LiveStatsViewModel(
    string StatusBadge,
    LiveDataStatus OverallStatus,
    string RoundText,
    string PhaseText,
    string SideText,
    bool StartedMidMatch,
    IReadOnlyList<(string Label, string Value, string Sub, LiveDataStatus Status)> Metrics,
    IReadOnlyList<LiveDuelRowModel> Duels,
    IReadOnlyList<LiveWeaponRowModel> Weapons);

internal sealed record LiveKillEventRowModel(
    int Round,
    bool IsKill,
    string OpponentAgent,
    string OpponentName,
    string OpponentAgentId,
    string Weapon,
    bool IsHeadshot,
    bool IsFirstKill,
    LiveDataStatus Status);

internal sealed record LiveRoundRowModel(
    int RoundNumber,
    LiveTeamSide Side,
    MatchOutcome Outcome,
    int Kills,
    int Deaths,
    int? DamageDealt,
    IReadOnlyList<string> Flags);

internal sealed record LiveTimelineViewModel(
    IReadOnlyList<LiveKillEventRowModel> Events,
    IReadOnlyList<LiveRoundRowModel> Rounds);

internal sealed record LiveEnginePerfViewModel(
    bool EngineRunning,
    bool ValorantRunning,
    double CpuPercent,
    double WorkingSetMb,
    double ManagedHeapMb,
    double EngineDeltaMb,
    bool CaptureActive,
    double RecognitionFps,
    long EventsProcessed,
    long EventsDeduplicated,
    double LastLatencyMs,
    string? RecognitionState,
    string? RecognitionDetail,
    string? CalibrationDirectory);

internal static class LiveAgentVisuals
{
    private static readonly Lazy<IReadOnlyList<Agent>> EmbeddedAgents = new(LoadEmbeddedAgents);
    private static readonly Dictionary<string, string> EnglishAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Jett"] = "ジェット", ["Sage"] = "セージ", ["Reyna"] = "レイナ", ["Omen"] = "オーメン",
        ["Cypher"] = "サイファー", ["Sova"] = "ソーヴァ", ["Gekko"] = "ゲッコー", ["Fade"] = "フェイド",
        ["Breach"] = "ブリーチ", ["Deadlock"] = "デッドロック", ["Tejo"] = "テホ", ["Raze"] = "レイズ",
        ["Chamber"] = "チェンバー", ["KAY/O"] = "KAY/O", ["KAYO"] = "KAY/O", ["Skye"] = "スカイ",
        ["Miks"] = "ミクス", ["Killjoy"] = "キルジョイ", ["Harbor"] = "ハーバー", ["Vyse"] = "ヴァイス",
        ["Viper"] = "ヴァイパー", ["Hush"] = "ハッシュ", ["Phoenix"] = "フェニックス", ["Veto"] = "ヴィトー",
        ["Astra"] = "アストラ", ["Brimstone"] = "ブリムストーン", ["Iso"] = "アイソ", ["Clove"] = "クローヴ",
        ["Neon"] = "ネオン", ["Yoru"] = "ヨル", ["Waylay"] = "ウェイレイ",
    };

    private static IReadOnlyList<Agent> LoadEmbeddedAgents()
    {
        try
        {
            using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("ValoAutoPick.agents.json");
            if (stream is null) return [];
            return JsonSerializer.Deserialize<List<Agent>>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch { return []; }
    }

    public static string ResolveAgentId(string? agentId, string? playerId, string? agentName, LiveMatchState? state, IReadOnlyList<Agent>? runtimeAgents)
    {
        if (!string.IsNullOrWhiteSpace(agentId) && Guid.TryParse(agentId, out _)) return agentId;

        if (!string.IsNullOrWhiteSpace(playerId) && state is not null)
        {
            var playerObj = state.Players.Values.FirstOrDefault(p =>
                LiveMatchState.Text(p, "player_id").Equals(playerId, StringComparison.OrdinalIgnoreCase));
            if (playerObj is not null)
            {
                var pAgentId = LiveMatchState.Text(playerObj, "agent_id");
                if (Guid.TryParse(pAgentId, out _)) return pAgentId;
                if (string.IsNullOrWhiteSpace(agentName)) agentName = LiveMatchState.Text(playerObj, "character");
            }
        }

        return FindByName(agentName, runtimeAgents);
    }

    public static string ResolveAgentDisplayName(string resolvedAgentId, string? rawAgentName, IReadOnlyList<Agent>? runtimeAgents)
    {
        if (Guid.TryParse(resolvedAgentId, out _))
        {
            if (runtimeAgents?.FirstOrDefault(a => a.Id.Equals(resolvedAgentId, StringComparison.OrdinalIgnoreCase)) is { } ra) return ra.Name;
            if (EmbeddedAgents.Value.FirstOrDefault(a => a.Id.Equals(resolvedAgentId, StringComparison.OrdinalIgnoreCase)) is { } ea) return ea.Name;
        }
        if (!string.IsNullOrWhiteSpace(rawAgentName) && !Guid.TryParse(rawAgentName, out _))
            return EnglishAliases.TryGetValue(rawAgentName.Trim(), out var jp) ? jp : rawAgentName;
        return "不明";
    }

    public static Image? GetIcon(string? agentId, string? agentName = null)
    {
        if (!string.IsNullOrWhiteSpace(agentId) && AgentImages.Get(agentId, "icon") is { } direct)
            return direct;
        var fallbackId = FindByName(agentName, null);
        return fallbackId.Length > 0 ? AgentImages.Get(fallbackId, "icon") : null;
    }

    private static string FindByName(string? name, IReadOnlyList<Agent>? runtimeAgents)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var trimmed = name.Trim();
        var canonical = EnglishAliases.TryGetValue(trimmed, out var jp) ? jp : trimmed;
        if (runtimeAgents is not null)
        {
            var found = runtimeAgents.FirstOrDefault(a =>
                a.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
                a.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (found is not null && Guid.TryParse(found.Id, out _)) return found.Id;
        }
        var embedded = EmbeddedAgents.Value.FirstOrDefault(a =>
            a.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
            a.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        return embedded?.Id ?? "";
    }
}

internal sealed class LiveInspectorSurface : Control
{
    private readonly LiveInspectorMode mode;
    private LivePlayerDetailModel playerModel = LivePlayerDetailModel.Empty([], "試合中の推定", "自分", "");
    private LiveStatsViewModel? statsModel;
    private LiveTimelineViewModel? timelineModel;
    private LiveEnginePerfViewModel? perfModel;
    private readonly List<(Rectangle Bounds, string PlayerId)> duelHitRects = [];
    private string? hoveredPlayerId;
    private int scrollOffset;
    private bool layingOut;

    public event Action<string>? OpponentClicked;

    public IReadOnlyList<LiveDuelRowModel> CurrentDuels => mode switch
    {
        LiveInspectorMode.PlayerDetail => playerModel.Duels,
        LiveInspectorMode.LiveStats => statsModel?.Duels ?? [],
        _ => []
    };

    public int ContentHeight { get; private set; }
    public int ScrollOffset => scrollOffset;
    public int MaxScrollOffset => Math.Max(0, ContentHeight - ClientSize.Height);

    public LiveInspectorSurface(LiveInspectorMode mode)
    {
        this.mode = mode;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Font = NativePageStyle.Body;
    }

    public void ResetScroll() => SetScrollOffset(0);

    public void SetScrollOffset(int offset)
    {
        var clamped = Math.Clamp(offset, 0, MaxScrollOffset);
        if (scrollOffset == clamped) return;
        scrollOffset = clamped;
        Invalidate();
    }

    public void SetPlayerDetail(LivePlayerDetailModel updated)
    {
        playerModel = updated;
        RefreshLayoutAndPaint();
    }

    public void SetLiveStats(LiveStatsViewModel updated)
    {
        statsModel = updated;
        RefreshLayoutAndPaint();
    }

    public void SetTimeline(LiveTimelineViewModel updated)
    {
        timelineModel = updated;
        RefreshLayoutAndPaint();
    }

    public void SetEnginePerf(LiveEnginePerfViewModel updated)
    {
        perfModel = updated;
        RefreshLayoutAndPaint();
    }

    private void RefreshLayoutAndPaint()
    {
        LayoutContent();
        Invalidate();
    }

    private int Px(int value) => UiMetrics.Px(this, value);

    private static int LineHeight(Font font) =>
        TextRenderer.MeasureText("国Ag", font, Size.Empty, TextFormatFlags.NoPadding).Height;

    private const TextFormatFlags LeftFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private const TextFormatFlags RightFlags = TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private const TextFormatFlags CenterFlags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

    private void LayoutContent()
    {
        if (layingOut) return;
        layingOut = true;
        try
        {
            var w = Math.Max(120, ClientSize.Width);
            ContentHeight = RenderOrMeasure(null, w, 0);
            scrollOffset = Math.Clamp(scrollOffset, 0, MaxScrollOffset);
        }
        finally { layingOut = false; }
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        LayoutContent();
        Invalidate();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        LayoutContent();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (MaxScrollOffset <= 0 || e.Delta == 0) return;
        var step = Math.Max(Px(24), e.Delta * Px(40) / 120);
        SetScrollOffset(scrollOffset - (e.Delta > 0 ? Math.Abs(step) : -Math.Abs(step)));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var contentPt = new Point(e.X, e.Y + scrollOffset);
        string? hit = null;
        foreach (var item in duelHitRects)
        {
            if (item.PlayerId.Length > 0 && item.Bounds.Contains(contentPt))
            {
                hit = item.PlayerId;
                break;
            }
        }
        if (string.Equals(hit, hoveredPlayerId, StringComparison.OrdinalIgnoreCase)) return;
        hoveredPlayerId = hit;
        Cursor = hit is not null ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoveredPlayerId is null) return;
        hoveredPlayerId = null;
        Cursor = Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        var contentPt = new Point(e.X, e.Y + scrollOffset);
        foreach (var item in duelHitRects)
        {
            if (item.PlayerId.Length > 0 && item.Bounds.Contains(contentPt))
            {
                OpponentClicked?.Invoke(item.PlayerId);
                break;
            }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Surface);
        // Never use Graphics.TranslateTransform here: GDI+ paths obey TranslateTransform while Win32 TextRenderer
        // ignores it, which would cause text and card frames to drift apart on scroll. Offset Y directly instead.
        RenderOrMeasure(g, Math.Max(120, ClientSize.Width), -scrollOffset);
    }

    private int RenderOrMeasure(Graphics? g, int totalWidth, int yOffset)
    {
        if (g is null) duelHitRects.Clear();
        var padX = Px(4);
        var width = Math.Max(80, totalWidth - padX * 2);
        var y = Px(4) + yOffset;

        y = mode switch
        {
            LiveInspectorMode.PlayerDetail => RenderPlayerDetail(g, padX, y, width, yOffset),
            LiveInspectorMode.LiveStats => RenderLiveStats(g, padX, y, width, yOffset),
            LiveInspectorMode.Timeline => RenderTimeline(g, padX, y, width),
            LiveInspectorMode.EnginePerf => RenderEnginePerf(g, padX, y, width),
            _ => y
        };
        return (y - yOffset) + Px(8);
    }

    private int AdaptiveDuelRowHeight(int currentContentY, int count)
    {
        if (count <= 0 || ClientSize.Height <= 0) return Px(52);
        var gap = Px(5);
        var remaining = ClientSize.Height - currentContentY - Px(8) - gap * (count - 1);
        return Math.Clamp(remaining / count, Px(44), Px(54));
    }

    private int RenderPlayerDetail(Graphics? g, int x, int y, int w, int yOffset)
    {
        var m = playerModel;
        if (!m.HasSelection)
        {
            var emptyH = Px(74);
            if (g is not null)
            {
                var card = new Rectangle(x, y, w, emptyH);
                DrawCardBox(g, card, Theme.Elevated, Theme.Border);
                TextRenderer.DrawText(g, "プレイヤーを選択すると\nランク・ピークランク・対戦内訳を表示します",
                    NativePageStyle.Body, Rectangle.Inflate(card, -Px(12), -Px(10)), Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            }
            y += emptyH + Px(10);
        }
        else
        {
            // 1. Player Identity Hero Card
            var heroH = Px(64);
            var heroRect = new Rectangle(x, y, w, heroH);
            if (g is not null)
            {
                var sideAccent = m.Side switch
                {
                    LiveRosterSide.Ally => Theme.Friendly,
                    LiveRosterSide.Enemy => Theme.Opposing,
                    _ => Theme.Muted
                };
                DrawCardBox(g, heroRect, Theme.Elevated, Theme.Border, sideAccent);
                var avatarSize = Px(44);
                var avatarRect = new Rectangle(heroRect.X + Px(12), heroRect.Y + (heroH - avatarSize) / 2, avatarSize, avatarSize);
                DrawAgentPortrait(g, m.AgentId, m.AgentName, avatarRect, Px(8), m.IsPregame && m.SelectionState != "確定" ? 0.55f : 1f);

                var textLeft = avatarRect.Right + Px(12);
                var textRight = heroRect.Right - Px(10);
                var nameLineH = LineHeight(NativePageStyle.ReadingBold);
                var subLineH = LineHeight(NativePageStyle.Small);
                var textTop = heroRect.Y + (heroH - nameLineH - subLineH - Px(2)) / 2;

                var badgeRight = textRight;
                if (m.IsLocal)
                {
                    badgeRight = DrawRightPill(g, "自分", badgeRight, textTop, nameLineH,
                        Color.FromArgb(Theme.IsLight ? 32 : 46, Theme.Green), Theme.Green);
                }
                if (m.PartyIndex is int pIdx)
                {
                    var pColor = LiveRosterView.PartyColor(pIdx);
                    var pText = m.PartyCount > 1 ? $"PT {LiveRosterView.PartyLabel(pIdx)} · {m.PartyCount}人" : $"PT {LiveRosterView.PartyLabel(pIdx)}";
                    badgeRight = DrawRightPill(g, pText, badgeRight - Px(4), textTop, nameLineH,
                        Color.FromArgb(Theme.IsLight ? 30 : 48, pColor), pColor);
                }

                var nameRect = new Rectangle(textLeft, textTop, Math.Max(0, badgeRight - textLeft - Px(6)), nameLineH);
                TextRenderer.DrawText(g, m.Name, NativePageStyle.ReadingBold, nameRect, Theme.Text, LeftFlags);

                var sideLabel = m.IsPregame
                    ? $"選択状況: {m.SelectionState}"
                    : m.Side switch { LiveRosterSide.Ally => "味方チーム", LiveRosterSide.Enemy => "相手チーム", _ => "チーム不明" };
                var lvlPart = m.AccountLevel.Length > 0 ? $"  ·  Lv.{m.AccountLevel}" : "";
                var subRect = new Rectangle(textLeft, textTop + nameLineH + Px(2), Math.Max(0, textRight - textLeft), subLineH);
                TextRenderer.DrawText(g, $"{m.AgentName}  ·  {sideLabel}{lvlPart}", NativePageStyle.Small, subRect, Theme.Muted, LeftFlags);
            }
            y += heroH + Px(7);

            // 2. Balanced Side-by-Side Rank & Peak Rank Cards
            var gap = Px(7);
            var halfW = (w - gap) / 2;
            var rankCardH = Px(58);
            if (g is not null)
            {
                DrawRankTile(g, new Rectangle(x, y, halfW, rankCardH), "現在のランク", m.RankName, m.RankRr, m.RankTier);
                DrawRankTile(g, new Rectangle(x + halfW + gap, y, w - halfW - gap, rankCardH), "ピークランク", m.PeakRankName, "キャリア最高", m.PeakRankTier);
            }
            y += rankCardH + Px(8);

            // 3. Selected Enemy 1v1 Head-to-Head Card (when an enemy is selected in a match)
            if (!m.IsPregame && !m.IsLocal && m.Side == LiveRosterSide.Enemy && m.SelectedEnemyDuel is { } oneOnOne)
            {
                y = DrawSectionHeader(g, x, y, w, "あなたとの対戦", m.DuelSource, Theme.Opposing);
                y = DrawOneOnOneCard(g, x, y, w, m.SelfAgentId, m.SelfAgentName, oneOnOne);
                y += Px(5);
            }

            // 4. Player Match Stats Grid (or calm hint strip when no 1v1 card is already shown)
            if (m.Stats.Count > 0)
            {
                y = DrawSectionHeader(g, x, y, w, "プレイヤー成績", m.Stats[0].Label.Contains("推定") ? "推定" : "確定", Theme.Friendly);
                y = DrawCompactStatsGrid(g, x, y, w, m.Stats);
                y += Px(5);
            }
            else if (m.SelectedEnemyDuel is null)
            {
                var hintH = Px(32);
                if (g is not null)
                {
                    var hintRect = new Rectangle(x, y, w, hintH);
                    DrawCardBox(g, hintRect, Theme.Elevated, Color.FromArgb(90, Theme.Border));
                    TextRenderer.DrawText(g, m.StatsHint, NativePageStyle.Small,
                        Rectangle.Inflate(hintRect, -Px(10), 0), Theme.Muted, LeftFlags);
                }
                y += hintH + Px(8);
            }
        }

        // 5. All Opponents Duel Breakdown with Character Icons
        if (!m.IsPregame && m.Duels.Count > 0)
        {
            var title = m.SelectedEnemyDuel is not null ? "対戦相手一覧（クリックで切替）" : "対戦相手別の交戦内訳";
            y = DrawSectionHeader(g, x, y, w, title, m.DuelSource, Theme.Opposing);
            var rowH = AdaptiveDuelRowHeight(y - yOffset, m.Duels.Count);
            y = DrawDuelList(g, x, y, w, m.Duels, rowH, recordHits: true, yOffset: yOffset);
        }

        return y;
    }

    private int RenderLiveStats(Graphics? g, int x, int y, int w, int yOffset)
    {
        if (statsModel is not { } s) return y;

        // 1. Round & Data Status Strip
        var stripH = Px(s.StartedMidMatch ? 50 : 34);
        if (g is not null)
        {
            var strip = new Rectangle(x, y, w, stripH);
            var statusColor = s.OverallStatus switch
            {
                LiveDataStatus.Confirmed => Theme.Green,
                LiveDataStatus.Partial or LiveDataStatus.Estimated => Theme.Friendly,
                _ => Theme.Muted
            };
            DrawCardBox(g, strip, Theme.Elevated, Theme.Border, statusColor);
            var row1 = new Rectangle(strip.X + Px(12), strip.Y + Px(4), strip.Width - Px(22), LineHeight(NativePageStyle.BodyBold) + Px(2));
            var badgeLeft = DrawRightPill(g, s.StatusBadge, row1.Right, row1.Y, row1.Height,
                Color.FromArgb(Theme.IsLight ? 28 : 44, statusColor), statusColor);
            var roundInfo = $"{s.RoundText}  ·  {s.PhaseText}" + (s.SideText != "—" ? $"  ·  {s.SideText}" : "");
            TextRenderer.DrawText(g, roundInfo, NativePageStyle.BodyBold,
                new Rectangle(row1.X, row1.Y, Math.Max(0, badgeLeft - row1.X - Px(6)), row1.Height), Theme.Text, LeftFlags);

            if (s.StartedMidMatch)
            {
                var noteRect = new Rectangle(strip.X + Px(12), row1.Bottom + Px(1), strip.Width - Px(20), LineHeight(NativePageStyle.Small));
                TextRenderer.DrawText(g, "※ 試合途中から取得を開始したため部分取得として表示中", NativePageStyle.Small, noteRect, Theme.Muted, LeftFlags);
            }
        }
        y += stripH + Px(7);

        // 2. 2-Column Live Metrics Grid
        y = DrawSectionHeader(g, x, y, w, "リアルタイム基本統計", null, Theme.Friendly);
        var gap = Px(5);
        var colW = (w - gap) / 2;
        var tileH = Px(44);
        for (var i = 0; i < s.Metrics.Count; i += 2)
        {
            if (g is not null)
            {
                DrawMetricTile(g, new Rectangle(x, y, colW, tileH), s.Metrics[i]);
                if (i + 1 < s.Metrics.Count)
                    DrawMetricTile(g, new Rectangle(x + colW + gap, y, w - colW - gap, tileH), s.Metrics[i + 1]);
            }
            y += tileH + gap;
        }
        y += Px(3);

        // 3. Opponent Duel Matrix with Character Icons
        var duelBadge = s.Duels.Any(d => d.Status == LiveDataStatus.Confirmed && (d.KillsAgainst > 0 || d.DeathsAgainst > 0)) ? "確定" : "推定";
        y = DrawSectionHeader(g, x, y, w, "誰に何回倒した・やられたか", s.Duels.Count > 0 ? duelBadge : null, Theme.Opposing);
        if (s.Duels.Count == 0)
        {
            var emptyH = Px(42);
            if (g is not null)
            {
                var box = new Rectangle(x, y, w, emptyH);
                DrawCardBox(g, box, Theme.Elevated, Color.FromArgb(90, Theme.Border));
                TextRenderer.DrawText(g, "交戦データがまだありません（試合開始・交戦後に集計）",
                    NativePageStyle.Small, Rectangle.Inflate(box, -Px(10), 0), Theme.Muted, CenterFlags);
            }
            y += emptyH + Px(6);
        }
        else
        {
            var weaponReserve = s.Weapons.Count > 0 ? Px(26) + s.Weapons.Count * Px(34) : 0;
            var rowH = AdaptiveDuelRowHeight((y - yOffset) + weaponReserve, s.Duels.Count);
            y = DrawDuelList(g, x, y, w, s.Duels, rowH, recordHits: true, yOffset: yOffset);
        }

        // 4. Weapon Breakdown
        if (s.Weapons.Count > 0)
        {
            y += Px(2);
            y = DrawSectionHeader(g, x, y, w, "武器別パフォーマンス", null, Theme.Friendly);
            var wRowH = Px(30);
            foreach (var wp in s.Weapons)
            {
                if (g is not null)
                {
                    var rect = new Rectangle(x, y, w, wRowH);
                    DrawCardBox(g, rect, Theme.Elevated, Color.FromArgb(90, Theme.Border));
                    var leftRect = new Rectangle(rect.X + Px(10), rect.Y, rect.Width / 2 - Px(12), rect.Height);
                    TextRenderer.DrawText(g, wp.Weapon, NativePageStyle.BodyBold, leftRect, Theme.Text, LeftFlags);
                    var kdStr = $"{wp.Kills} 倒  ·  {wp.Deaths} 被" + (wp.SubText.Length > 0 ? $"  ·  {wp.SubText}" : "");
                    var rightRect = new Rectangle(leftRect.Right, rect.Y, rect.Right - leftRect.Right - Px(10), rect.Height);
                    TextRenderer.DrawText(g, kdStr, NativePageStyle.SmallBold, rightRect, Theme.Muted, RightFlags);
                }
                y += wRowH + Px(4);
            }
        }

        return y;
    }

    private int RenderTimeline(Graphics? g, int x, int y, int w)
    {
        if (timelineModel is not { } t) return y;

        // 1. Compact 2-Column Round Breakdown Grid (keeps rounds scannable without pushing kill timeline off screen)
        y = DrawSectionHeader(g, x, y, w, "ラウンド別履歴", t.Rounds.Count > 0 ? $"{t.Rounds.Count}R" : null, Theme.Friendly);
        if (t.Rounds.Count == 0)
        {
            var emptyH = Px(36);
            if (g is not null)
            {
                var box = new Rectangle(x, y, w, emptyH);
                DrawCardBox(g, box, Theme.Elevated, Color.FromArgb(90, Theme.Border));
                TextRenderer.DrawText(g, "ラウンド履歴はまだありません", NativePageStyle.Small,
                    Rectangle.Inflate(box, -Px(10), 0), Theme.Muted, CenterFlags);
            }
            y += emptyH + Px(8);
        }
        else
        {
            var gap = Px(5);
            var colW = (w - gap) / 2;
            var rRowH = Px(28);
            for (var i = 0; i < t.Rounds.Count; i += 2)
            {
                if (g is not null)
                {
                    DrawRoundCompactCell(g, new Rectangle(x, y, colW, rRowH), t.Rounds[i]);
                    if (i + 1 < t.Rounds.Count)
                        DrawRoundCompactCell(g, new Rectangle(x + colW + gap, y, w - colW - gap, rRowH), t.Rounds[i + 1]);
                }
                y += rRowH + Px(4);
            }
            y += Px(5);
        }

        // 2. Kill / Death Timeline with Character Icons
        y = DrawSectionHeader(g, x, y, w, "キルタイムライン（直近の交戦）", t.Events.Count > 0 ? $"{t.Events.Count}件" : null, Theme.Opposing);
        if (t.Events.Count == 0)
        {
            var emptyH = Px(40);
            if (g is not null)
            {
                var box = new Rectangle(x, y, w, emptyH);
                DrawCardBox(g, box, Theme.Elevated, Color.FromArgb(90, Theme.Border));
                TextRenderer.DrawText(g, "キル・デスイベントはまだ記録されていません", NativePageStyle.Small,
                    Rectangle.Inflate(box, -Px(10), 0), Theme.Muted, CenterFlags);
            }
            y += emptyH;
        }
        else
        {
            var rowH = Px(41);
            foreach (var ev in t.Events)
            {
                if (g is not null)
                {
                    var rect = new Rectangle(x, y, w, rowH);
                    var accent = ev.IsKill ? Theme.Friendly : Theme.Opposing;
                    DrawCardBox(g, rect, Theme.Elevated, Color.FromArgb(100, Theme.Border), accent);

                    var cx = rect.X + Px(9);
                    var rWidth = Math.Max(Px(38), TextRenderer.MeasureText(g, "R24", NativePageStyle.NumericBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(12));
                    var rRect = new Rectangle(cx, rect.Y + Px(8), rWidth, rect.Height - Px(16));
                    DrawPillBox(g, rRect, Theme.Surface, Theme.Muted, $"R{ev.Round}", NativePageStyle.NumericBold);
                    cx = rRect.Right + Px(6);

                    var actWidth = Math.Max(Px(68), TextRenderer.MeasureText(g, "やられた", NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(14));
                    var actRect = new Rectangle(cx, rect.Y + Px(8), actWidth, rect.Height - Px(16));
                    var actBg = Color.FromArgb(Theme.IsLight ? 28 : 44, accent);
                    DrawPillBox(g, actRect, actBg, accent, ev.IsKill ? "倒した" : "やられた", NativePageStyle.SmallBold);
                    cx = actRect.Right + Px(8);

                    var iconSize = Px(27);
                    var iconRect = new Rectangle(cx, rect.Y + (rowH - iconSize) / 2, iconSize, iconSize);
                    DrawAgentPortrait(g, ev.OpponentAgentId, ev.OpponentAgent, iconRect, Px(5), 1f);
                    cx = iconRect.Right + Px(8);

                    var rightEdge = rect.Right - Px(8);
                    if (ev.IsHeadshot)
                    {
                        rightEdge = DrawRightPill(g, "HS", rightEdge, rect.Y + Px(9), rect.Height - Px(18),
                            Color.FromArgb(Theme.IsLight ? 30 : 46, Theme.Green), Theme.Green) - Px(4);
                    }
                    if (ev.IsFirstKill)
                    {
                        rightEdge = DrawRightPill(g, "FK", rightEdge, rect.Y + Px(9), rect.Height - Px(18),
                            Color.FromArgb(Theme.IsLight ? 30 : 46, Theme.Friendly), Theme.Friendly) - Px(4);
                    }

                    var nameWidth = Math.Max(0, rightEdge - cx - Px(4));
                    var line1H = LineHeight(NativePageStyle.BodyBold);
                    var line2H = LineHeight(NativePageStyle.Small);
                    var top = rect.Y + (rowH - line1H - line2H) / 2;
                    TextRenderer.DrawText(g, ev.OpponentAgent, NativePageStyle.BodyBold,
                        new Rectangle(cx, top, nameWidth, line1H), Theme.Text, LeftFlags);
                    var subParts = new List<string>(2);
                    if (ev.OpponentName.Length > 0 && !ev.OpponentName.Equals(ev.OpponentAgent, StringComparison.OrdinalIgnoreCase))
                        subParts.Add(ev.OpponentName);
                    if (ev.Weapon.Length > 0 && ev.Weapon != "不明") subParts.Add(ev.Weapon);
                    subParts.Add(ev.Status == LiveDataStatus.Confirmed ? "確定" : "推定");
                    TextRenderer.DrawText(g, string.Join(" · ", subParts), NativePageStyle.Small,
                        new Rectangle(cx, top + line1H, nameWidth, line2H), Theme.Muted, LeftFlags);
                }
                y += rowH + Px(4);
            }
        }

        return y;
    }

    private void DrawRoundCompactCell(Graphics g, Rectangle rect, LiveRoundRowModel r)
    {
        DrawCardBox(g, rect, Theme.Elevated, Color.FromArgb(90, Theme.Border));
        var cx = rect.X + Px(8);
        var rW = Math.Max(Px(30), TextRenderer.MeasureText(g, "R24", NativePageStyle.NumericBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(4));
        TextRenderer.DrawText(g, $"R{r.RoundNumber}", NativePageStyle.NumericBold,
            new Rectangle(cx, rect.Y, rW, rect.Height), Theme.Text, LeftFlags);
        cx += rW + Px(4);

        var (outLabel, outColor) = r.Outcome switch
        {
            MatchOutcome.Win => ("WIN", Theme.Green),
            MatchOutcome.Loss => ("LOSS", Theme.Opposing),
            MatchOutcome.Draw => ("DRAW", Theme.Muted),
            _ => ("LIVE", Theme.Friendly)
        };
        var outW = Math.Max(Px(38), TextRenderer.MeasureText(g, "LOSS", NativePageStyle.NumericBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(10));
        var outRect = new Rectangle(cx, rect.Y + Px(5), outW, rect.Height - Px(10));
        DrawPillBox(g, outRect, Color.FromArgb(Theme.IsLight ? 28 : 44, outColor), outColor, outLabel, NativePageStyle.NumericBold);
        cx = outRect.Right + Px(6);

        var statText = $"{r.Kills}K·{r.Deaths}D" + (r.Flags.Count > 0 ? $" {r.Flags[0]}" : "");
        TextRenderer.DrawText(g, statText, NativePageStyle.SmallBold,
            new Rectangle(cx, rect.Y, Math.Max(0, rect.Right - Px(6) - cx), rect.Height), Theme.Muted, RightFlags);
    }

    private int RenderEnginePerf(Graphics? g, int x, int y, int w)
    {
        if (perfModel is not { } p) return y;

        y = DrawSectionHeader(g, x, y, w, "Engine リソースモニター", p.EngineRunning ? "稼働中" : "停止中",
            p.EngineRunning ? Theme.Green : Theme.Muted);

        var gap = Px(5);
        var colW = (w - gap) / 2;
        var tileH = Px(44);
        var tiles = new (string Label, string Value, string Sub, LiveDataStatus Status)[]
        {
            ("エンジン / ゲーム", p.EngineRunning ? "稼働中" : "停止中", $"VALORANT: {(p.ValorantRunning ? "起動中" : "未起動")}", p.EngineRunning ? LiveDataStatus.Confirmed : LiveDataStatus.Unavailable),
            ("CPU 使用率", $"{p.CpuPercent:0.00}%", "アイドル・ロビー 0.5% 以下目標", LiveDataStatus.Confirmed),
            ("メモリ使用量", $"{p.WorkingSetMb:0.0} MB", $"Managed {p.ManagedHeapMb:0.0} MB", LiveDataStatus.Confirmed),
            ("Engine 追加分", $"+{p.EngineDeltaMb:0.00} MB", "目標 30.0 MB 以下", p.EngineDeltaMb <= 30.0 ? LiveDataStatus.Confirmed : LiveDataStatus.Partial),
            ("ROI 画像認識", p.CaptureActive ? $"{p.RecognitionFps:0.0} FPS" : "休止中 (0 FPS)", p.CaptureActive ? "試合中のみ限定監視" : "負荷ゼロ待機", LiveDataStatus.Confirmed),
            ("イベント処理", $"{p.EventsProcessed} 件", $"重複排除 {p.EventsDeduplicated} 件 · {p.LastLatencyMs:0.0} ms", LiveDataStatus.Confirmed),
        };
        for (var i = 0; i < tiles.Length; i += 2)
        {
            if (g is not null)
            {
                DrawMetricTile(g, new Rectangle(x, y, colW, tileH), tiles[i]);
                if (i + 1 < tiles.Length)
                    DrawMetricTile(g, new Rectangle(x + colW + gap, y, w - colW - gap, tileH), tiles[i + 1]);
            }
            y += tileH + gap;
        }

        // Combined compact Diagnostics + Calibration card
        var statusH = Px(p.RecognitionState is not null ? 46 : 30);
        if (g is not null)
        {
            var box = new Rectangle(x, y, w, statusH);
            DrawCardBox(g, box, Theme.Elevated, Color.FromArgb(100, Theme.Border));
            var calText = p.CalibrationDirectory is { } dir ? $"サンプル保存先: {dir}" : "調整用サンプル: オフ（上のスイッチで保存開始）";
            if (p.RecognitionState is not null)
            {
                var l1 = LineHeight(NativePageStyle.SmallBold);
                var l2 = LineHeight(NativePageStyle.Small);
                var top = box.Y + (statusH - l1 - l2 - Px(2)) / 2;
                var recLine = $"画面認識: {p.RecognitionState}" + (p.RecognitionDetail is not null ? $"  ·  {p.RecognitionDetail}" : "");
                TextRenderer.DrawText(g, recLine, NativePageStyle.SmallBold,
                    new Rectangle(box.X + Px(10), top, box.Width - Px(20), l1), Theme.Text, LeftFlags);
                TextRenderer.DrawText(g, calText, NativePageStyle.Small,
                    new Rectangle(box.X + Px(10), top + l1 + Px(2), box.Width - Px(20), l2), Theme.Muted, LeftFlags);
            }
            else
            {
                TextRenderer.DrawText(g, calText, NativePageStyle.Small,
                    Rectangle.Inflate(box, -Px(10), 0), Theme.Muted, LeftFlags);
            }
        }
        y += statusH + Px(7);

        // Grouped 3-row Mode Comparison Card
        y = DrawSectionHeader(g, x, y, w, "モード別の取得範囲", null, Theme.Friendly);
        (string Title, string Desc)[] modes =
        [
            ("Ultra Light", "ログ差分＋WebSocketのみ（画像認識オフ・最軽量）"),
            ("Balanced", "ログ＋連携＋試合中のみ毎秒5回のキルフィード差分認識"),
            ("Precision", "認識頻度を最大毎秒8回に引き上げ（高負荷時は自動抑制）")
        ];
        var mRowH = Px(28);
        var groupH = modes.Length * mRowH + Px(6);
        if (g is not null)
        {
            var groupBox = new Rectangle(x, y, w, groupH);
            DrawCardBox(g, groupBox, Theme.Elevated, Color.FromArgb(90, Theme.Border));
            var titleColW = Math.Max(Px(76), TextRenderer.MeasureText(g, "Ultra Light", NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(12));
            for (var i = 0; i < modes.Length; i++)
            {
                var ry = groupBox.Y + Px(3) + i * mRowH;
                if (i > 0)
                {
                    using var div = new Pen(Color.FromArgb(70, Theme.Border));
                    g.DrawLine(div, groupBox.X + Px(10), ry, groupBox.Right - Px(10), ry);
                }
                TextRenderer.DrawText(g, modes[i].Title, NativePageStyle.SmallBold,
                    new Rectangle(groupBox.X + Px(10), ry, titleColW, mRowH), Theme.Text, LeftFlags);
                TextRenderer.DrawText(g, modes[i].Desc, NativePageStyle.Small,
                    new Rectangle(groupBox.X + Px(10) + titleColW, ry, Math.Max(0, groupBox.Right - Px(10) - (groupBox.X + Px(10) + titleColW)), mRowH), Theme.Muted, LeftFlags);
            }
        }
        y += groupH;

        return y;
    }

    private int DrawSectionHeader(Graphics? g, int x, int y, int w, string title, string? rightBadge, Color accent)
    {
        var h = Px(24);
        if (g is not null)
        {
            using (var bar = new SolidBrush(accent))
                g.FillRectangle(bar, x + Px(2), y + Px(5), Math.Max(2, Px(3)), h - Px(10));
            var rightLimit = x + w;
            if (!string.IsNullOrEmpty(rightBadge))
            {
                rightLimit = DrawRightPill(g, rightBadge, x + w, y + Px(2), h - Px(4),
                    Color.FromArgb(Theme.IsLight ? 24 : 38, accent), accent) - Px(6);
            }
            var titleRect = new Rectangle(x + Px(10), y, Math.Max(0, rightLimit - (x + Px(10))), h);
            TextRenderer.DrawText(g, title, NativePageStyle.SmallBold, titleRect, Theme.Text, LeftFlags);
        }
        return y + h + Px(4);
    }

    private void DrawRankTile(Graphics g, Rectangle rect, string eyebrow, string rankName, string subText, int? tier)
    {
        DrawCardBox(g, rect, Theme.Elevated, Theme.Border);
        var pad = Px(10);
        var eyebrowH = LineHeight(NativePageStyle.Small);
        TextRenderer.DrawText(g, eyebrow, NativePageStyle.Small,
            new Rectangle(rect.X + pad, rect.Y + Px(5), rect.Width - pad * 2, eyebrowH), Theme.Muted, LeftFlags);

        var bodyTop = rect.Y + Px(5) + eyebrowH + Px(2);
        var bodyH = Math.Max(Px(20), rect.Bottom - bodyTop - Px(5));
        var textX = rect.X + pad;
        if (tier is { } t && RankImages.Get(t) is { } icon && rect.Width > Px(90))
        {
            var iconSize = Math.Clamp(bodyH, Px(20), Px(30));
            var iconRect = new Rectangle(textX, bodyTop + (bodyH - iconSize) / 2, iconSize, iconSize);
            DrawImageContained(g, icon, iconRect, 1f);
            textX = iconRect.Right + Px(7);
        }
        var availW = Math.Max(0, rect.Right - pad - textX);
        var rankFont = NativePageStyle.BodyBold;
        var hasSub = subText.Length > 0 && rankName != "データなし";
        if (hasSub)
        {
            var rH = LineHeight(rankFont);
            var sH = LineHeight(NativePageStyle.Small);
            if (rH + sH <= bodyH + Px(4))
            {
                var startY = bodyTop + (bodyH - rH - sH) / 2;
                TextRenderer.DrawText(g, rankName, rankFont, new Rectangle(textX, startY, availW, rH), Theme.Text, LeftFlags);
                TextRenderer.DrawText(g, subText, NativePageStyle.Small, new Rectangle(textX, startY + rH - Px(1), availW, sH), Theme.Muted, LeftFlags);
                return;
            }
        }
        TextRenderer.DrawText(g, rankName, rankFont, new Rectangle(textX, bodyTop, availW, bodyH),
            rankName == "データなし" ? Theme.Muted : Theme.Text, LeftFlags);
    }

    private void DrawMetricTile(Graphics g, Rectangle rect, (string Label, string Value, string Sub, LiveDataStatus Status) m)
    {
        DrawCardBox(g, rect, Theme.Elevated, Color.FromArgb(100, Theme.Border));
        var pad = Px(9);
        var innerW = Math.Max(0, rect.Width - pad * 2);
        var lH = LineHeight(NativePageStyle.Small);
        var vFont = SharedFonts.Get("Segoe UI", 10.5f, FontStyle.Bold);
        var vH = LineHeight(vFont);
        var top = rect.Y + (rect.Height - lH - vH - Px(2)) / 2;
        TextRenderer.DrawText(g, m.Label, NativePageStyle.Small, new Rectangle(rect.X + pad, top, innerW, lH), Theme.Muted, LeftFlags);
        var valColor = m.Value == "—" || m.Value.StartsWith("— / —", StringComparison.Ordinal) ? Theme.Muted : Theme.Text;
        TextRenderer.DrawText(g, m.Value, vFont, new Rectangle(rect.X + pad, top + lH + Px(1), innerW, vH), valColor, LeftFlags);
    }

    private int DrawCompactStatsGrid(Graphics? g, int x, int y, int w, IReadOnlyList<(string Label, string Value, bool Highlight)> stats)
    {
        var gap = Px(7);
        var colW = (w - gap) / 2;
        var rowH = Px(46);
        for (var i = 0; i < stats.Count; i += 2)
        {
            if (g is not null)
            {
                DrawStatSmallCard(g, new Rectangle(x, y, colW, rowH), stats[i]);
                if (i + 1 < stats.Count)
                    DrawStatSmallCard(g, new Rectangle(x + colW + gap, y, w - colW - gap, rowH), stats[i + 1]);
            }
            y += rowH + gap;
        }
        return y;
    }

    private void DrawStatSmallCard(Graphics g, Rectangle rect, (string Label, string Value, bool Highlight) item)
    {
        DrawCardBox(g, rect, Theme.Elevated, Color.FromArgb(100, Theme.Border), item.Highlight ? Theme.Friendly : null);
        var pad = Px(10);
        var innerW = Math.Max(0, rect.Width - pad * 2);
        var lH = LineHeight(NativePageStyle.Small);
        var vFont = SharedFonts.Get("Segoe UI", 10.5f, FontStyle.Bold);
        var vH = LineHeight(vFont);
        var top = rect.Y + (rect.Height - lH - vH) / 2;
        TextRenderer.DrawText(g, item.Label, NativePageStyle.Small, new Rectangle(rect.X + pad, top, innerW, lH), Theme.Muted, LeftFlags);
        TextRenderer.DrawText(g, item.Value, vFont, new Rectangle(rect.X + pad, top + lH, innerW, vH), Theme.Text, LeftFlags);
    }

    private int DrawOneOnOneCard(Graphics? g, int x, int y, int w, string selfAgentId, string selfAgentName, LiveDuelRowModel duel)
    {
        var hasExtra = duel.DamageDealt.HasValue || (duel.TopWeapon.Length > 0 && duel.TopWeapon != "不明");
        var h = Px(hasExtra ? 90 : 74);
        if (g is not null)
        {
            var card = new Rectangle(x, y, w, h);
            var borderColor = duel.Diff > 0 ? Theme.Friendly : duel.Diff < 0 ? Theme.Opposing : Theme.Border;
            DrawCardBox(g, card, Theme.Elevated, borderColor);

            var topZoneH = Px(52);
            var iconSize = Px(40);
            var leftIcon = new Rectangle(card.X + Px(12), card.Y + Px(10), iconSize, iconSize);
            var rightIcon = new Rectangle(card.Right - Px(12) - iconSize, card.Y + Px(10), iconSize, iconSize);
            DrawAgentPortrait(g, selfAgentId, selfAgentName, leftIcon, Px(7), 1f);
            DrawAgentPortrait(g, duel.AgentId, duel.AgentName, rightIcon, Px(7), 1f);

            var centerLeft = leftIcon.Right + Px(10);
            var centerRight = rightIcon.Left - Px(10);
            var centerW = Math.Max(40, centerRight - centerLeft);

            // Balanced Left ("倒した X") vs Center Diff Pill vs Right ("Y やられた")
            var numFont = SharedFonts.Get("Segoe UI", 14f, FontStyle.Bold);
            var numH = LineHeight(numFont);
            var scoreY = card.Y + Px(8);

            var diffStr = duel.Diff > 0 ? $"+{duel.Diff}" : duel.Diff < 0 ? duel.Diff.ToString() : "±0";
            var diffColor = duel.Diff > 0 ? Theme.Green : duel.Diff < 0 ? Theme.Opposing : Theme.Muted;
            var pillW = Px(42);
            var pillH = Px(20);
            var pillRect = new Rectangle(centerLeft + (centerW - pillW) / 2, scoreY + (numH - pillH) / 2, pillW, pillH);
            DrawPillBox(g, pillRect, Color.FromArgb(Theme.IsLight ? 28 : 44, diffColor), diffColor, diffStr, NativePageStyle.NumericBold);

            var leftScoreRect = new Rectangle(centerLeft, scoreY, Math.Max(0, pillRect.Left - centerLeft - Px(4)), numH);
            var rightScoreRect = new Rectangle(pillRect.Right + Px(4), scoreY, Math.Max(0, centerRight - pillRect.Right - Px(4)), numH);
            TextRenderer.DrawText(g, $"倒した {duel.KillsAgainst}", NativePageStyle.BodyBold, leftScoreRect,
                duel.KillsAgainst > 0 ? Theme.Friendly : Theme.Muted, LeftFlags);
            TextRenderer.DrawText(g, $"やられた {duel.DeathsAgainst}", NativePageStyle.BodyBold, rightScoreRect,
                duel.DeathsAgainst > 0 ? Theme.Opposing : Theme.Muted, RightFlags);

            // Tug-of-war ratio bar
            var barRect = new Rectangle(centerLeft, scoreY + numH + Px(5), centerW, Px(6));
            DrawDuelRatioBar(g, barRect, duel.KillsAgainst, duel.DeathsAgainst);

            if (hasExtra)
            {
                var parts = new List<string>(3);
                if (duel.DamageDealt.HasValue) parts.Add($"与 {duel.DamageDealt} / 被 {duel.DamageReceived ?? 0} dmg");
                if (duel.TopWeapon.Length > 0 && duel.TopWeapon != "不明") parts.Add($"主な武器: {duel.TopWeapon}");
                var footRect = new Rectangle(card.X + Px(12), card.Y + topZoneH + Px(6), card.Width - Px(24), LineHeight(NativePageStyle.Small));
                TextRenderer.DrawText(g, string.Join("   ·   ", parts), NativePageStyle.Small, footRect, Theme.Muted, CenterFlags);
            }
        }
        return y + h + Px(4);
    }

    private int DrawDuelList(Graphics? g, int x, int y, int w, IReadOnlyList<LiveDuelRowModel> duels, int rowH, bool recordHits, int yOffset)
    {
        var gap = Px(5);
        foreach (var duel in duels)
        {
            var rect = new Rectangle(x, y, w, rowH);
            if (g is null && recordHits)
            {
                duelHitRects.Add((new Rectangle(x, y - yOffset, w, rowH), duel.PlayerId));
            }
            else if (g is not null)
            {
                DrawDuelRowCard(g, rect, duel);
            }
            y += rowH + gap;
        }
        return y;
    }

    private void DrawDuelRowCard(Graphics g, Rectangle rect, LiveDuelRowModel duel)
    {
        var hovered = hoveredPlayerId is not null && duel.PlayerId.Equals(hoveredPlayerId, StringComparison.OrdinalIgnoreCase);
        var fill = duel.IsSelectedOpponent ? Theme.Selected : hovered ? Theme.Hover : Theme.Elevated;
        var border = duel.IsSelectedOpponent ? Theme.Friendly : hovered ? Theme.Friendly : Color.FromArgb(110, Theme.Border);
        var stripe = duel.Diff > 0 ? Theme.Green : duel.Diff < 0 ? Theme.Opposing : Theme.Muted;
        DrawCardBox(g, rect, fill, border, stripe);

        // 1. Character Icon (Left, adapts cleanly to row height)
        var iconSize = Math.Clamp(rect.Height - Px(14), Px(28), Px(38));
        var iconRect = new Rectangle(rect.X + Px(10), rect.Y + (rect.Height - iconSize) / 2, iconSize, iconSize);
        DrawAgentPortrait(g, duel.AgentId, duel.AgentName, iconRect, Px(6), 1f);

        // 2. Far-right Diff Pill (+3 / -2 / ±0)
        var pillW = Px(42);
        var pillH = Px(24);
        var pillRect = new Rectangle(rect.Right - Px(10) - pillW, rect.Y + (rect.Height - pillH) / 2, pillW, pillH);
        var diffText = duel.Diff > 0 ? $"+{duel.Diff}" : duel.Diff < 0 ? duel.Diff.ToString() : "±0";
        var diffColor = duel.Diff > 0 ? Theme.Green : duel.Diff < 0 ? Theme.Opposing : Theme.Muted;
        DrawPillBox(g, pillRect, Color.FromArgb(Theme.IsLight ? 28 : 44, diffColor), diffColor, diffText, NativePageStyle.NumericBold);

        // 3. Split remaining space cleanly between Agent/Name (left) and Kills/Deaths + Ratio Bar (right)
        var innerLeft = iconRect.Right + Px(10);
        var innerRight = pillRect.Left - Px(10);
        var innerW = Math.Max(40, innerRight - innerLeft);
        var idW = Math.Clamp(innerW * 42 / 100, Px(64), Px(160));
        var barX = innerLeft + idW + Px(8);
        var barW = Math.Max(Px(56), innerRight - barX);

        var line1H = LineHeight(NativePageStyle.BodyBold);
        var line2H = LineHeight(NativePageStyle.Small);
        var textTop = rect.Y + (rect.Height - line1H - line2H - Px(2)) / 2;

        TextRenderer.DrawText(g, duel.AgentName, NativePageStyle.BodyBold,
            new Rectangle(innerLeft, textTop, idW, line1H), Theme.Text, LeftFlags);

        var subLabel = duel.PlayerName.Length > 0 && !duel.PlayerName.Equals(duel.AgentName, StringComparison.OrdinalIgnoreCase)
            ? duel.PlayerName
            : duel.DamageDealt.HasValue ? $"与{duel.DamageDealt} / 被{duel.DamageReceived ?? 0}"
            : duel.TopWeapon.Length > 0 && duel.TopWeapon != "不明" ? duel.TopWeapon : "対戦相手";
        TextRenderer.DrawText(g, subLabel, NativePageStyle.Small,
            new Rectangle(innerLeft, textTop + line1H + Px(2), idW, line2H), Theme.Muted, LeftFlags);

        // 4. Balanced Kill vs Death Header + Dual-Color Ratio Bar
        var fullK = $"倒した {duel.KillsAgainst}";
        var fullD = $"やられた {duel.DeathsAgainst}";
        var wK = TextRenderer.MeasureText(g, fullK, NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width;
        var wD = TextRenderer.MeasureText(g, fullD, NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width;
        var useFullLabels = wK + wD + Px(8) <= barW;
        var kText = useFullLabels ? fullK : $"倒 {duel.KillsAgainst}";
        var dText = useFullLabels ? fullD : $"被 {duel.DeathsAgainst}";

        var labelH = LineHeight(NativePageStyle.SmallBold);
        var barH = Px(6);
        var rightZoneTop = rect.Y + (rect.Height - labelH - barH - Px(5)) / 2;
        var kRect = new Rectangle(barX, rightZoneTop, barW / 2 + Px(6), labelH);
        var dRect = new Rectangle(barX + barW / 2 - Px(6), rightZoneTop, barW - (barW / 2 - Px(6)), labelH);

        TextRenderer.DrawText(g, kText, NativePageStyle.SmallBold, kRect,
            duel.KillsAgainst > 0 ? Theme.Friendly : Theme.Muted, LeftFlags);
        TextRenderer.DrawText(g, dText, NativePageStyle.SmallBold, dRect,
            duel.DeathsAgainst > 0 ? Theme.Opposing : Theme.Muted, RightFlags);

        var ratioRect = new Rectangle(barX, rightZoneTop + labelH + Px(5), barW, barH);
        DrawDuelRatioBar(g, ratioRect, duel.KillsAgainst, duel.DeathsAgainst);
    }

    private void DrawDuelRatioBar(Graphics g, Rectangle bar, int kills, int deaths)
    {
        if (bar.Width < 6 || bar.Height < 2) return;
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var radius = Math.Max(2, bar.Height / 2);
        using (var trackPath = ThemedButton.Rounded(bar, radius))
        using (var trackBrush = new SolidBrush(Theme.Surface))
            g.FillPath(trackBrush, trackPath);

        var total = kills + deaths;
        if (total > 0)
        {
            var saved = g.Save();
            using var clipPath = ThemedButton.Rounded(bar, radius);
            g.SetClip(clipPath, CombineMode.Intersect);
            if (kills > 0 && deaths == 0)
            {
                using var b = new SolidBrush(Theme.Friendly);
                g.FillRectangle(b, bar);
            }
            else if (deaths > 0 && kills == 0)
            {
                using var b = new SolidBrush(Theme.Opposing);
                g.FillRectangle(b, bar);
            }
            else
            {
                var gap = Math.Max(1, Px(2));
                var kWidth = Math.Clamp((int)Math.Round((bar.Width - gap) * (kills / (double)total)), Px(4), bar.Width - gap - Px(4));
                using var kb = new SolidBrush(Theme.Friendly);
                using var db = new SolidBrush(Theme.Opposing);
                g.FillRectangle(kb, new Rectangle(bar.X, bar.Y, kWidth, bar.Height));
                g.FillRectangle(db, new Rectangle(bar.X + kWidth + gap, bar.Y, bar.Right - (bar.X + kWidth + gap), bar.Height));
            }
            g.Restore(saved);
        }
        g.SmoothingMode = prev;
    }

    private void DrawAgentPortrait(Graphics g, string agentId, string agentName, Rectangle rect, int radius, float opacity)
    {
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var frame = ThemedButton.Rounded(rect, radius);
        using (var back = new SolidBrush(Theme.Surface)) g.FillPath(back, frame);
        var image = LiveAgentVisuals.GetIcon(agentId, agentName);
        if (image is not null)
        {
            var saved = g.Save();
            g.SetClip(frame, CombineMode.Intersect);
            DrawImageContained(g, image, rect, opacity);
            g.Restore(saved);
        }
        else
        {
            var initial = agentName is { Length: > 0 } a && a != "—" && a != "未選択" && a != "不明" ? a[..1] : "?";
            TextRenderer.DrawText(g, initial, NativePageStyle.BodyBold, rect, Theme.Muted, CenterFlags);
        }
        using (var pen = new Pen(Color.FromArgb(110, Theme.Border)))
            g.DrawPath(pen, frame);
        g.SmoothingMode = prev;
    }

    private void DrawCardBox(Graphics g, Rectangle rect, Color fill, Color border, Color? leftStripe = null)
    {
        if (rect.Width < 4 || rect.Height < 4) return;
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new Rectangle(rect.X, rect.Y, rect.Width - 1, rect.Height - 1);
        using var path = ThemedButton.Rounded(r, Px(8));
        using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        if (leftStripe is { } accent)
        {
            var saved = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            using var sBrush = new SolidBrush(accent);
            g.FillRectangle(sBrush, rect.X, rect.Y + Px(6), Math.Max(2, Px(3)), Math.Max(2, rect.Height - Px(12)));
            g.Restore(saved);
        }
        using (var pen = new Pen(border)) g.DrawPath(pen, path);
        g.SmoothingMode = prev;
    }

    private static void DrawPillBox(Graphics g, Rectangle rect, Color fill, Color textColor, string text, Font font)
    {
        if (rect.Width < 4 || rect.Height < 4) return;
        var prev = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = ThemedButton.Rounded(rect, Math.Max(3, rect.Height / 2));
        using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
        g.SmoothingMode = prev;
        TextRenderer.DrawText(g, text, font, rect, textColor, CenterFlags);
    }

    private int DrawRightPill(Graphics g, string text, int rightX, int y, int height, Color fill, Color textColor)
    {
        var w = TextRenderer.MeasureText(g, text, NativePageStyle.SmallBold, Size.Empty, TextFormatFlags.NoPadding).Width + Px(12);
        var rect = new Rectangle(rightX - w, y, w, height);
        DrawPillBox(g, rect, fill, textColor, text, NativePageStyle.SmallBold);
        return rect.Left;
    }

    private static void DrawImageContained(Graphics g, Image image, Rectangle rect, float opacity)
    {
        if (image.Width <= 0 || image.Height <= 0 || rect.Width <= 0 || rect.Height <= 0) return;
        var scale = Math.Min(rect.Width / (float)image.Width, rect.Height / (float)image.Height);
        var w = Math.Max(1, (int)Math.Round(image.Width * scale));
        var h = Math.Max(1, (int)Math.Round(image.Height * scale));
        var target = new Rectangle(rect.X + (rect.Width - w) / 2, rect.Y + (rect.Height - h) / 2, w, h);
        var interp = g.InterpolationMode; var pixel = g.PixelOffsetMode;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (opacity >= 1f) g.DrawImage(image, target);
        else
        {
            using var attrs = new ImageAttributes();
            attrs.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
            g.DrawImage(image, target, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attrs);
        }
        g.InterpolationMode = interp; g.PixelOffsetMode = pixel;
    }
}
