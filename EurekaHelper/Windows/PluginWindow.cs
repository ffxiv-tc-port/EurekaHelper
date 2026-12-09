using Dalamud.Interface.Windowing;
using System;
using System.Numerics;
using Dalamud.Interface;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Colors;
using Dalamud.Utility;
using EurekaHelper.System;
using EurekaHelper.XIV;
using EurekaHelper.XIV.Zones;
using Lumina.Excel.Sheets;
using System.Text;
using System.Threading;
using TcUiKit;

namespace EurekaHelper.Windows
{
    public class PluginWindow : Window, IDisposable
    {
        private readonly EurekaHelper Plugin = null!;

        public PluginWindow(EurekaHelper plugin) : base(Loc.Text("Eureka Helper"))
        {
            Plugin = plugin;
            SizeConstraints = new WindowSizeConstraints
                { MinimumSize = new Vector2(566, 520), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        }

        // Index 1-4 = Anemos/Pagos/Pyros/Hydatos (see Utils.GetIndexOfZone). Each zone keeps its
        // own independent tracker connection/UI state - you're never expected to be connected to
        // more than one at a time (can't be in two maps at once), but switching zone tabs (or
        // ZoneManager auto-reconnecting on zone entry) shouldn't lose what was set up for the
        // others.
        private static readonly EurekaConnectionManager[] Connections = new EurekaConnectionManager[5];
        private int SelectedTrackerZoneIndex = 1;

        // Ovni (未確認飛行物體) and Tristitia (兵武塔調查支援) live in Hydatos's fate table
        // (they share its TerritoryId/tracker) but are shown on their own dedicated "BA" tab
        // instead of alongside Hydatos's regular NM roster - excluded from DrawTracker()'s normal
        // zone table and rendered by DrawBaTab() instead (see DrawBaCompactView()).
        private static readonly HashSet<ushort> BaFateIds = new() { 1424, 1422 };

        private EurekaConnectionManager Connection
        {
            get => Connections[SelectedTrackerZoneIndex] ??= new EurekaConnectionManager();
            set => Connections[SelectedTrackerZoneIndex] = value;
        }

        public EurekaConnectionManager GetConnection(int zoneIndex) => Connections[zoneIndex] ??= new EurekaConnectionManager();

        // 不建立預設連線，只回目前放在該區的那一個（可能是 null）。
        internal static EurekaConnectionManager PeekConnection(int zoneIndex) => Connections[zoneIndex];

        // DisposeAllConnections 之後為 true：之後才完成的加入／建立不寫回陣列，直接收掉。
        private static volatile bool _connectionsClosed;

        // The single funnel point for replacing a zone's connection - also persists it into
        // Configuration.TrackerMemory (code/password/server ID) so a plugin reload/restart can
        // silently rejoin it later (see ZoneManager.HandleZoneEntry).
        // 多從執行緒池呼叫：連線當場換掉（被換掉的那條收掉），寫記憶與存檔交給 ZoneManager 排到框架執行緒。
        public void SetConnection(int zoneIndex, EurekaConnectionManager connection)
        {
            var previous = Interlocked.Exchange(ref Connections[zoneIndex], connection);
            if (TakeBackIfClosed(zoneIndex, connection))
                return;

            if (previous != null && !ReferenceEquals(previous, connection))
                previous.Dispose();

            Remember(zoneIndex, connection, manual: true);
        }

        // 只在該區放的仍是 expected、而且它沒連著時才換上 connection；換不了就把 connection 收掉。
        // 給「開始時看過該區、await 回來才寫」的自動流程用，避免蓋掉等待期間使用者自己加入的追蹤器。
        internal bool TryReplaceConnection(int zoneIndex, EurekaConnectionManager expected, EurekaConnectionManager connection)
        {
            if (connection == null)
                return false;

            if ((expected != null && expected.IsConnected())
                || !ReferenceEquals(Interlocked.CompareExchange(ref Connections[zoneIndex], connection, expected), expected))
            {
                connection.Dispose();
                return false;
            }

            if (TakeBackIfClosed(zoneIndex, connection))
                return false;

            if (expected != null && !ReferenceEquals(expected, connection))
                expected.Dispose();

            Remember(zoneIndex, connection, manual: false);
            return true;
        }

        // 卸載後才寫進來的：拿得回來就自己收掉（拿不回來＝DisposeAllConnections 已經收了）。
        private static bool TakeBackIfClosed(int zoneIndex, EurekaConnectionManager connection)
        {
            if (!_connectionsClosed)
                return false;

            if (connection != null && ReferenceEquals(Interlocked.CompareExchange(ref Connections[zoneIndex], null, connection), connection))
                connection.Dispose();
            return true;
        }

        private void Remember(int zoneIndex, EurekaConnectionManager connection, bool manual)
        {
            if (connection == null || !connection.IsConnected())
                return;

            var entry = new TrackerMemoryEntry
            {
                Code = connection.GetTrackerId(),
                Password = connection.CanModify() ? connection.GetTrackerPassword() : string.Empty,
                ServerId = ZoneManager.GetLastServerId(zoneIndex),
                JoinedOutsideZone = manual && ZoneManager.CurrentZoneIndex != zoneIndex,
            };
            Plugin.ZoneManager.QueueRememberTracker(zoneIndex, connection, entry);
        }

        public void Dispose()
        {
        }

        public override void Draw()
        {
            if (ImGui.BeginTabBar("EHelperTab"))
            {
                if (ImGui.BeginTabItem(Loc.Text("Tracker")))
                {
                    DrawTrackerTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("BA")))
                {
                    DrawBaTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("Elementals")))
                {
                    DrawElementalTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("Mutant Monsters")))
                {
                    DrawMutantMonstersTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("Treasure Hunt")))
                {
                    DrawTreasureHuntTab();
                    ImGui.EndTabItem();
                }

                if (EurekaHelper.Config.EnableHazardMarkers && ImGui.BeginTabItem(Loc.Text("Hazards")))
                {
                    DrawHazardsTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("Configuration")))
                {
                    DrawSettingsTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("Instance")))
                {
                    DrawInstanceTab();
                    ImGui.EndTabItem();
                }

                if (ImGui.BeginTabItem(Loc.Text("About")))
                {
                    DrawAboutTab();
                    ImGui.EndTabItem();
                }

                if (EurekaHelper.Config.EnableSplatoonAggroRanges && ImGui.BeginTabItem(Loc.Text("Debug")))
                {
                    DrawDebugTab();
                    ImGui.EndTabItem();
                }

                ImGui.EndTabBar();
            }
        }

        // Index 1-4 = Anemos/Pagos/Pyros/Hydatos, mirroring Connections - these are just the
        // input-box text for the Code/Password fields, kept per-zone so typing/joining in one
        // zone tab doesn't overwrite what's shown in another.
        private readonly string[] TrackerCodeInputs = new string[5];
        private readonly string[] TrackerPasswordInputs = new string[5];

        public string TrackerCode
        {
            get => TrackerCodeInputs[SelectedTrackerZoneIndex] ??= string.Empty;
            set => TrackerCodeInputs[SelectedTrackerZoneIndex] = value;
        }

        public string TrackerPassword
        {
            get => TrackerPasswordInputs[SelectedTrackerZoneIndex] ??= string.Empty;
            set => TrackerPasswordInputs[SelectedTrackerZoneIndex] = value;
        }

        private AggroType DebugAggroType = AggroType.Aural;
        private AggroShape DebugAggroShape = AggroShape.Circle;
        private float DebugRadius = 10f;
        private int DebugConeHalfAngle = 60;
        private Vector4 DebugColor = new(1f, 1f, 0f, 1f);
        private float DebugThickness = 2f;
        private string DebugBossNameOverride = string.Empty;

        // Tracks which zone we last auto-switched the tab bar for, so the jump only happens once
        // per zone entry (edge-triggered off ZoneManager.CurrentZoneIndex) rather than fighting
        // the user every frame if they manually click a different tab afterwards.
        private int _lastAutoSwitchedZoneIndex;

        public void DrawTrackerTab()
        {
            var autoSwitchToZoneIndex = -1;
            if (ZoneManager.CurrentZoneIndex is >= 1 and <= 4 && ZoneManager.CurrentZoneIndex != _lastAutoSwitchedZoneIndex)
            {
                autoSwitchToZoneIndex = ZoneManager.CurrentZoneIndex;
                _lastAutoSwitchedZoneIndex = ZoneManager.CurrentZoneIndex;
            }

            if (ImGui.BeginTabBar("EHelperTrackerZoneTab"))
            {
                for (var zoneIndex = 1; zoneIndex <= Constants.EurekaZones.Length; zoneIndex++)
                {
                    var zoneName = Loc.Text(Utils.GetZoneName(Constants.EurekaZones[zoneIndex - 1]));
                    var flags = zoneIndex == autoSwitchToZoneIndex ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                    if (ImGui.BeginTabItem(zoneName, flags))
                    {
                        SelectedTrackerZoneIndex = zoneIndex;
                        DrawTrackerZoneTab();
                        ImGui.EndTabItem();
                    }
                }

                ImGui.EndTabBar();
            }
        }

        // 送出在背景跑、例外就地吞掉：這一幀的繪製照常畫完，連線出錯也不會變成未處理例外。
        private static void SetTrackerVisibilityInBackground(EurekaConnectionManager connection, int dataCenterId)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await connection.SetTrackerVisiblity(dataCenterId);
                }
                catch (Exception ex)
                {
                    DalamudApi.Log.Warning($"[PluginWindow] 設定追蹤器公開／私人失敗：{ex.Message}");
                }
            });
        }

        public void DrawTrackerZoneTab()
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(Loc.Text("Settings:"));
            ImGui.SameLine();

            ImGui.SameLine();

            if (!Connection.IsConnected())
            {
                // Each tab is already scoped to a single zone, so there's no need to pick which
                // zone's tracker to create - just create one for whichever tab is currently open.
                var zoneIndex = SelectedTrackerZoneIndex;
                if (ImGuiComponents.IconButton(FontAwesomeIcon.Plus))
                    EurekaHelper.RunInBackground("建立追蹤器", () => CreateTracker(zoneIndex));
                Utils.SetTooltip(Loc.Text("Create a new tracker"));
            }

            else if (Connection.IsConnected())
            {
                if (ImGuiComponents.IconButton(FontAwesomeIcon.Link))
                    Utils.CopyToClipboard(
                        $"{Utils.CombineUrl(Constants.EurekaTrackerLink, Connection.GetTrackerId())}");
                Utils.SetTooltip(Loc.Text("Copy tracker link to clipboard"));

                if (Connection.CanModify())
                {
                    ImGui.SameLine();

                    if (ImGuiComponents.IconButton(FontAwesomeIcon.Key))
                        Utils.CopyToClipboard(Connection.GetTrackerPassword());
                    Utils.SetTooltip(Loc.Text("Copy tracker password to clipboard"));

                    ImGui.SameLine();

                    if (Connection.IsPublic())
                    {
                        if (ImGuiComponents.IconButton(FontAwesomeIcon.Lock))
                            SetTrackerVisibilityInBackground(Connection, -1);

                        Utils.SetTooltip(Loc.Text("Set tracker to private"));
                    }
                    else
                    {
                        if (ImGuiComponents.IconButton(FontAwesomeIcon.LockOpen))
                        {
                            if (Plugin.CurrentDatacenterId == 0)
                                EurekaHelper.PrintMessage(
                                    Loc.Text("This datacenter is not supported currently. Please submit an issue if you think this is incorrect."));
                            else
                                SetTrackerVisibilityInBackground(Connection, Plugin.CurrentDatacenterId);
                        }

                        Utils.SetTooltip(Loc.Text("Set tracker to public"));
                    }
                }

                ImGui.SameLine();

                if (ImGuiComponents.IconButton(FontAwesomeIcon.Globe))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = $"{Constants.EurekaTrackerLink}{Connection.GetTrackerId()}",
                        UseShellExecute = true
                    });
                }

                Utils.SetTooltip(Loc.Text("Opens the tracker in a browser"));

                ImGui.SameLine();

                if (ImGuiComponents.IconButton(FontAwesomeIcon.FileExport))
                {
                    var zoneIndex = SelectedTrackerZoneIndex;
                    var oldTrackerId = Connection.GetTrackerId();
                    EurekaHelper.RunInBackground("匯出追蹤器", () => ExportTracker(zoneIndex, oldTrackerId));
                }
                Utils.SetTooltip(Loc.Text("Exports the current tracker to a new one"));

                ImGui.SameLine();

                if (ImGuiComponents.IconButton(FontAwesomeIcon.Sync))
                    ZoneManager.RebuildTrackerConnection(SelectedTrackerZoneIndex);
                Utils.SetTooltip(Loc.Text("Rebuild tracker connection"));

                ImGui.SameLine();

                if (ImGuiComponents.IconButton(FontAwesomeIcon.SignOutAlt))
                {
                    var conn = Connection;
                    EurekaHelper.RunInBackground("離開追蹤器", () => conn.Close());
                }

                Utils.SetTooltip(Loc.Text("Leave the current tracker"));

                ImGui.SameLine();

                ImGuiComponents.IconButton(FontAwesomeIcon.CloudSun);
                if (ImGui.IsItemHovered())
                {
                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));

                    ImGui.BeginTooltip();

                    float spacing = ImGui.GetStyle().ItemInnerSpacing.X;
                    ImGui.Text(Loc.Text("E.T:"));
                    ImGui.SameLine(0.0f, spacing);
                    ImGui.TextColored(new Vector4(0.0f, 1.0f, 0.0f, 1.0f), $"{EorzeaTime.Now.EorzeaDateTime:HH:mm}");
                    ImGui.SameLine(0.0f, spacing);

                    if (EorzeaTime.Now.EorzeaDateTime.Hour < 6 || EorzeaTime.Now.EorzeaDateTime.Hour >= 19)
                    {
                        ImGui.Text(Loc.Text("(Night)"));
                        ImGui.Text(Loc.Format("Day in {0}", EorzeaTime.Now.TimeUntilDay().ToString("mm'm 'ss's'")));
                    }
                    else
                    {
                        ImGui.Text(Loc.Text("(Day)"));
                        ImGui.Text(Loc.Format("Night in {0}", EorzeaTime.Now.TimeUntilNight().ToString("mm'm 'ss's'")));
                    }

                    // 只取一次：執行緒池的 Close() 隨時會把 Tracker 設成 null。
                    var weatherTracker = Connection.GetTracker();
                    if (weatherTracker != null)
                    {
                        ImGui.Dummy(new Vector2(0.0f, 10.0f));

                        ImGui.Text(Loc.Text("Weather:"));
                        ImGui.SameLine(0.0f, spacing);
                        ImGui.TextColored(new Vector4(0.0f, 1.0f, 0.0f, 1.0f),
                            $"{weatherTracker.GetCurrentWeatherInfo().Weather.ToFriendlyString()}");
                        ImGui.Text(Loc.Format("Ends in {0}", weatherTracker.GetCurrentWeatherInfo().Timeleft.ToString("mm'm 'ss's'")));

                        ImGui.Dummy(new Vector2(0.0f, 10.0f));

                        ImGui.Text(Loc.Text("Weather Forecast:"));
                        var weatherForecast = weatherTracker.GetAllNextWeatherTime();
                        foreach (var (Weather, Time) in weatherForecast)
                        {
                            ImGui.TextColored(PurpleColorText, Weather.ToFriendlyString());
                            ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                            ImGui.Text(Loc.Format("in: {0}", Time.ToString(Time.Hours > 0 ? "hh'h 'mm'm 'ss's'" : "mm'm 'ss's'")));
                        }
                    }

                    ImGui.EndTooltip();

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();
                }

                ImGui.SameLine();

                ImGuiComponents.IconButton(FontAwesomeIcon.InfoCircle);
                if (ImGui.IsItemHovered())
                {
                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));

                    ImGui.BeginTooltip();

                    ImGui.TextColored(GreenColorText, Loc.Text("Green"));
                    ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                    ImGui.Text(Loc.Text("=> Ready to be spawned"));
                    ImGui.TextColored(RedColorText, Loc.Text("Red"));
                    ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                    ImGui.Text(Loc.Text("=> Has been popped and is on a respawn timer"));
                    ImGui.TextColored(OrangeColorText, Loc.Text("Orange"));
                    ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                    ImGui.Text(Loc.Text("=> One of the requirements is not met to spawn/prep the NM"));

                    ImGui.EndTooltip();

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();
                }

                var lastKnownServerId = ZoneManager.GetLastServerId(SelectedTrackerZoneIndex);
                var idViewersText = lastKnownServerId != 0
                    ? Loc.Format("ID: {0}\t\tServer ID: {1}\t\tViewers: {2}", Connection.GetTrackerId(), lastKnownServerId, Connection.GetViewers())
                    : Loc.Format("ID: {0}\t\tViewers: {1}", Connection.GetTrackerId(), Connection.GetViewers());
                ImGui.SameLine(ImGui.GetContentRegionAvail().X - ImGui
                    .CalcTextSize(idViewersText).X);
                ImGui.AlignTextToFramePadding();
                ImGui.Text(idViewersText);
            }

            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(5.0f, 5.0f));
            if (ImGui.BeginTable("TrackerConnectionSettings", 3,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.NoBordersInBody))
            {
                ImGui.TableSetupColumn(Loc.Text("Code"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Password"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Button"));

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.Text(Loc.Text("Code:"));
                ImGui.SameLine();
                ImGui.SetNextItemWidth(UiScale.Px(110f));
                var trackerCode = TrackerCode;
                ImGui.InputTextWithHint("##TrackerCode", Loc.Text("Enter 6 digit code"), ref trackerCode, 6);
                TrackerCode = trackerCode;

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.Text(Loc.Text("Password:"));
                ImGui.SameLine();
                ImGui.SetNextItemWidth(UiScale.Px(200f));
                var trackerPassword = TrackerPassword;
                ImGui.InputTextWithHint("##TrackerPassword", Loc.Text("Enter tracker password"), ref trackerPassword, 100);
                TrackerPassword = trackerPassword;
                Utils.SetTooltip(
                    Loc.Text("Don't input if you just want to join a tracker.\nIf you have the password, enter the correct password or you'll need to press \"Set\" again."));

                ImGui.TableNextColumn();
                if (ImGui.Button(Loc.Text("Set"), new Vector2(ImGui.GetContentRegionAvail().X, 0.0f)))
                {
                    if (!string.IsNullOrWhiteSpace(TrackerCode))
                    {
                        // Capture which zone tab this was clicked from now (synchronously) rather
                        // than reading SelectedTrackerZoneIndex again once the await completes -
                        // the user may have switched tabs by then, which would otherwise silently
                        // apply the result to the wrong zone's connection.
                        var zoneIndex = SelectedTrackerZoneIndex;
                        var conn = Connections[zoneIndex] ??= new EurekaConnectionManager();
                        var enteredCode = TrackerCode;
                        var enteredPassword = TrackerPassword;
                        EurekaHelper.RunInBackground("加入追蹤器", async () =>
                        {
                            if (conn.GetTrackerId() == enteredCode)
                            {
                                if (conn.IsConnected() && !conn.CanModify() &&
                                    !string.IsNullOrWhiteSpace(enteredPassword))
                                {
                                    await conn.SetPassword(enteredPassword);
                                    SetConnection(zoneIndex, conn);
                                }
                            }
                            else
                            {
                                if (conn.IsConnected())
                                    await conn.Close();

                                SetConnection(zoneIndex, await EurekaConnectionManager.JoinTracker(enteredCode, enteredPassword));
                            }
                        });
                    }
                }

                Utils.SetTooltip(Loc.Text("Joins a tracker with the specified ID and password"));

                ImGui.EndTable();
            }

            ImGui.PopStyleVar();

            ImGui.Spacing();

            if (ImGui.Button(Loc.Text("Sync Recent Pops")))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await EurekaHelper.Plugin.CookieBoxTracker.ResyncRecentSpawnsAsync(TimeSpan.FromHours(2));
                    }
                    catch (Exception ex)
                    {
                        DalamudApi.Log.Warning($"[CookieBoxTracker] Manual resync failed: {ex.Message}");
                    }
                });
            }
            Utils.SetTooltip(Loc.Text("Fetches pop times reported in the last 2 hours from the community tracker and applies any that are newer than what's currently recorded.\n\nThe new times are only sent to your tracker when \"Forward community tracker pop times\" is on and you are connected with the password; otherwise only your local times are updated."));

            ImGui.Spacing();
            DrawTrackerTable();
        }

        // Ovni/Tristitia share Hydatos's tracker connection (defined with Hydatos's TerritoryId/MapId in EurekaHydatos.cs),
        // so this tab needs no connect/join UI of its own: it borrows zone index 4 (Hydatos) for the duration of the draw
        // and shows those two fates plus the community tracker's BA data (see BaFateIds / CookieBoxTracker's eureka/ba
        // subscription). SelectedTrackerZoneIndex is restored afterward since it also drives the Tracker tab's input boxes.
        public void DrawBaTab()
        {
            var previousZoneIndex = SelectedTrackerZoneIndex;
            SelectedTrackerZoneIndex = 4;
            try
            {
                DrawBaCompactView();
            }
            finally
            {
                SelectedTrackerZoneIndex = previousZoneIndex;
            }
        }

        // Ovni/Tristitia are the only two fates here (never more than 2 rows), and each has extra
        // BA-specific data (tower occupancy blocking respawn, real spawnedAt/killedAt from the
        // community tracker, host schedule) that doesn't fit the generic multi-NM sortable table
        // used by the regular zone tabs - so this renders a small custom, non-tabular layout
        // instead of reusing DrawTracker()'s table.
        private void DrawBaCompactView()
        {
            ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0.0f, 0.0f));
            ImGui.BeginChild("EurekaTracker##Ba", new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y), true);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();

            if (!Connection.IsConnected())
            {
                if (Connection.IsInvalid())
                    Utils.CenterText(Loc.Text("Invalid Tracker"));
                else
                    Utils.CenterText(Loc.Text("Not connected to a tracker"));

                ImGui.EndChild();
                return;
            }

            ImGui.Spacing();
            ImGui.Indent();

            DrawBaTowerStatus();

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            var fates = Connection.GetTracker()?.GetFates().Where(x => BaFateIds.Contains(x.FateId)).OrderBy(x => x.FateId).ToList()
                        ?? new List<EurekaFate>();
            foreach (var fate in fates)
            {
                var baState = fate.BossName == "Ovni"
                    ? EurekaHelper.Plugin.CookieBoxTracker.GetBaJellyfishState()
                    : EurekaHelper.Plugin.CookieBoxTracker.GetBaDeskState();

                DrawBaEncounterRow(fate, baState);
                ImGui.Spacing();
            }

            ImGui.Separator();
            ImGui.Spacing();
            DrawBaSchedule();

            ImGui.Unindent();
            ImGui.EndChild();
        }

        private void DrawBaTowerStatus()
        {
            var (hasPeople, at, reportedBy) = EurekaHelper.Plugin.CookieBoxTracker.GetBaTowerStatus();

            ImGui.AlignTextToFramePadding();
            ImGui.Text(Loc.Text("Tower Status:"));
            ImGui.SameLine();

            if (hasPeople is null)
                ImGui.TextDisabled(Loc.Text("Tower Status Unknown"));
            else if (hasPeople.Value)
                ImGui.TextColored(RedColorText, Loc.Text("Occupied"));
            else
                ImGui.TextColored(GreenColorText, Loc.Text("Empty"));

            if (at > 0)
            {
                var reportedAt = DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime().DateTime;
                ImGui.SameLine();
                ImGui.TextDisabled(string.IsNullOrEmpty(reportedBy)
                    ? $"({reportedAt:HH:mm})"
                    : $"({reportedAt:HH:mm} - {reportedBy})");
            }

            if (hasPeople == true)
                Utils.SetTooltip(Loc.Text("Ovni cannot respawn while the tower is occupied, per the community tracker."));
        }

        private void DrawBaEncounterRow(EurekaFate fate, (long SpawnedAt, long KilledAt, bool IsNatural, long PullTargetMs) baState)
        {
            ImGui.PushID(fate.FateId);

            Loc.TryEurekaName(fate.BossName, out var bossNameText);
            var isCurrentlyAlive = baState.SpawnedAt > 0 && baState.SpawnedAt > baState.KilledAt;

            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(PurpleColorText, $"[{fate.FateLevel}] {bossNameText ?? fate.BossName}");
            ImGui.SameLine();

            if (isCurrentlyAlive)
                ImGui.TextColored(RedColorText, Loc.Text("Spawned"));
            else if (fate.IsPopped())
                ImGui.TextColored(OrangeColorText, $"{fate.GetRespawnTimeleft():hh\\:mm\\:ss}");
            else
                ImGui.TextColored(GreenColorText, Loc.Text("Ready"));

            ImGui.SameLine();
            // 連線在按下當下抄：BA 分頁只在繪製期間借用第 4 區，背景工作開跑時選取的區可能已還原。
            var baConnection = Connection;
            var trackerId = fate.TrackerId;
            if (baConnection.CanModify())
            {
                if (isCurrentlyAlive)
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, BlueColor);
                    if (ImGui.SmallButton($"{Loc.Text("RESET")}##{fate.TrackerId}"))
                    {
                        fate.ResetCommunityKill();
                        EurekaHelper.RunInBackground("BA 分頁 RESET", () => baConnection.Reset((ushort)trackerId));
                    }
                    ImGui.PopStyleColor();
                }
                else if (!fate.IsPopped())
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, BlueColor);
                    if (ImGui.SmallButton($"{Loc.Text("POP")}##{fate.TrackerId}"))
                    {
                        var popTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                        EurekaHelper.RunInBackground("BA 分頁 POP", () => baConnection.SetPopTime((ushort)trackerId, popTime));
                    }
                    ImGui.PopStyleColor();
                }
                else
                {
                    ImGui.PushStyleColor(ImGuiCol.Button, RedColor);
                    if (ImGui.SmallButton($"{Loc.Text("RESET")}##{fate.TrackerId}"))
                    {
                        fate.ResetCommunityKill();
                        EurekaHelper.RunInBackground("BA 分頁 RESET", () => baConnection.Reset((ushort)trackerId));
                    }
                    ImGui.PopStyleColor();
                }
            }

            if (baState.SpawnedAt > 0)
            {
                var spawnedAtText = DateTimeOffset.FromUnixTimeMilliseconds(baState.SpawnedAt).ToLocalTime().ToString("HH:mm");
                ImGui.TextDisabled($"{Loc.Text("Spawned at")} {spawnedAtText}");
            }

            if (baState.PullTargetMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            {
                var pullTimeLeft = TimeSpan.FromMilliseconds(baState.PullTargetMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                ImGui.SameLine();
                ImGui.TextColored(OrangeColorText, $"{Loc.Text("Pull Timer:")} {pullTimeLeft:mm\\:ss}");
            }

            DrawBaEncounterPrediction(fate);

            ImGui.PopID();
        }

        // Mirrors the community tracker's own "出現預測" popup: the first entry is the actual cooldown estimate for THIS
        // occurrence (real kill time + whichever cooldown applied - see FateManager.NaturalTimeoutRespawnDuration/
        // ConfirmedKillRespawnDuration); further entries are projected with the ideal 35-minute full cycle and get less
        // reliable the further out they are (an early kill or new island can pull them in).
        private static void DrawBaEncounterPrediction(EurekaFate fate)
        {
            if (fate.GetKilledAt() == -1)
            {
                ImGui.TextDisabled(Loc.Text("Insufficient data"));
                return;
            }

            var next = fate.GetPoppedTime().Add(fate.RespawnDuration);
            var sb = new StringBuilder();
            for (var i = 0; i < 4; i++)
            {
                if (i > 0)
                    sb.Append("   ");
                sb.Append(next.ToString("HH:mm"));
                next = next.Add(FateManager.IdealFullCycle);
            }

            ImGui.TextDisabled($"{Loc.Text("Predicted:")} {sb}");
        }

        private void DrawBaSchedule()
        {
            ImGui.Text(Loc.Text("Upcoming Schedule:"));

            var schedule = EurekaHelper.Plugin.CookieBoxTracker.GetBaUpcomingSchedule(5);
            if (schedule.Count == 0)
            {
                ImGui.TextDisabled(Loc.Text("No upcoming schedule"));
                return;
            }

            foreach (var entry in schedule)
            {
                var start = DateTimeOffset.FromUnixTimeMilliseconds(entry.StartAt).ToLocalTime().DateTime;
                var timeText = entry.EndAt > 0
                    ? $"{start:MM/dd HH:mm}-{DateTimeOffset.FromUnixTimeMilliseconds(entry.EndAt).ToLocalTime():HH:mm}"
                    : $"{start:MM/dd HH:mm}";

                var line = $"{timeText}  {entry.SponsorName}";
                if (!string.IsNullOrEmpty(entry.FinalStatus))
                    line += $" ({entry.FinalStatus})";

                ImGui.Text(line);
                if (!string.IsNullOrEmpty(entry.Note))
                {
                    ImGui.PushTextWrapPos(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX());
                    ImGui.TextDisabled(entry.Note);
                    ImGui.PopTextWrapPos();
                }

                ImGui.Spacing();
            }
        }

        public async Task CreateTracker(int zoneId, bool printMessage = false)
        {
            (string trackerId, string password) = await EurekaConnectionManager.CreateTracker(zoneId);

            if (string.IsNullOrWhiteSpace(trackerId) && string.IsNullOrWhiteSpace(password))
            {
                DalamudApi.Log.Error("TrackerId and Password not returned from API for some reason.");
                return;
            }

            var existing = Connections[zoneId];
            if (existing != null && existing.IsConnected())
                await existing.Close();

            TrackerCodeInputs[zoneId] = trackerId;
            TrackerPasswordInputs[zoneId] = password;
            SetConnection(zoneId, await EurekaConnectionManager.JoinTracker(trackerId, password));

            if (printMessage)
                EurekaHelper.PrintMessage(
                    Loc.Format("Successfully created a tracker: {0}", Utils.CombineUrl(Constants.EurekaTrackerLink, trackerId)));
        }

        public async Task ExportTracker(int zoneIndex, string oldTrackerId, bool printMessage = false)
        {
            (string trackerId, string password) = await EurekaConnectionManager.ExportTracker(oldTrackerId);

            if (string.IsNullOrWhiteSpace(trackerId) && string.IsNullOrWhiteSpace(password))
            {
                DalamudApi.Log.Error("TrackerId and Password not returned from API for some reason.");
                return;
            }

            var existing = Connections[zoneIndex];
            if (existing != null && existing.IsConnected())
                await existing.Close();

            TrackerCodeInputs[zoneIndex] = trackerId;
            TrackerPasswordInputs[zoneIndex] = password;
            SetConnection(zoneIndex, await EurekaConnectionManager.JoinTracker(trackerId, password));

            if (printMessage)
                EurekaHelper.PrintMessage(
                    Loc.Format("Successfully exported the previous tracker: {0}", Utils.CombineUrl(Constants.EurekaTrackerLink, trackerId)));
        }

        // Ovni/Tristitia are excluded here (BaFateIds) since they're shown on their own compact
        // BA tab instead - see DrawBaCompactView().
        public void DrawTrackerTable()
        {
            const string tableId = "TrackerTable";
            Func<EurekaFate, bool> fateFilter = x => !BaFateIds.Contains(x.FateId);
            ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0.0f, 0.0f));
            ImGui.BeginChild($"EurekaTracker##{tableId}",
                new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y), true);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();

            if (Connection.IsConnected())
            {
                var numColumns = 7;
                ImGui.PushStyleColor(ImGuiCol.TableRowBg, new Vector4(1.0f, 1.0f, 1.0f, 0.0f));
                ImGui.PushStyleColor(ImGuiCol.TableRowBgAlt, new Vector4(1.0f, 1.0f, 1.0f, 0.12f));
                if (ImGui.BeginTable(tableId, numColumns,
                        ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                        ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings |
                        ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate | ImGuiTableFlags.RowBg))
                {
                    var levelTableColumnFlags = ImGuiTableColumnFlags.WidthFixed;
                    if (!EurekaHelper.Config.ShowLevelInTrackerTable)
                        levelTableColumnFlags |= ImGuiTableColumnFlags.Disabled;

                    var resetAllText = Loc.Text("Reset All");
                    ImGui.TableSetupColumn(Loc.Text("Lv"), levelTableColumnFlags);
                    ImGui.TableSetupColumn(Loc.Text("NM"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Spawned By"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Triggering"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Popped At"));
                    ImGui.TableSetupColumn(Loc.Text("Respawn In"));
                    ImGui.TableSetupColumn(resetAllText,
                        ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoSort);
                    ImGui.TableSetupScrollFreeze(0, 1);

                    ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
                    for (int column = 0; column < numColumns; column++)
                    {
                        ImGui.TableSetColumnIndex(column);
                        string columnName = ImGui.TableGetColumnName(column);
                        if (columnName != resetAllText)
                        {
                            ImGui.TableHeader(columnName);
                            continue;
                        }

                        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0.0f, 0.0f));
                        if (Connection.CanModify())
                        {
                            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.89f, 0.5f, 0.5f, 1.0f));
                            if (ImGui.Button(resetAllText, new Vector2(ImGui.GetContentRegionAvail().X, 0.0f)))
                                ImGui.OpenPopup("Confirm");
                            ImGui.PopStyleColor();
                        }
                        else
                        {
                            ImGui.BeginDisabled();
                            ImGui.Button(resetAllText, new Vector2(ImGui.GetContentRegionAvail().X, 0.0f));
                            ImGui.EndDisabled();
                        }

                        ImGui.PopStyleVar();
                    }

                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
                    if (ImGui.BeginPopup("Confirm"))
                    {
                        if (ImGui.SmallButton(Loc.Text("Confirm?")))
                        {
                            var conn = Connection;
                            foreach (var resetFate in conn.GetTracker()?.GetFates() ?? new List<EurekaFate>())
                                resetFate.ResetCommunityKill();
                            EurekaHelper.RunInBackground("全部重設", () => conn.ResetAll());
                            ImGui.CloseCurrentPopup();
                        }

                        ImGui.EndPopup();
                    }

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();

                    DrawTracker(fateFilter);

                    ImGui.EndTable();
                }

                ImGui.PopStyleColor(2);
            }
            else
            {
                if (Connection.IsInvalid())
                    Utils.CenterText(Loc.Text("Invalid Tracker"));
                else
                    Utils.CenterText(Loc.Text("Not connected to a tracker"));
            }

            ImGui.EndChild();
        }

        static readonly Vector4 RedColor = new(0.89f, 0.5f, 0.5f, 1f);
        static readonly Vector4 BlueColor = new(0.26f, 0.44f, 0.64f, 1f);

        static readonly Vector4 GreenColorText = new(0.33f, 0.76f, 0.67f, 1f);
        static readonly Vector4 RedColorText = new(0.82f, 0.49f, 0.49f, 1f);
        static readonly Vector4 OrangeColorText = new(0.9f, 0.52f, 0f, 1f);
        static readonly Vector4 PurpleColorText = new Vector4(1.0f, 0.4f, 1.0f, 1.0f);

        private string TimeAgoHours = "0";
        private string TimeAgoMinutes = "0";
        private bool IsEditing = false;

        // Same zone-tab layout as the Tracker (minus Anemos, see MutantZoneIndices), but for "變異怪物" (mutant field
        // mobs) - see MutantMonster's doc comment.
        private int SelectedMutantZoneIndex = 2;

        private static List<MutantMonster> GetMutantMonstersForZone(int zoneIndex) => zoneIndex switch
        {
            2 => EurekaPagosMutants.Monsters,
            3 => EurekaPyrosMutants.Monsters,
            4 => EurekaHydatosMutants.Monsters,
            _ => new List<MutantMonster>(),
        };

        // Anemos has no mutant-monster mechanic at all (not just "no data seeded yet"), so it's excluded from this tab
        // entirely rather than shown as an empty zone.
        private static readonly int[] MutantZoneIndices = { 2, 3, 4 };

        public void DrawMutantMonstersTab()
        {
            if (ImGui.BeginTabBar("EHelperMutantZoneTab"))
            {
                foreach (var zoneIndex in MutantZoneIndices)
                {
                    var zoneName = Loc.Text(Utils.GetZoneName(Constants.EurekaZones[zoneIndex - 1]));
                    if (ImGui.BeginTabItem(zoneName))
                    {
                        SelectedMutantZoneIndex = zoneIndex;
                        DrawMutantMonstersZoneTab();
                        ImGui.EndTabItem();
                    }
                }

                ImGui.EndTabBar();
            }
        }

        private void DrawMutantMonstersZoneTab()
        {
            var monsters = GetMutantMonstersForZone(SelectedMutantZoneIndex);

            ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0.0f, 0.0f));
            ImGui.BeginChild("MutantMonsters",
                new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y), true);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();

            if (monsters.Count == 0)
            {
                Utils.CenterText(Loc.Text("No mutant monster data for this zone yet."));
                ImGui.EndChild();
                return;
            }

            var splatoonManager = EurekaHelper.Plugin.SplatoonManager;
            var adaptedNames = splatoonManager?.GetAdaptedNames();
            var mutatedNames = splatoonManager?.GetMutatedNames();

            var (currentWeather, isNight) = SelectedMutantZoneIndex switch
            {
                2 => (EurekaPagos.GetCurrentWeatherInfoStatic().Weather, EorzeaTime.Now.IsNight),
                3 => (EurekaPyros.GetCurrentWeatherInfoStatic().Weather, EorzeaTime.Now.IsNight),
                4 => (EurekaHydatos.GetCurrentWeatherInfoStatic().Weather, EorzeaTime.Now.IsNight),
                _ => (EurekaWeather.None, false),
            };

            if (ImGui.BeginTable("MutantMonstersTable", 4,
                    ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                    ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableSetupColumn(Loc.Text("Lv"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("NM"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Status"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Coordinates"));
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableHeadersRow();

                foreach (var monster in monsters)
                {
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    ImGui.Text(monster.Level.ToString());

                    ImGui.TableSetColumnIndex(1);
                    ImGui.Text(monster.Name);

                    ImGui.TableSetColumnIndex(2);
                    if (mutatedNames != null && mutatedNames.Contains(monster.Name))
                        ImGui.TextColored(new Vector4(0.9f, 0.85f, 0.2f, 1f), Loc.Text("Mutated"));
                    else if (adaptedNames != null && adaptedNames.Contains(monster.Name))
                        ImGui.TextColored(new Vector4(0.33f, 0.76f, 0.67f, 1f), Loc.Text("Adapted"));
                    else if (monster.IsEligibleNow(currentWeather, isNight) && monster.PredictedOutcome == MutationOutcome.Mutated)
                        ImGui.TextColored(new Vector4(0.9f, 0.85f, 0.2f, 1f), Loc.Text("Can Mutate"));
                    else if (monster.IsEligibleNow(currentWeather, isNight) && monster.PredictedOutcome == MutationOutcome.Adapted)
                        ImGui.TextColored(new Vector4(0.33f, 0.76f, 0.67f, 1f), Loc.Text("Can Adapt"));
                    else
                        ImGui.TextDisabled("-");

                    ImGui.TableSetColumnIndex(3);
                    if (monster.Position is { } position)
                    {
                        ImGui.Text($"({position.X:00.0}, {position.Y:00.0})");
                        if (ImGui.IsItemClicked())
                            Utils.SetFlagMarker(monster.TerritoryId, monster.MapId, position, openMap: true);
                        Utils.SetTooltip(Loc.Text("Click to set a flag marker"));
                    }
                    else
                    {
                        ImGui.TextDisabled(Loc.Text("Roams multiple locations"));
                    }
                }

                ImGui.EndTable();
            }

            ImGui.EndChild();
        }

        private void DrawTracker(Func<EurekaFate, bool> fateFilter)
        {
            // 整個表格用同一份：執行緒池的 Close() 隨時會把 Tracker 設成 null。
            var tracker = Connection.GetTracker();
            var zoneFates = tracker?.GetFates().Where(x => x.IncludeInTracker).Where(fateFilter).ToList();
            if (zoneFates is null)
                return;

            var minRowHeight = ImGui.GetContentRegionAvail().Y / zoneFates.Count;
            var spacing = ImGui.GetStyle().ItemInnerSpacing.X;

            var sortSpecs = ImGui.TableGetSortSpecs();
            if (sortSpecs.SpecsDirty)
            {
                var specsCount = sortSpecs.SpecsCount;
                if (specsCount > 0)
                {
                    switch (sortSpecs.Specs.ColumnIndex, sortSpecs.Specs.SortDirection)
                    {
                        case (0, ImGuiSortDirection.Ascending):
                            zoneFates = zoneFates.OrderBy(x => x.FateLevel).ToList();
                            break;
                        case (0, ImGuiSortDirection.Descending):
                            zoneFates = zoneFates.OrderByDescending(x => x.FateLevel).ToList();
                            break;
                        case (1, ImGuiSortDirection.Ascending):
                            zoneFates = zoneFates.OrderBy(x => x.BossName).ToList();
                            break;
                        case (1, ImGuiSortDirection.Descending):
                            zoneFates = zoneFates.OrderByDescending(x => x.BossName).ToList();
                            break;
                        case (2, ImGuiSortDirection.Ascending):
                            zoneFates = zoneFates.OrderBy(x => x.SpawnedBy).ToList();
                            break;
                        case (2, ImGuiSortDirection.Descending):
                            zoneFates = zoneFates.OrderByDescending(x => x.SpawnedBy).ToList();
                            break;
                        case (3, ImGuiSortDirection.Ascending):
                            zoneFates = zoneFates.OrderBy(x => x.IsPopped()).ThenBy(x => x.GetRespawnTimeleft())
                                .ThenBy(x => x.FateLevel).ToList();
                            break;
                        case (3, ImGuiSortDirection.Descending):
                            zoneFates = zoneFates.OrderBy(x => !x.IsPopped())
                                .ThenByDescending(x => x.GetRespawnTimeleft()).ThenBy(x => x.FateLevel).ToList();
                            break;
                        case (4, ImGuiSortDirection.Ascending):
                            zoneFates = zoneFates
                                .OrderBy(x =>
                                    x.GetRespawnRequirements(tracker)
                                        .OrderBy(y => !y.Action.Equals("Respawn"))
                                        .ThenByDescending(y => y.Time)
                                        .FirstOrDefault().Time)
                                .ToList();
                            break;
                        case (4, ImGuiSortDirection.Descending):
                            zoneFates = zoneFates
                                .OrderByDescending(x =>
                                    x.GetRespawnRequirements(tracker)
                                        .OrderBy(y => !y.Action.Equals("Respawn"))
                                        .ThenByDescending(y => y.Time)
                                        .FirstOrDefault().Time)
                                .ToList();
                            break;
                    }
                }
            }

            foreach (var fate in zoneFates)
            {
                ImGui.TableNextRow(ImGuiTableRowFlags.None, minRowHeight);

                // Fate Level
                ImGui.TableSetColumnIndex(0);
                ImGui.Text(fate.FateLevel.ToString());

                // NM Boss Name
                ImGui.TableNextColumn();
                Loc.TryEurekaName(fate.BossName, out var bossNameText);
                ImGui.Text(bossNameText);
                var bossNameHovered = ImGui.IsItemHovered();
                var bossNameClicked = ImGui.IsItemClicked();

                if (bossNameHovered)
                {
                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));

                    ImGui.BeginTooltip();
                    ImGui.Text(Loc.Format("FATE Name: {0}", fate.FateName));
                    ImGui.Text(Loc.Format("FATE Level: {0}", fate.FateLevel));
                    ImGui.Text(Loc.Text("Element:"));
                    ImGui.SameLine(0.0f, spacing);
                    ImGui.TextColored(new Vector4(0.68f, 0.88f, 0.12f, 1.0f), fate.BossElement.ToFriendlyString());
                    if (fate.SpawnRequiredWeather != EurekaWeather.None)
                    {
                        ImGui.Text(Loc.Text("Weather Required:"));
                        ImGui.SameLine(0.0f, spacing);
                        ImGui.TextColored(PurpleColorText, fate.SpawnRequiredWeather.ToFriendlyString());
                    }

                    ImGui.EndTooltip();

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();
                }

                if (bossNameClicked)
                    Utils.SetFlagMarker(fate, openMap: true);

                // Spawned By
                ImGui.TableNextColumn();
                Loc.TryEurekaName(fate.SpawnedBy, out var spawnedByText);
                ImGui.Text(spawnedByText ?? string.Empty);
                if (ImGui.IsItemHovered())
                {
                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));

                    ImGui.BeginTooltip();
                    ImGui.Text(Loc.Text("Element:"));
                    ImGui.SameLine(0.0f, spacing);
                    ImGui.TextColored(new Vector4(0.68f, 0.88f, 0.12f, 1.0f), fate.SpawnByElement.ToFriendlyString());

                    if (fate.SpawnByRequiredNight)
                        ImGui.Text(Loc.Text("Night Required"));

                    if (fate.SpawnByRequiredWeather != EurekaWeather.None)
                    {
                        ImGui.Text(Loc.Text("Weather Required:"));
                        ImGui.SameLine(0.0f, spacing);
                        ImGui.TextColored(PurpleColorText, fate.SpawnByRequiredWeather.ToFriendlyString());
                    }

                    ImGui.EndTooltip();

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();
                }

                if (ImGui.IsItemClicked())
                    Utils.SetFlagMarker(fate.TerritoryId, fate.MapId,
                        new Vector2(fate.SpawnByPosition.X, fate.SpawnByPosition.Y), openMap: true, drawCircle: true);

                // Triggering
                ImGui.TableNextColumn();
                var activeTriggers = EurekaHelper.Plugin.CookieBoxTracker.GetActiveTriggers(fate.BossName);
                if (activeTriggers.Count > 0)
                {
                    ImGui.TextColored(new Vector4(1.0f, 0.65f, 0.0f, 1.0f), Loc.Format("{0} people", activeTriggers.Count));
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        foreach (var trigger in activeTriggers)
                        {
                            var timeLeft = TimeSpan.FromSeconds(trigger.PullSecondsLeft).ToString(@"mm\:ss");
                            ImGui.Text(Loc.Format("{0} - Pull time left: {1}", trigger.ReporterName, timeLeft));
                        }
                        ImGui.EndTooltip();
                    }
                }
                else if (!fate.IsPopped())
                {
                    // Not spawned yet - show how many people are grinding the precondition kills
                    // toward its spawn instead (site's own "即將可觸發" panel concept).
                    var triggeringCount = EurekaHelper.Plugin.CookieBoxTracker.GetTriggeringCount(fate.BossName);
                    if (triggeringCount > 0)
                    {
                        ImGui.TextColored(new Vector4(0.4f, 0.7f, 1.0f, 1.0f), Loc.Format("{0} triggering", triggeringCount));
                        Utils.SetTooltip(Loc.Text("Number of people currently grinding the precondition kills toward this NM's spawn, per the community tracker."));
                    }
                }

                // Popped At
                ImGui.TableNextColumn();
                if (fate.IsPopped())
                {
                    Utils.RightAlignTextInColumn(fate.GetPoppedTime().ToString("HH:mm"), RedColorText);
                    if (Connection.CanModify())
                    {
                        if (ImGui.IsItemClicked())
                        {
                            IsEditing = false;
                            ImGui.OpenPopup($"EditPopTime##{fate.TrackerId}");
                        }
                    }

                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
                    if (TcUi.Hovered())
                        TcUi.Tooltip(Loc.Format("Popped on {0} local time", fate.GetPoppedTime()));
                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();

                    ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                    ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
                    if (ImGui.BeginPopup($"EditPopTime##{fate.TrackerId}"))
                    {
                        if (!IsEditing)
                        {
                            var timeDiff = DateTime.Now - fate.GetPoppedTime();
                            TimeAgoHours = timeDiff.Hours.ToString();
                            TimeAgoMinutes = timeDiff.Minutes.ToString();

                            IsEditing = true;
                        }

                        unsafe
                        {
                            ImGui.Text(Loc.Text("- TIME AGO -"));
                            Loc.TryEurekaName(fate.BossName, out var popupBossName);
                            ImGui.Text(Loc.Format("NM: {0}", popupBossName));

                            var width = ImGui.CalcTextSize("TIME").X;
                            ImGui.SetNextItemWidth(width);
                            ImGui.InputText($"{Loc.Text("hr")}##{fate.TrackerId}", ref TimeAgoHours, 1,
                                ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.CallbackCharFilter,
                                IntegerCheck);
                            ImGui.SameLine();
                            ImGui.SetNextItemWidth(width);
                            ImGui.InputText($"{Loc.Text("min")}##{fate.TrackerId}", ref TimeAgoMinutes, 2,
                                ImGuiInputTextFlags.CharsDecimal | ImGuiInputTextFlags.CallbackCharFilter,
                                IntegerCheck);
                        }

                        if (string.IsNullOrWhiteSpace(TimeAgoHours))
                            TimeAgoHours = "0";
                        if (string.IsNullOrWhiteSpace(TimeAgoMinutes))
                            TimeAgoMinutes = "0";

                        var ts = new TimeSpan(int.Parse(TimeAgoHours), int.Parse(TimeAgoMinutes), 0);
                        ImGui.Text(
                            Loc.Format("{0} {1} {2} {3} ago", ts.Hours, Loc.Text(ts.Hours > 1 ? "hours" : "hour"), ts.Minutes, Loc.Text(ts.Minutes > 1 ? "minutes" : "minute")));
                        if (ImGui.Button($"{Loc.Text("Set")}##{fate.TrackerId}", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                        {
                            var editedPopTime = new DateTimeOffset(DateTime.Now - ts).ToUnixTimeMilliseconds();
                            var conn = Connection;
                            var trackerId = fate.TrackerId;
                            EurekaHelper.RunInBackground("修改觸發時間", () => conn.SetPopTime((ushort)trackerId, editedPopTime));
                            ImGui.CloseCurrentPopup();
                        }

                        ImGui.EndPopup();
                    }

                    ImGui.PopStyleVar();
                    ImGui.PopStyleColor();
                }

                // Respawn In:
                ImGui.TableNextColumn();
                var respawnRequirementsUnformatted = fate.GetRespawnRequirements(tracker);

                var respawnRequirements = respawnRequirementsUnformatted.Select(requirement =>
                    (requirement.Action,
                        Time: requirement.Time.ToString(
                            requirement.Time.Hours > 0 ? "hh'h 'mm'm 'ss's'" : "mm'm 'ss's'"))).ToArray();

                if (respawnRequirements.Length == 0)
                {
                    var readyWindowRemaining = fate.GetReadyWindowRemaining(tracker);
                    if (readyWindowRemaining.HasValue)
                    {
                        var remainingText = readyWindowRemaining.Value.ToString(
                            readyWindowRemaining.Value.Hours > 0 ? "hh'h 'mm'm 'ss's'" : "mm'm 'ss's'");
                        Utils.RightAlignTextInColumn($"{Loc.Text("Ready")} ({remainingText})", GreenColorText);
                    }
                    else
                    {
                        Utils.RightAlignTextInColumn(Loc.Text("Ready"), GreenColorText);
                    }
                }
                else
                {
                    Vector4 colorText;
                    if (respawnRequirements[0].Action.Equals("Respawn"))
                    {
                        if (respawnRequirements[0].Action.Equals("Respawn") && respawnRequirements.Length > 1)
                        {
                            colorText = PurpleColorText;
                        }
                        else
                        {
                            colorText = RedColorText;
                        }
                    }
                    else
                    {
                        colorText = OrangeColorText;
                    }

                    Utils.RightAlignTextInColumn(respawnRequirements[0].Time, colorText);
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, 1f);
                        ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));

                        ImGui.BeginTooltip();
                        foreach (var (action, time) in respawnRequirements)
                        {
                            if (action == "Respawn")
                            {
                                ImGui.Text(Loc.Format("{0} in: {1}", Loc.Text(action), time));
                            }
                            else if (action == "Night")
                            {
                                ImGui.Text(Loc.Format("{0} in: {1}", Loc.Text(action), time));
                            }
                            else
                            {
                                ImGui.TextColored(GreenColorText, action);
                                ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                                ImGui.Text(Loc.Format("in: {0}", time));
                            }
                        }

                        if (colorText == PurpleColorText)
                        {
                            ImGui.TextColored(PurpleColorText, Loc.Text("Note:"));
                            ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                            ImGui.Text(Loc.Text("Respawn time may be wrong due to other conditions"));
                        }

                        ImGui.EndTooltip();

                        ImGui.PopStyleVar();
                        ImGui.PopStyleColor();
                    }
                }

                // Reset All
                ImGui.TableNextColumn();
                ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0.0f, 0.0f));
                if (fate.IsPopped())
                {
                    if (Connection.CanModify())
                    {
                        ImGui.PushStyleColor(ImGuiCol.Button, RedColor);
                        if (ImGui.Button($"{Loc.Text("RESET")}##{fate.TrackerId}", new Vector2(ImGui.GetColumnWidth(), 0.0f)))
                        {
                            // 使用者明確按重設：社群那欄也一起清，否則畫面仍顯示社群時間、按鈕不會變回 POP。
                            fate.ResetCommunityKill();
                            var conn = Connection;
                            var trackerId = fate.TrackerId;
                            EurekaHelper.RunInBackground("RESET", () => conn.Reset((ushort)trackerId));
                        }

                        ImGui.PopStyleColor();
                    }
                    else
                    {
                        ImGui.BeginDisabled();
                        ImGui.Button(Loc.Text("RESET"), new Vector2(ImGui.GetColumnWidth(), 0.0f));
                        ImGui.EndDisabled();
                    }
                }
                else
                {
                    if (Connection.CanModify())
                    {
                        ImGui.PushStyleColor(ImGuiCol.Button, BlueColor);
                        if (ImGui.Button($"{Loc.Text("POP")}##{fate.TrackerId}", new Vector2(ImGui.GetColumnWidth(), 0.0f)))
                        {
                            var conn = Connection;
                            var trackerId = fate.TrackerId;
                            var popTime = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                            EurekaHelper.RunInBackground("POP", () => conn.SetPopTime((ushort)trackerId, popTime));
                        }

                        ImGui.PopStyleColor();
                    }
                    else
                    {
                        ImGui.BeginDisabled();
                        ImGui.Button(Loc.Text("POP"), new Vector2(ImGui.GetColumnWidth(), 0.0f));
                        ImGui.EndDisabled();
                    }
                }

                ImGui.PopStyleVar();
            }
        }

        // GetEurekaTracker 每次都 new 整份 FATE 清單並查 LGB；兔子 FATE 只用座標，換區才重建。只在框架執行緒（Draw）用。
        private ushort _bunnyFatesTerritory;
        private List<EurekaFate> _bunnyFates = new();

        private List<EurekaFate> GetBunnyFates(ushort territoryId)
        {
            if (territoryId != _bunnyFatesTerritory)
            {
                _bunnyFates = Utils.GetEurekaTracker(territoryId).GetFates().Where(f => f.IsBunnyFate).ToList();
                _bunnyFatesTerritory = territoryId;
            }

            return _bunnyFates;
        }

        public static uint DefaultIcon = 60474;
        public static void ResetDefaultIcon() => DefaultIcon = 60474;

        public void DrawElementalTab()
        {
            ImGui.Columns(2);

            var save = false;

            save |= ImGui.Checkbox(Loc.Text("Display Elemental"), ref EurekaHelper.Config.DisplayElemental);
            Utils.SetTooltip(Loc.Text("Displays in chat whenever an Elemental appears near the player"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Display Elemental Toast"), ref EurekaHelper.Config.DisplayElementalToast);
            Utils.SetTooltip(Loc.Text("Displays a toast whenever an Elemental appears near the player"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Crowdsource Locations"), ref EurekaHelper.Config.ElementalCrowdsource);
            Utils.SetTooltip(Loc.Text("Assist to crowdsource for Elemental locations"));
            ImGui.NextColumn();

            ImGui.SetNextItemWidth(UiScale.Px(140f));
            var enumNames = Loc.EnumNames<PayloadOptions>();
            var enumValues = Enum.GetValues<PayloadOptions>();
            var enumCurrent = Array.IndexOf(enumValues, EurekaHelper.Config.ElementalPayloadOptions);
            if (ImGui.Combo(Loc.Text("Payload Options"), ref enumCurrent, enumNames, enumNames.Length))
            {
                EurekaHelper.Config.ElementalPayloadOptions = enumValues[enumCurrent];
                save = true;
            }

            Utils.SetTooltip(
                Loc.Text("Sets what the clickable payload does.\nThis also affects the Shout/Copy column in the table.\n" +
                "For example: Setting it to \'ShoutToChat\' will send the Elemental to current chat when you click the button."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Auto Mark Elementals"), ref EurekaHelper.Config.ElementalAutoMark);
            Utils.SetTooltip(Loc.Text("Auto mark Elementals (only new Elementals) on map as you find them.\n" +
                             "Due to some limitations, the map will always open when you find an Elemental with this configuration enabled."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Always Clear Elementals"), ref EurekaHelper.Config.ElementalAlwaysClear);
            Utils.SetTooltip(Loc.Text("Always clear the Elemental list whenever you join a Eureka zone"));
            ImGui.NextColumn();

            ImGui.Columns(1);

            if (save)
                EurekaHelper.Config.Save();

            ImGui.Separator();

            if (ImGui.Button(Loc.Text("Add Known Elemental Map Markers")))
            {
                var territoryType = DalamudApi.ClientState.TerritoryType;
                if (Utils.IsPlayerInEurekaZone(territoryType))
                {
                    var knownLocations = ElementalManager.GetKnownLocations(territoryType);
                    foreach (var location in knownLocations)
                    {
                        // 61502 - X
                        // 63922 - MOOGLE
                        Utils.AddMapMarker(territoryType, location, 63922, true);
                    }
                }
                else
                {
                    EurekaHelper.PrintMessage(Loc.Text("You must be in one of the Eureka zone to use this."));
                }
            }

            Utils.SetTooltip(Loc.Text("Adds a marker to known Elemental positions on the current map and minimap.\n" +
                             "Help contribute to the known locations by providing the developer the necessary information"));
            ImGui.SameLine();

            if (ImGui.Button(Loc.Text("Clear All Elementals")))
            {
                Plugin.ElementalManager.Elementals.Clear();
                ResetDefaultIcon();
            }

            ImGui.SameLine();

            if (ImGui.Button(Loc.Text("Clear All Map Markers")))
            {
                Utils.ClearMapMarker();
                ResetDefaultIcon();
            }

            ImGui.PushStyleColor(ImGuiCol.Border, ImGui.GetColorU32(ImGuiCol.TabActive));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0.0f, 0.0f));
            ImGui.BeginChild("ElementalsChild",
                new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetContentRegionAvail().Y), true);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();

            if (ImGui.BeginTable("ElementalsTable", 6,
                    ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                    ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings))
            {
                ImGui.TableSetupColumn(Loc.Text("Elemental"));
                ImGui.TableSetupColumn(Loc.Text("Location"));
                ImGui.TableSetupColumn(Loc.Text("Last Seen"));
                ImGui.TableSetupColumn(Loc.Text("S/C"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Mark"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableSetupColumn(Loc.Text("Delete"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableHeadersRow();

                for (int i = Plugin.ElementalManager.Elementals.Count - 1; i >= 0; i--)
                {
                    var elemental = Plugin.ElementalManager.Elementals[i];

                    ImGui.TableNextColumn();
                    ImGui.Text(elemental.Name);

                    ImGui.TableNextColumn();
                    ImGui.Text($"X: {elemental.Position.X:0.0}, Y: {elemental.Position.Y:0.0}");
                    if (ImGui.IsItemClicked())
                        Utils.SetFlagMarker(elemental.TerritoryId, elemental.MapId, elemental.Position, openMap: true);

                    ImGui.TableNextColumn();
                    var dateTime = EorzeaTime.Zero.AddSeconds(elemental.LastSeen).ToLocalTime();
                    ImGui.Text(dateTime.ToString());

                    ImGui.TableNextColumn();
                    if (ImGui.Button(
                            $"{(EurekaHelper.Config.ElementalPayloadOptions == PayloadOptions.CopyToClipboard ? $"C##{elemental.ObjectId}" : $"S##{elemental.ObjectId}")}"))
                    {
                        Utils.SetFlagMarker(elemental.TerritoryId, elemental.MapId, elemental.Position);
                        switch (EurekaHelper.Config.ElementalPayloadOptions)
                        {
                            case PayloadOptions.CopyToClipboard:
                                Utils.CopyToClipboard($"{elemental.Name} <flag>");
                                break;

                            default:
                            case PayloadOptions.ShoutToChat:
                                Utils.SendMessage($"/sh {elemental.Name} <flag>");
                                break;
                        }
                    }

                    ImGui.TableNextColumn();
                    if (ImGuiComponents.IconButton($"Elemental{elemental.ObjectId}", FontAwesomeIcon.MapMarked))
                    {
                        Utils.AddMapMarker(elemental.TerritoryId, elemental.RawPosition, DefaultIcon, true);
                        DefaultIcon++;

                        if (DefaultIcon > 60476)
                            ResetDefaultIcon();
                    }

                    ImGui.TableNextColumn();
                    if (ImGuiComponents.IconButton($"Elemental{elemental.ObjectId}", FontAwesomeIcon.Trash))
                        Plugin.ElementalManager.Elementals.RemoveAt(i);
                }

                ImGui.EndTable();
            }

            ImGui.EndChild();
        }

        private void DrawTreasureHuntTab()
        {
            var manager = Plugin.TreasureHuntManager;

            ImGui.AlignTextToFramePadding();
            if (TcUi.InfoMarker(sameLine: false))
                TcUi.Tooltip(Loc.Text("Collects the direction hints from using a Lucky Carrot after the Fortune's Rabbit event, and estimates the treasure's location. The estimated range is drawn in-game via Splatoon."));
            ImGui.SameLine();

            if (ImGui.Button(Loc.Text("Clear")))
                manager.Clear();

            ImGui.SameLine();
            if (manager.IsSplatoonReady)
            {
                ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Text("Splatoon: Connected"));
            }
            else
            {
                ImGui.TextColored(ImGuiColors.DalamudRed, Loc.Text("Splatoon: Not Connected (range circle won't be drawn - map flag still works)"));
                ImGui.SameLine();
                if (ImGui.Button(Loc.Text("Retry")))
                    manager.RetryConnection();
            }

            var autoMoveFlag = EurekaHelper.Config.TreasureHuntAutoMoveFlag;
            if (ImGui.Checkbox(Loc.Text("Auto-move to flag (requires vnavmesh)"), ref autoMoveFlag))
            {
                EurekaHelper.Config.TreasureHuntAutoMoveFlag = autoMoveFlag;
                EurekaHelper.Config.Save();
            }

            ImGui.SameLine();
            if (ImGui.Button(Loc.Text("Manual Trigger")))
                manager.ManualMoveToFlag("手動（尋寶分頁「手動觸發」按鈕）");
            Utils.SetTooltip(Loc.Text("Manually sends the vnavmesh move-to-flag command right now, without waiting for a new hint."));

            var showOnMappy = EurekaHelper.Config.TreasureHuntShowOnMappy;
            if (ImGui.Checkbox(Loc.Text("Show treasure spots on Mappy"), ref showOnMappy))
            {
                EurekaHelper.Config.TreasureHuntShowOnMappy = showOnMappy;
                EurekaHelper.Config.Save();
            }
            Utils.SetTooltip(Loc.Text("While a magic pot treasure hunt is running, the treasure spots that still fit every hint are drawn on the Mappy map: dim ring = possible, solid dot = confirmed. They are removed when you dig the treasure up, press Clear, change area or log out. Does nothing if Mappy isn't installed (or is too old to have overlays)."));

            if (showOnMappy)
            {
                ImGui.SameLine();
                DrawMappyStatus(manager.MappyStatus);
            }

            if (Utils.IsPlayerInEurekaZone(DalamudApi.ClientState.TerritoryType))
            {
                var bunnyFates = GetBunnyFates(DalamudApi.ClientState.TerritoryType);
                foreach (var bunnyFate in bunnyFates)
                {
                    if (ImGui.Button($"{Loc.Text("Flag Fortune's Rabbit")}##{bunnyFate.FateId}"))
                        Utils.SetFlagMarker(bunnyFate, openMap: true);
                    ImGui.SameLine();
                }

                if (bunnyFates.Count > 0)
                    ImGui.NewLine();
            }

            ImGui.Separator();

            var territoryType = DalamudApi.DataManager.GetExcelSheet<TerritoryType>()!.GetRowOrDefault(DalamudApi.ClientState.TerritoryType);

            if (manager.EstimatedPosition is { } estimate && territoryType != null)
            {
                var mapPos = MapUtil.WorldToMap(estimate, territoryType.Value.Map.Value);
                ImGui.TextColored(ImGuiColors.DalamudYellow, Loc.Text("Estimated Location"));
                ImGui.SameLine();
                ImGui.Text($"X: {mapPos.X:0.0}, Y: {mapPos.Y:0.0}");
                if (ImGui.IsItemClicked())
                    Utils.SetFlagMarker((ushort)territoryType.Value.RowId, (ushort)territoryType.Value.Map.RowId, mapPos, openMap: true);
                Utils.SetTooltip(Loc.Text("Click to place a map flag here."));

                ImGui.SameLine();
                if (ImGui.Button(Loc.Text("Set Map Flag")))
                    Utils.SetFlagMarker((ushort)territoryType.Value.RowId, (ushort)territoryType.Value.Map.RowId, mapPos, openMap: true);

                if (manager.IsUsingHistoricalPosition)
                {
                    ImGui.SameLine();
                    ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Text("(from history)"));
                    Utils.SetTooltip(Loc.Text("This suggestion is a past confirmed dig site, not just a bearing estimate."));
                }
                else
                {
                    // 「X: 12.3, Y: 45.6」看起來精確到小數點，但它可能是一個誤差好幾百碼的
                    // 幾何推算 —— 誤差本身必須跟座標一起出現在列上，不能只放 tooltip，否則
                    // 玩家會把粗略推算當成確定位置。
                    ImGui.SameLine();
                    if (manager.EstimateUncertainty is { } uncertainty)
                    {
                        ImGui.TextDisabled(Loc.Format("+/- {0:0}y", uncertainty));
                        Utils.SetTooltip(Loc.Text("How wide the current distance tier is. Collect more hints (use another Lucky Carrot) to narrow it down."));
                    }
                    else
                    {
                        ImGui.TextColored(ImGuiColors.DalamudOrange, Loc.Text("+/- ? (no upper bound)"));
                        Utils.SetTooltip(Loc.Text("The latest hint's distance tier has no known upper limit, so the distance really is unknown - the treasure could be much further than the drawn lines suggest. Only the direction is meaningful right now."));
                    }
                }

                ImGui.SameLine();
                ImGui.TextDisabled(Loc.Format("({0} hint(s))", manager.Hints.Count));
            }
            else
            {
                ImGui.TextDisabled(Loc.Text("No treasure hints collected yet."));
            }

            if (manager.HasCandidateTable)
                DrawPotCandidateRows(manager, territoryType);

            ImGui.Spacing();

            if (ImGui.BeginTable("TreasureHintsTable", 4,
                    ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                    ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings,
                    new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 4)))
            {
                ImGui.TableSetupColumn(Loc.Text("Time"));
                ImGui.TableSetupColumn(Loc.Text("Direction"));
                ImGui.TableSetupColumn(Loc.Text("Distance Tier"));
                ImGui.TableSetupColumn(Loc.Text("Location"));
                ImGui.TableHeadersRow();

                for (int i = manager.Hints.Count - 1; i >= 0; i--)
                {
                    var hint = manager.Hints[i];

                    ImGui.TableNextColumn();
                    ImGui.Text(hint.Timestamp.ToString("HH:mm:ss"));

                    ImGui.TableNextColumn();
                    ImGui.Text(hint.DirectionText);

                    ImGui.TableNextColumn();
                    ImGui.Text(hint.TierText);

                    ImGui.TableNextColumn();
                    if (territoryType != null)
                    {
                        var mapPos = MapUtil.WorldToMap(new Vector2(hint.Origin.X, hint.Origin.Z), territoryType.Value.Map.Value);
                        ImGui.Text($"X: {mapPos.X:0.0}, Y: {mapPos.Y:0.0}");
                    }
                }

                ImGui.EndTable();
            }

            ImGui.Spacing();
            ImGui.Separator();

            ImGui.Text(Loc.Text("Found History"));
            ImGui.SameLine();
            if (ImGui.Button(Loc.Text("Clear History")))
                manager.ClearHistory();
            Utils.SetTooltip(Loc.Text("Records the coordinates every time you find the treasure, so you can compare them against the hints later to calibrate the distance-tier estimates."));

            if (ImGui.BeginTable("TreasureHistoryTable", 4,
                    ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                    ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings,
                    new Vector2(0, UiScale.Px(150))))
            {
                ImGui.TableSetupColumn(Loc.Text("Time"));
                ImGui.TableSetupColumn(Loc.Text("Location"));
                ImGui.TableSetupColumn(Loc.Text("Hints"));
                ImGui.TableSetupColumn(Loc.Text("Actions"), ImGuiTableColumnFlags.WidthFixed);
                ImGui.TableHeadersRow();

                for (int i = manager.History.Count - 1; i >= 0; i--)
                {
                    var record = manager.History[i];

                    ImGui.TableNextColumn();
                    ImGui.Text(record.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"));

                    ImGui.TableNextColumn();
                    var recordTerritoryType = DalamudApi.DataManager.GetExcelSheet<TerritoryType>()!.GetRowOrDefault(record.TerritoryId);
                    if (recordTerritoryType != null)
                    {
                        var mapPos = MapUtil.WorldToMap(new Vector2(record.FoundPosition.X, record.FoundPosition.Z), recordTerritoryType.Value.Map.Value);
                        ImGui.Text($"X: {mapPos.X:0.0}, Y: {mapPos.Y:0.0}");
                        if (ImGui.IsItemClicked())
                            Utils.SetFlagMarker(record.TerritoryId, (ushort)recordTerritoryType.Value.Map.RowId, mapPos, openMap: true);
                        Utils.SetTooltip(Loc.Text("Click to set a flag marker"));
                    }

                    ImGui.TableNextColumn();
                    ImGui.Text(record.Hints.Count.ToString());

                    ImGui.TableNextColumn();
                    if (ImGui.Button($"{Loc.Text("Reposition")}##{i}"))
                    {
                        var player = DalamudApi.ObjectTable.LocalPlayer;
                        if (player != null)
                            manager.RepositionHistoryRecord(record, player.Position);
                    }
                    Utils.SetTooltip(Loc.Text("Overwrites this record's location with where you're currently standing."));

                    ImGui.SameLine();
                    if (ImGui.Button($"{Loc.Text("Delete")}##{i}"))
                        manager.DeleteHistoryRecord(record);
                }

                ImGui.EndTable();
            }
        }

        private static void DrawMappyStatus(MappyOverlayStatus status)
        {
            switch (status)
            {
                case MappyOverlayStatus.Connected:
                    ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Text("Mappy: connected"));
                    Utils.SetTooltip(Loc.Text("Mappy responded the last time it was contacted."));
                    break;
                case MappyOverlayStatus.NotFound:
                    ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Text("Mappy: not found"));
                    Utils.SetTooltip(Loc.Text("Mappy isn't installed, isn't loaded, or is too old to have overlays. Retried every 5 seconds while there are treasure spots to show; it connects on its own once Mappy is there."));
                    break;
                default:
                    ImGui.TextDisabled(Loc.Text("Mappy: ?"));
                    Utils.SetTooltip(Loc.Text("Mappy hasn't been looked for yet - that only happens once this round has treasure spots to show."));
                    break;
            }
        }

        // 魔法甕候選點兩列：符合幾個、旗標指向哪裡。還沒有提示時列上顯示「?」而不是 0。
        private static void DrawPotCandidateRows(TreasureHuntManager manager, TerritoryType? territoryType)
        {
            ImGui.Text(Loc.Text("Magic pot treasure spots:"));
            ImGui.SameLine();
            if (manager.Hints.Count == 0)
            {
                ImGui.TextDisabled("?");
                Utils.SetTooltip(Loc.Text("No hints this round yet. After a magic pot F.A.T.E., use the Magical Elixir and the known treasure spots that fit every hint are listed here."));
            }
            else
            {
                var count = manager.MatchingCandidates.Count;
                var countText = Loc.Format("{0} of {1} fit", count, manager.CandidatePoolSize);
                if (count == 0)
                    ImGui.TextColored(ImGuiColors.DalamudOrange, countText);
                else if (count == 1)
                    ImGui.TextColored(ImGuiColors.HealerGreen, countText);
                else
                    ImGui.Text(countText);

                if (ImGui.IsItemHovered())
                    TcUi.Tooltip(PotCandidatePoolTooltip(manager));
            }

            ImGui.Text(Loc.Text("Flag target:"));
            ImGui.SameLine();
            if (manager.FlagCandidate is { } target && territoryType != null)
            {
                var mapPos = MapUtil.WorldToMap(target.Position2D, territoryType.Value.Map.Value);
                ImGui.Text(Loc.Format("Treasure spot X: {0:0.0}, Y: {1:0.0}", mapPos.X, mapPos.Y));
                if (ImGui.IsItemClicked())
                    Utils.SetFlagMarker((ushort)territoryType.Value.RowId, (ushort)territoryType.Value.Map.RowId, mapPos, openMap: true);
                Utils.SetTooltip(Loc.Text("Click to place a map flag here."));

                ImGui.SameLine();
                if (manager.IsFlagCandidateConfirmed)
                {
                    ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Text("(confirmed)"));
                    Utils.SetTooltip(Loc.Text("Either this is the only spot that still fits every hint, or you dug treasure up here before."));
                }
                else
                {
                    ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Text("(possible)"));
                    Utils.SetTooltip(Loc.Text("Several spots still fit; the flag is on the nearest one. Use the Magical Elixir again there - the next hint rules out the rest."));
                }
            }
            else if (manager.IsCandidateFallback)
            {
                ImGui.TextColored(ImGuiColors.DalamudOrange, Loc.Text("no spot fits - fell back to the estimate"));
                Utils.SetTooltip(Loc.Text("None of the known treasure spots fits every hint collected this round, so the flag uses the estimated location above instead (the old behaviour). A misread hint or a spot missing from the table can cause this; Clear and start the round again if it keeps happening."));
            }
            else
            {
                ImGui.TextDisabled("?");
                Utils.SetTooltip(Loc.Text("No hints this round yet."));
            }
        }

        private static string PotCandidatePoolTooltip(TreasureHuntManager manager)
        {
            var legend = Loc.Text("In-game circles: dim = possible, solid = confirmed. The line to your character points at the flag target.");
            if (manager.CandidatePool == PotCandidatePool.SecondChance)
                return Loc.Format("Second treasure: only the {0} remote spots are used this round (after \"can tell where a second treasure is\").", manager.CandidatePoolSize) + "\n" + legend;

            var preferred = manager.PreferredPotFateId switch
            {
                PotTreasureCandidates.NorthPotFateId => Loc.Text("Persistent Pots"),
                PotTreasureCandidates.SouthPotFateId => Loc.Text("Pleading Pots"),
                _ => null,
            };
            var poolText = preferred == null
                ? Loc.Text("Spots from both magic pot F.A.T.E.s are kept: the first hint wasn't used next to either F.A.T.E., so which one you finished is unknown.")
                : Loc.Format("Spots from both magic pot F.A.T.E.s are kept; the first hint was used next to {0}, so its spots are tried first.", preferred);
            return poolText + "\n" + legend;
        }

        // 「隱藏危險」分頁：優雷卡／兵武塔的隱藏陷阱與傳送門，兩態標示（可能有／已確認）。
        // 資料模型與兩態語意抄自 PalacePal，顯示風格抄自 NecroLens —— 見
        // System/HazardManager.cs 的類別註解。
        private void DrawHazardsTab()
        {
            var manager = EurekaHelper.Plugin.HazardManager;
            if (manager == null)
            {
                Utils.CenterText(Loc.Text("Hazard marking is turned off."));
                return;
            }

            if (TcUi.InfoMarker(sameLine: false))
            {
                using var tip = TcUi.BeginTooltip();
                ImGui.TextUnformatted(Loc.Text("Marks hidden traps and portals in Eureka / the Baldesion Arsenal in two states: \"possible\" (found here on an earlier visit, not visible right now) and \"confirmed\" (visible right now)."));
                ImGui.Spacing();
                ImGui.TextUnformatted(Loc.Text("This ships with NO built-in locations. Hidden objects have no name in the game's own data, so there is no offline table that says which object is a trap - you classify what you run into below, and only classified objects start accumulating positions."));
            }
            ImGui.SameLine();

            if (manager.IsSplatoonReady)
            {
                ImGui.TextColored(ImGuiColors.HealerGreen, Loc.Text("Splatoon: Connected"));
            }
            else
            {
                ImGui.TextColored(ImGuiColors.DalamudRed, Loc.Text("Splatoon: Not Connected (nothing will be drawn in-game)"));
            }

            // 目前所在地：兵武塔的樓層名是台服 EXD 實查來的（Map 520/521/524/525/526/527），
            // 野外則留空。
            var currentMapId = DalamudApi.ClientState.MapId;
            var floorLabel = HazardManager.GetMapLabel(currentMapId);
            ImGui.Text(Loc.Text("Current area:"));
            ImGui.SameLine();
            if (!string.IsNullOrEmpty(floorLabel))
                ImGui.TextColored(ImGuiColors.DalamudYellow, floorLabel);
            else
                ImGui.Text(Loc.Format("Map {0}", currentMapId));

            // 列上直接顯示兩態計數。⚠️ 沒有任何分類時要顯示「尚未分類」而不是「0 / 0」——
            // 把「還不知道」畫成 0 會讓玩家以為「這張圖已經確認沒有陷阱」。
            var anyClassified = manager.GetCatalogue().Keys.Any(id => manager.GetClassification(id) is HazardKind.Trap or HazardKind.Portal);
            ImGui.Text(Loc.Text("This map:"));
            ImGui.SameLine();
            if (!anyClassified)
            {
                ImGui.TextDisabled(Loc.Text("nothing classified yet - unknown, not \"none\""));
                Utils.SetTooltip(Loc.Text("Until you classify at least one object as a trap or portal, this plugin has no idea whether this map has any. That is different from knowing there are none."));
            }
            else
            {
                var (confirmed, possible) = manager.GetCurrentMapCounts();
                ImGui.TextColored(ImGuiColors.DalamudRed, Loc.Format("{0} confirmed", confirmed));
                ImGui.SameLine();
                ImGui.TextColored(ImGuiColors.DalamudGrey, Loc.Format("/ {0} possible", possible));
                Utils.SetTooltip(Loc.Text("\"Confirmed\" = visible in the object table right now (drawn solid). \"Possible\" = recorded on an earlier visit but not visible right now (drawn dim)."));
            }

            ImGui.Separator();

            if (ImGui.CollapsingHeader(Loc.Text("Discovered objects (classify here)"), ImGuiTreeNodeFlags.DefaultOpen))
            {
                var catalogue = manager.GetCatalogue().OrderBy(x => x.Key).ToList();
                if (catalogue.Count == 0)
                {
                    ImGui.TextDisabled(Loc.Text("Nothing discovered yet - walk around Eureka with this enabled."));
                }
                else if (ImGui.BeginTable("HazardCatalogueTable", 4,
                             ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                             ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings,
                             new Vector2(0, UiScale.Px(220))))
                {
                    ImGui.TableSetupColumn(Loc.Text("Data ID"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Name"));
                    ImGui.TableSetupColumn(Loc.Text("First Seen"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Classification"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableHeadersRow();

                    var kindNames = Loc.EnumNames<HazardKind>();

                    foreach (var (dataId, entry) in catalogue)
                    {
                        ImGui.TableNextColumn();
                        ImGui.Text(dataId.ToString());

                        ImGui.TableNextColumn();
                        // 隱藏物件在遊戲資料裡本來就沒有名字 —— 顯示成灰字「(無名稱)」而不是
                        // 空白，空白看起來像抓取失敗。
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            ImGui.TextDisabled(Loc.Text("(no name)"));
                            Utils.SetTooltip(Loc.Text("Hidden objects genuinely have no name in the game data - this is expected, not a read failure."));
                        }
                        else
                        {
                            ImGui.Text(entry.Name);
                        }

                        ImGui.TableNextColumn();
                        var seenFloor = HazardManager.GetMapLabel(entry.FirstSeenMapId);
                        ImGui.Text(!string.IsNullOrEmpty(seenFloor)
                            ? seenFloor
                            : Loc.Format("Map {0}", entry.FirstSeenMapId));

                        ImGui.TableNextColumn();
                        var kind = manager.GetClassification(dataId);
                        var kindIndex = (int)kind;
                        ImGui.SetNextItemWidth(UiScale.Px(120f));
                        if (ImGui.Combo($"##HazardKind{dataId}", ref kindIndex, kindNames, kindNames.Length))
                            manager.SetClassification(dataId, (HazardKind)kindIndex);
                    }

                    ImGui.EndTable();
                }

                if (ImGui.Button(Loc.Text("Clear discovered list")))
                    manager.ClearCatalogue();
                Utils.SetTooltip(Loc.Text("Only clears the discovery list; your classifications and recorded positions are kept."));
                if (TcUi.InfoMarker())
                    TcUi.Tooltip(Loc.Text("Every event object seen in Eureka this session, one row per Data ID. Set the ones that turned out to be traps or portals; everything else can stay unclassified."));
            }

            ImGui.Separator();

            if (ImGui.CollapsingHeader(Loc.Text("Recorded positions"), ImGuiTreeNodeFlags.DefaultOpen))
            {
                var sightings = manager.GetSightings();
                ImGui.Text(Loc.Format("{0} recorded position(s).", sightings.Count));
                ImGui.SameLine();
                if (ImGui.Button(Loc.Text("Clear positions")))
                    manager.ClearSightings();

                if (ImGui.BeginTable("HazardSightingsTable", 5,
                        ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersV |
                        ImGuiTableFlags.NoBordersInBody | ImGuiTableFlags.ScrollY | ImGuiTableFlags.NoSavedSettings,
                        new Vector2(0, UiScale.Px(200))))
                {
                    ImGui.TableSetupColumn(Loc.Text("Area"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Type"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Location"));
                    ImGui.TableSetupColumn(Loc.Text("Seen"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableSetupColumn(Loc.Text("Actions"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableHeadersRow();

                    for (var i = sightings.Count - 1; i >= 0; i--)
                    {
                        var sighting = sightings[i];

                        ImGui.TableNextColumn();
                        var floor = HazardManager.GetMapLabel(sighting.MapId);
                        ImGui.Text(!string.IsNullOrEmpty(floor) ? floor : Loc.Format("Map {0}", sighting.MapId));

                        ImGui.TableNextColumn();
                        ImGui.Text(Loc.Enum(manager.GetClassification(sighting.DataId)));

                        ImGui.TableNextColumn();
                        var mapRow = DalamudApi.DataManager.GetExcelSheet<Map>()!.GetRowOrDefault(sighting.MapId);
                        if (mapRow != null)
                        {
                            var mapPos = MapUtil.WorldToMap(new Vector2(sighting.Position.X, sighting.Position.Z), mapRow.Value);
                            ImGui.Text($"X: {mapPos.X:0.0}, Y: {mapPos.Y:0.0}");
                            if (ImGui.IsItemClicked())
                                Utils.SetFlagMarker(sighting.TerritoryId, (ushort)sighting.MapId, mapPos, openMap: true);
                            Utils.SetTooltip(Loc.Text("Click to set a flag marker"));
                        }
                        else
                        {
                            ImGui.TextDisabled("?");
                        }

                        ImGui.TableNextColumn();
                        ImGui.Text(sighting.TimesSeen.ToString());
                        if (TcUi.Hovered())
                            TcUi.Tooltip(Loc.Format("First seen {0}, last seen {1}",
                                sighting.FirstSeen.ToString("yyyy-MM-dd HH:mm"),
                                sighting.LastSeen.ToString("yyyy-MM-dd HH:mm")));

                        ImGui.TableNextColumn();
                        if (ImGui.Button($"{Loc.Text("Delete")}##HazardSighting{i}"))
                            manager.DeleteSighting(sighting);
                    }

                    ImGui.EndTable();
                }
            }

            ImGui.Separator();
            ImGui.TextDisabled(Loc.Text("Data file:"));
            ImGui.SameLine();
            ImGui.TextWrapped(manager.GetDataPath());
        }

        static string CustomMessages = string.Join("\n", EurekaHelper.Config.CustomMessages);

        public static void DrawSettingsTab()
        {
            ImGui.Columns(2, "settings", true);

            var save = false;
            var useChatSoundEffect = EurekaHelper.Config.GlobalUseChatSoundEffect;

            save |= ImGui.Checkbox(Loc.Text("Display NM Pop"), ref EurekaHelper.Config.DisplayFatePop);
            Utils.SetTooltip(Loc.Text("Displays the NM that popped in chat"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Enable NM pop sound"), ref EurekaHelper.Config.PlayPopSound);
            Utils.SetTooltip(Loc.Text("A sound que will be played whenever an NM pops."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Display fate progress"), ref EurekaHelper.Config.DisplayFateProgress);
            Utils.SetTooltip(Loc.Text("Prints the NM progress in chat"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Enable bunny fates"), ref EurekaHelper.Config.DisplayBunnyFates);
            Utils.SetTooltip(Loc.Text("Enable display for bunny fates"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Display Toast"), ref EurekaHelper.Config.DisplayToastPop);
            Utils.SetTooltip(Loc.Text("Displays a toast whenever an NM pops"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Auto pop fate"), ref EurekaHelper.Config.AutoPopFate);
            Utils.SetTooltip(Loc.Text("When connected to a tracker with its password, automatically sends NM pop times to ffxiv-eureka.com (a third-party website) the moment you see an NM FATE start.\nEveryone viewing that tracker can see them.\nPop times from the community tracker are controlled by \"Forward community tracker pop times\".\n\nOff: no pop time you see is sent unless you press \"POP\" or \"Set\" yourself."));
            ImGui.NextColumn();

            var forwardCommunityPops = EurekaHelper.Config.ForwardCommunityPops();
            if (ImGui.Checkbox(Loc.Text("Forward community tracker pop times"), ref forwardCommunityPops))
            {
                EurekaHelper.Config.ForwardCommunityPopsToTracker = forwardCommunityPops;
                save = true;
            }
            Utils.SetTooltip(Loc.Text("When connected to a tracker with its password, NM pop times picked up from the community tracker (CooKieBox) are also sent to ffxiv-eureka.com (a third-party website).\nEveryone viewing that tracker can see them.\n\nOff: community pop times only update your local times.\nUntil you change this yourself, it follows \"Auto pop fate\"."));
            ImGui.NextColumn();

            ImGui.SetNextItemWidth(UiScale.Px(140f));
            if (useChatSoundEffect)
            {
                var soundEffect = EurekaHelper.Config.NMChatSoundEffect;
                if (Utils.EnumSelector(Loc.Text("NM Sound Effect"), Loc.Text("Chat Sound Effect to be played when an NM pops."),
                        ref soundEffect))
                {
                    save = true;
                    EurekaHelper.Config.NMChatSoundEffect = soundEffect;
                    SoundManager.PlayNMSoundEffect();
                }
            }
            else
            {
                var nmSoundEffect = EurekaHelper.Config.NMSoundEffect;
                if (Utils.EnumSelector(Loc.Text("NM Sound Effect"), Loc.Text("Sound Effect to be played when an NM pops."),
                        ref nmSoundEffect))
                {
                    save = true;
                    EurekaHelper.Config.NMSoundEffect = nmSoundEffect;
                    SoundManager.PlayNMSoundEffect();
                }
            }

            ImGui.NextColumn();

            ImGui.SetNextItemWidth(UiScale.Px(140f));
            if (useChatSoundEffect)
            {
                var soundEffect = EurekaHelper.Config.BunnyChatSoundEffect;
                if (Utils.EnumSelector(Loc.Text("Bunny Sound Effect"), Loc.Text("Sound Effect to be played when bunny spawns."),
                        ref soundEffect))
                {
                    save = true;
                    EurekaHelper.Config.BunnyChatSoundEffect = soundEffect;
                    SoundManager.PlayBunnySoundEffect();
                }
            }
            else
            {
                var soundEffect = EurekaHelper.Config.BunnySoundEffect;
                if (Utils.EnumSelector(Loc.Text("Bunny Sound Effect"), Loc.Text("Sound Effect to be played when bunny spawns."),
                        ref soundEffect))
                {
                    save = true;
                    EurekaHelper.Config.BunnySoundEffect = soundEffect;
                    SoundManager.PlayBunnySoundEffect();
                }
            }

            ImGui.NextColumn();

            ImGui.SetNextItemWidth(UiScale.Px(140f));
            var payloadOption = EurekaHelper.Config.PayloadOptions;
            if (Utils.EnumSelector(Loc.Text("Payload Options"), Loc.Text("Sets what the clickable payload does.\n" +
                                                      "For example: Setting it to \'ShoutToChat\' will shout the pop when you click the button in chat."),
                    ref payloadOption))
            {
                save = true;
                EurekaHelper.Config.PayloadOptions = payloadOption;
            }

            ImGui.NextColumn();

            ImGui.SetNextItemWidth(UiScale.Px(140f));
            var xivChatType = EurekaHelper.Config.ChatChannel;
            if (Utils.EnumSelector(Loc.Text("Chat Channels"),
                    Loc.Text("Set the channel which the plugin messages will display. Default: Echo"),
                    ref xivChatType))
            {
                save = true;
                EurekaHelper.Config.ChatChannel = xivChatType;
            }

            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Randomize Map Coords"), ref EurekaHelper.Config.RandomizeMapCoords);
            Utils.SetTooltip(Loc.Text("Randomizes map coords to range of +- 0.5 (recommended to enable)"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Auto Create Tracker"), ref EurekaHelper.Config.AutoCreateTracker);
            Utils.SetTooltip(Loc.Text("When you enter a different Eureka instance (and no remembered tracker for that same instance can be rejoined), automatically creates a new tracker on ffxiv-eureka.com (a third-party website; it is told which zone the tracker is for) and joins it.\n\nOff: no tracker is created for you. When you move to a different instance, the previous tracker is only left, and a chat message tells you."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Auto Pop fate within range"), ref EurekaHelper.Config.AutoPopFateWithinRange);
            Utils.SetTooltip(Loc.Text("Requires \"Auto pop fate\" to be enabled.\n\n" +
                             "NM fates has an estimated respawn time of 2 hours\n" +
                             "This option will pop fates if it has a cooldown of less than 5 minutes instead of waiting for the normal 2 hour duration"));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Show Level On Tracker"), ref EurekaHelper.Config.ShowLevelInTrackerTable);
            Utils.SetTooltip(Loc.Text("Will show the level of a given NM in the tracker table."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Use Chat Sound Effects"), ref EurekaHelper.Config.GlobalUseChatSoundEffect);
            Utils.SetTooltip(
                Loc.Text("This option can be enabled to use the chat sound effects instead of the other sound effects.\nThis option is active for ALL sound effects and will not overwrite your previous selections, however you will need to reset the sound effects."));
            ImGui.NextColumn();

            if (ImGui.Button(EurekaHelper.Plugin.RelicWindow.IsOpen ? Loc.Text("Close Relic Window") : Loc.Text("Open Relic Window")))
                EurekaHelper.Plugin.RelicWindow.IsOpen ^= true;
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Auto Open Relic Window In Eureka"), ref EurekaHelper.Config.AutoOpenRelicWindowInEureka);
            Utils.SetTooltip(Loc.Text("Automatically opens the Relic window when you enter a Eureka zone, and closes it when you leave."));
            ImGui.NextColumn();

            var enableSplatoon = EurekaHelper.Config.EnableSplatoonAggroRanges;
            if (ImGui.Checkbox(Loc.Text("Show NM Aggro Ranges (Splatoon)"), ref enableSplatoon))
            {
                EurekaHelper.Config.EnableSplatoonAggroRanges = enableSplatoon;
                save = true;

                if (enableSplatoon)
                {
                    EurekaHelper.Plugin.SplatoonManager ??= new();
                }
                else
                {
                    // Dispose() 之後一定要把欄位設回 null：留著非 null 的話，外掛卸載時
                    // EurekaHelper.Dispose() 會對同一個實例再 Dispose 一次；重新開啟時舊實例也不會被回收。
                    EurekaHelper.Plugin.SplatoonManager?.Dispose();
                    EurekaHelper.Plugin.SplatoonManager = null;
                }
            }
            Utils.SetTooltip(Loc.Text("Requires the Splatoon plugin. Draws each NM's aural/visual/magic/blood aggro range as a circle/cone.\nEXPERIMENTAL: aggro range data is unverified/incomplete - see AggroRanges.json in the plugin config folder."));
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Mark aggro types whose range isn't measured yet"), ref EurekaHelper.Config.ShowUnmeasuredAggroMarkers);
            Utils.SetTooltip(Loc.Text("Magic/Blood aggro types ship with radius 0, which Splatoon draws as nothing at all - on screen that looks exactly like \"this mob is harmless\". Turn this on to draw a small fixed-size ring instead, meaning \"this type is dangerous but its range is unknown\" rather than pretending the range is that size."));
            ImGui.NextColumn();

            var enableHazards = EurekaHelper.Config.EnableHazardMarkers;
            if (ImGui.Checkbox(Loc.Text("Mark hidden traps / portals (Eureka & Baldesion Arsenal)"), ref enableHazards))
            {
                EurekaHelper.Config.EnableHazardMarkers = enableHazards;
                save = true;

                if (enableHazards)
                {
                    EurekaHelper.Plugin.HazardManager ??= new();
                }
                else
                {
                    EurekaHelper.Plugin.HazardManager?.Dispose();
                    EurekaHelper.Plugin.HazardManager = null;
                }
            }
            Utils.SetTooltip(Loc.Text("Requires the Splatoon plugin. Remembers where traps/portals were found and re-draws them on later visits as \"possible\" until you actually see them again.\nShips with NO built-in location data - you classify what you find yourself in the Hazards tab."));
            ImGui.NextColumn();

            ImGui.Columns(1);

            if (EurekaHelper.Config.EnableSplatoonAggroRanges && EurekaHelper.Plugin.SplatoonManager != null)
            {
                ImGui.Text(Loc.Text("Aggro range data file:"));
                ImGui.SameLine();
                ImGui.TextWrapped(EurekaHelper.Plugin.SplatoonManager.GetConfigPath());
                if (ImGui.Button(Loc.Text("Reload aggro range data")))
                    EurekaHelper.Plugin.SplatoonManager.ReloadConfig();
                Utils.SetTooltip(Loc.Text("Re-reads AggroRanges.json after you've edited it, without needing to restart the plugin."));
            }

            if (ImGui.CollapsingHeader(Loc.Text("Custom Messages")))
            {
                ImGui.TextWrapped(Loc.Text("** HOW TO USE **" +
                                  "\nType the messages you want in each line, to enter the next line press \"Enter\"\n"));
                ImGui.TextWrapped(Loc.Text("** AVAILABLE FORMATTINGS **"));
                ImGui.BulletText(Loc.Text("%%bossName%% - Replaced with fate boss name"));
                ImGui.BulletText(Loc.Text("%%bossShortName%% - Replaced with fate boss short name"));
                ImGui.BulletText(Loc.Text("%%fateName%% - Replaced with fate name"));
                ImGui.BulletText(Loc.Text("%%flag%% - Replaced with <flag>"));
                ImGui.Spacing();
                ImGui.InputTextMultiline("###CustomShoutMessages", ref CustomMessages, 9999, new Vector2(-1, -1));
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    if (!string.IsNullOrWhiteSpace(CustomMessages))
                    {
                        EurekaHelper.Config.CustomMessages = CustomMessages.Split("\n")
                            .Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                        save = true;
                    }
                    else
                    {
                        CustomMessages = "/shout %bossName% POP. %flag%";
                        EurekaHelper.Config.CustomMessages = new() { CustomMessages };
                        save = true;
                    }
                }
            }

            if (save)
                EurekaHelper.Config.Save();
        }

        public static void DrawInstanceTab()
        {
            var save = false;

            ImGui.TextColored(RedColorText, Loc.Text("** DISCLAIMER, READ THIS **"));
            ImGui.TextWrapped(
                Loc.Text("This feature is currently sunset. I do not have the time to investigate this feature again and in the interest of keeping the plugin operation, I will disable this for the foreseeable future. There are other plugins that implement this feature, please use those instead."));
            ImGui.Separator();
            ImGui.Columns(2);

            save |= ImGui.Checkbox(Loc.Text("Display Server Id in chat"), ref EurekaHelper.Config.DisplayServerId);
            ImGui.NextColumn();

            save |= ImGui.Checkbox(Loc.Text("Display Server Id in \"server info\" bar"),
                ref EurekaHelper.Config.DisplayServerIdInServerInfo);

            ImGui.Columns(1);

            ImGui.Separator();

            ImGui.TextColored(RedColorText, Loc.Text("** DISCLAIMER, READ THIS **"));
            ImGui.SameLine();
            if (ImGui.SmallButton(Loc.Text("Help")))
                ImGui.OpenPopup("ServerIdDisclaimerHelp");
            using (var help = TcUi.BeginHelpWindow("ServerIdDisclaimerHelp", Loc.Text("Close help")))
            {
                if (help.Open)
                    ImGui.TextWrapped(
                        Loc.Text("This option will display the current server ID of the instance in chat each time you instance into a Eureka zone. " +
                        "This might help you identify unique instances. However, there are a few things you should note." +
                        "\n\nFirst of all, this method is definitely not the best way to uniquely identify Eureka zones." +
                        "\n\nSecondly, according to sources and self-testing, the server ID may get reused for the new instance after the old instance gets locked." +
                        "\n\nExamples:\nIf you enter a Pagos zone with server ID (60) and you rejoin to another Pagos zone with server ID (61), it would have meant that you've just joined another instance." +
                        "\nIf a zone in Pyros with server ID (59) gets locked, on very rare occasions, the new Pyros instance might get the same server ID (59) as well." +
                        "\n\nThirdly, from what I know and have read (but have been unable to test), these server IDs are unique to people in the same world as you. " +
                        "This means that another person in another world will get a different server ID than what you have." +
                        "\n\nAfter reading all this information, I hope that you will use it only for your own good. And I will not be entertaining any feedback mentioning that the server ID is \"incorrect\"."));
            }

            if (save)
                EurekaHelper.Config.Save();
        }

        public static void DrawAboutTab()
        {
            ImGui.TextColored(new Vector4(0.0f, 1.0f, 0.0f, 1.0f), Loc.Text("About:"));
            ImGui.Indent();
            ImGui.TextWrapped(Loc.Text("Hi there!" +
                              "\nThis is my first FFXIV plugin, alot of the ideas are shamelessly taken from other plugins." +
                              "\n\nWelcome to Eureka Helper, a tool to help you on your Eureka Adventures. It offers a small variety of QoL changes and a built-in Eureka Tracker." +
                              "\nFor those interested in money making NMs (e.g Cassie, Skoll), you can type /arisu (command name from ABBA discord) for their next weather time window!"));
            ImGui.Unindent();
            ImGui.Dummy(new Vector2(0.0f, 10.0f));

            ImGui.TextColored(new Vector4(0.0f, 1.0f, 1.0f, 1.0f), Loc.Text("Information:"));
            ImGui.Indent();
            var userUrl = "https://github.com/KangasZ";
            ImGui.Text(Loc.Text("GitHub:"));
            ImGui.SameLine();
            Utils.TextURL("GitHub", $"{userUrl}/EurekaHelper", ImGui.GetColorU32(ImGuiCol.Text));
            //ImGui.Text("Last commit:"); ImGui.SameLine(); ImGui.Text(Utils.GetGitSha());
            ImGui.Text(Loc.Text("Version:"));
            ImGui.SameLine();
            ImGui.Text(Utils.GetVersion());
            ImGui.Unindent();
            ImGui.Dummy(new Vector2(0.0f, 10.0f));

            ImGui.TextColored(new Vector4(1.0f, 0.7f, 0.06f, 1.0f), Loc.Text("Contact:"));
            ImGui.Indent();
            //ImGui.Text("Discord:"); ImGui.SameLine(); ImGui.Text("@snorux");
            ImGui.Text(Loc.Text("Issues / Feedbacks:"));
            ImGui.SameLine();
            Utils.TextURL("GitHub", $"{userUrl}/EurekaHelper/issues", ImGui.GetColorU32(ImGuiCol.Text));
            ImGui.Unindent();
            ImGui.Dummy(new Vector2(0.0f, 10.0f));

            ImGui.TextColored(ImGuiColors.ParsedPurple, Loc.Text("Commands"));
            ImGui.SameLine();
            if (ImGui.SmallButton(Loc.Text("Help")))
                ImGui.OpenPopup("CommandsHelp");
            using (var help = TcUi.BeginHelpWindow("CommandsHelp", Loc.Text("Close help")))
            {
                if (help.Open)
                {
                    TcUi.Bullet(Loc.Text("/eurekahelper | /eh | /ehelper -> Opens / Closes the configuration window"));
                    TcUi.Bullet(Loc.Text("/etrackers -> Attempts to get a tracker for the current instance in the same datacenter."));
                    TcUi.Bullet(Loc.Text("/erelic -> Opens / Closes the Eureka Relic helper window"));
                    TcUi.Bullet(Loc.Text("/ealarms -> Opens / Closes the Eureka Alarms window"));
                    TcUi.Bullet(Loc.Text("/arisu -> Display next weather for Crab, Cassie & Skoll"));
                }
            }
            ImGui.Dummy(new Vector2(0.0f, 10.0f));

            ImGui.TextColored(new Vector4(1.0f, 0.0f, 0.5f, 1.0f), Loc.Text("Credits:"));
            ImGui.Indent();
            ImGui.Text(Loc.Text("FFXIV Dev community"));
            ImGui.Text(Loc.Text("electr0sheep for EurekaTrackerAutoPopper"));
            ImGui.Text(Loc.Text("Bedo9041 for EurekaPlugin"));
            ImGui.Text(Loc.Text("KangasZ for EurekaHelper contributions"));
        }

        private void DrawDebugTab()
        {
            if (TcUi.InfoMarker(sameLine: false))
                TcUi.Tooltip(Loc.Text("Lock a target in-game, tune the shape/radius/color below, and it'll draw live via Splatoon (if connected) so you can compare against the actual aggro range. Hit \"Add to AggroRanges.json\" once it matches."));
            ImGui.Separator();

            var splatoonManager = EurekaHelper.Plugin.SplatoonManager;
            if (splatoonManager == null)
            {
                Utils.CenterText(Loc.Text("Splatoon isn't connected."));
                return;
            }

            if (ImGui.CollapsingHeader(Loc.Text("Seen Monsters")))
            {
                var seenMonsters = splatoonManager.GetSeenMonsters().OrderBy(x => x).ToList();
                ImGui.Text(Loc.Format("{0} unique names seen.", seenMonsters.Count));
                if (TcUi.InfoMarker())
                    TcUi.Tooltip(Loc.Text("Every mob name encountered in Eureka this session. Names matching a known pattern (e.g. \"Sprite\" -> Magic, undead names -> Blood) get auto-registered with radius 0 - lock them and measure when you get the chance. Everything else defaults to Visual and isn't tracked here individually."));

                var (totalObjects, battleNpcs, enemyKind, aliveEnemies) = splatoonManager.GetLastScanCounts();
                ImGui.TextColored(new Vector4(0.6f, 0.6f, 0.6f, 1f),
                    Loc.Format("Diagnostic (last scan): {0} objects -> {1} BattleNpc -> {2} Enemy-kind (not pet/summon) -> {3} alive.", totalObjects, battleNpcs, enemyKind, aliveEnemies));

                if (ImGui.BeginTable("SeenMonstersTable", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY, new Vector2(0, UiScale.Px(200))))
                {
                    ImGui.TableSetupColumn(Loc.Text("Name"));
                    ImGui.TableSetupColumn(Loc.Text("Registered As"), ImGuiTableColumnFlags.WidthFixed);
                    ImGui.TableHeadersRow();

                    foreach (var name in seenMonsters)
                    {
                        ImGui.TableNextColumn();
                        ImGui.Text(name);

                        ImGui.TableNextColumn();
                        var seenEntries = splatoonManager.GetEntriesFor(name);
                        if (seenEntries.Count == 0)
                        {
                            ImGui.Text(Loc.Text("Visual (default)"));
                        }
                        else
                        {
                            ImGui.Text(string.Join(", ", seenEntries.Select(e => Loc.Enum(e.Type))));

                            // 「範圍未知」要在列上看得見 —— 這幾型目前完全沒畫出來，光看畫面
                            // 跟「安全」無法區分。
                            if (seenEntries.Any(e => e.Radius <= 0f))
                            {
                                ImGui.SameLine();
                                ImGui.TextDisabled(Loc.Text("(range ?)"));
                                Utils.SetTooltip(Loc.Text("This aggro type has no measured radius yet, so nothing is drawn for it in-game by default. Lock the mob and measure it below, or turn on the \"unmeasured\" marker in Configuration."));
                            }
                        }
                    }

                    ImGui.EndTable();
                }
            }

            ImGui.Separator();

            var target = DalamudApi.TargetManager.Target;
            if (target == null)
            {
                Utils.CenterText(Loc.Text("No target locked."));
                return;
            }

            ImGui.Text(Loc.Text("Name:"));
            ImGui.SameLine();
            ImGui.Text(target.Name.TextValue);

            ImGui.Text(Loc.Text("Data ID:"));
            ImGui.SameLine();
            ImGui.Text(target.BaseId.ToString());

            ImGui.Text(Loc.Text("Kind:"));
            ImGui.SameLine();
            ImGui.Text(target.ObjectKind.ToString());

            var distance = DalamudApi.ObjectTable.LocalPlayer != null
                ? Vector3.Distance(DalamudApi.ObjectTable.LocalPlayer.Position, target.Position).ToString("0.0")
                : "?";
            ImGui.Text(Loc.Text("Distance:"));
            ImGui.SameLine();
            ImGui.Text(distance);

            ImGui.Separator();

            ImGui.SetNextItemWidth(UiScale.Px(150f));
            var aggroTypeNames = Loc.EnumNames<AggroType>();
            var aggroTypeIndex = (int)DebugAggroType;
            if (ImGui.Combo("##DebugAggroType", ref aggroTypeIndex, aggroTypeNames, aggroTypeNames.Length))
            {
                DebugAggroType = (AggroType)aggroTypeIndex;
                var (shape, color, radius, coneHalfAngle) = AggroTypeDefaults.Get(DebugAggroType);
                DebugAggroShape = shape;
                DebugColor = ImGui.ColorConvertU32ToFloat4(color);
                DebugRadius = radius;
                DebugConeHalfAngle = coneHalfAngle;
            }
            Utils.SetTooltip(Loc.Text("Aggro type (just a label + starting shape/color - freely editable below)"));

            ImGui.SameLine();
            ImGui.SetNextItemWidth(UiScale.Px(100f));
            var shapeNames = Loc.EnumNames<AggroShape>();
            var shapeIndex = (int)DebugAggroShape;
            if (ImGui.Combo("##DebugShape", ref shapeIndex, shapeNames, shapeNames.Length))
                DebugAggroShape = (AggroShape)shapeIndex;

            ImGui.SetNextItemWidth(UiScale.Px(150f));
            ImGui.DragFloat(Loc.Text("Radius"), ref DebugRadius, 0.5f, 0f, 60f);

            if (DebugAggroShape == AggroShape.Cone)
            {
                ImGui.SetNextItemWidth(UiScale.Px(150f));
                ImGui.DragInt(Loc.Text("Cone Half-Angle"), ref DebugConeHalfAngle, 1f, 1, 180);
                ImGui.TextColored(new Vector4(0.9f, 0.6f, 0.2f, 1f),
                    Loc.Text("Note: Splatoon always draws cones filled (a quirk on its end, not something we can toggle off), so keep the color's alpha low or it'll be an eyesore."));
            }

            ImGui.SetNextItemWidth(UiScale.Px(150f));
            ImGui.DragFloat(Loc.Text("Outline Thickness"), ref DebugThickness, 0.1f, 0.5f, 10f);

            ImGui.ColorEdit4(Loc.Text("Color"), ref DebugColor);

            ImGui.SetNextItemWidth(UiScale.Px(200f));
            ImGui.InputTextWithHint("##DebugBossNameOverride", Loc.Text("Override name (optional)"), ref DebugBossNameOverride, 64);
            Utils.SetTooltip(Loc.Text("Leave empty to key the entry by the locked target's exact name."));

            var bossName = string.IsNullOrWhiteSpace(DebugBossNameOverride) ? target.Name.TextValue : DebugBossNameOverride;

            if (ImGui.Button(Loc.Text("Add to AggroRanges.json")))
            {
                splatoonManager.AddEntry(bossName, new AggroRangeConfig
                {
                    Type = DebugAggroType,
                    Shape = DebugAggroShape,
                    Radius = DebugRadius,
                    ConeHalfAngleDegrees = DebugConeHalfAngle,
                    Color = ImGui.ColorConvertFloat4ToU32(DebugColor),
                    Thickness = DebugThickness,
                });
            }

            ImGui.Separator();
            ImGui.Text(Loc.Format("Existing entries for \"{0}\":", bossName));

            var existing = splatoonManager.GetEntriesFor(bossName);
            for (var i = 0; i < existing.Count; i++)
            {
                var entry = existing[i];
                // 半徑 0 代表「還沒量過」，不是「範圍是 0」—— 顯示成 ? 而不是 0y，避免看起來
                // 像一個已知的數值。
                var radiusText = entry.Radius > 0f ? $"{entry.Radius}y" : Loc.Text("? (not measured)");
                ImGui.Text($"{Loc.Enum(entry.Type)} - {Loc.Enum(entry.Shape)} - {radiusText}");
                ImGui.SameLine();
                if (ImGui.SmallButton($"{Loc.Text("Delete")}##DebugEntry{i}"))
                    splatoonManager.RemoveEntry(bossName, i);
            }
        }

        // Resolves to whichever zone's connection matches the player's current territory (falling
        // back to slot 1 if not currently in a Eureka zone, e.g. during plugin shutdown) - used by
        // callers like FateManager that care about "the tracker for wherever I am right now"
        // rather than a specific zone tab.
        public static EurekaConnectionManager GetConnection()
        {
            var zoneIndex = Utils.GetIndexOfZone(DalamudApi.ClientState.TerritoryType);
            if (zoneIndex is < 1 or > 4)
                zoneIndex = 1;

            return Connections[zoneIndex] ??= new EurekaConnectionManager();
        }

        // 任何執行緒：只讀格子與 volatile 的 Connected。
        internal static bool AnyTrackerConnected()
        {
            for (var i = 1; i < Connections.Length; i++)
            {
                if (Volatile.Read(ref Connections[i])?.IsConnected() == true)
                    return true;
            }

            return false;
        }

        public static void DisposeAllConnections()
        {
            _connectionsClosed = true;
            for (var i = 0; i < Connections.Length; i++)
                Interlocked.Exchange(ref Connections[i], null)?.Dispose();
        }

        private int IntegerCheck(ImGuiInputTextCallbackDataPtr data)
        {
            var c = Convert.ToChar(data.EventChar);

            if (c >= '0' && c <= '9')
                return 0;

            return 1;
        }
    }
}