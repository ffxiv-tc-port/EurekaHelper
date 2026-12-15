using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using System.Globalization;
using System;
using System.Linq;
using Dalamud.Interface;
using System.Diagnostics;
using System.Reflection;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Lumina.Data.Parsing.Layer;
using Lumina.Data.Files;
using Dalamud.Utility;
using EurekaHelper.System;
using EurekaHelper.XIV;
using EurekaHelper.XIV.Zones;
using Lumina.Excel.Sheets;
using TcUiKit;

namespace EurekaHelper
{
    internal static class Constants
    {
        public static readonly string EurekaTrackerLink = "https://ffxiv-eureka.com/";

        // 732 - Anemos
        // 763 - Pagos
        // 795 - Pyros
        // 827 - Hydatos
        public static readonly ushort[] EurekaZones = { 732, 763, 795, 827 };

        public static readonly ushort[] BunnyFates = { 1367, 1368, 1407, 1408, 1425 };

        public static readonly uint[] EurekaElementals = { 7184, 7567, 7764, 8131 };

        public static readonly float RandomizeRange = 0.5f;

        public static readonly int MapCircleRadius = 80;

        // Only allow these datacenters, the rest are not supported.
        public static readonly Dictionary<string, int> DatacenterStringToEurekaId = new()
        {
            { "Elemental", 1 },
            { "Gaia", 2 },
            { "Mana", 3 },
            { "Aether", 4 },
            { "Primal", 5 },
            { "Chaos", 6 },
            { "Crystal",7 },
            { "Light", 8 },
            { "Materia", 9 },
            { "Dynamis", 10 },
            { "Meteor", 11 }
        };
    }


    internal class Utils
    {
        private static readonly Random random = new();

        private static readonly Dictionary<int, List<LayerCommon.InstanceObject>> LgbEventData = new();

        public static bool IsPlayerInEurekaZone(ushort territoryId) => Constants.EurekaZones.Contains(territoryId);

        public static bool IsBunnyFate(ushort fateId) => Constants.BunnyFates.Contains(fateId);

        // 玩家打的字會出現的頻道（含自己的悄悄話與 /echo）：靠系統訊息文字觸發的處理器一律不收。
        // 用排除法不用白名單：台服系統訊息實際走哪個頻道沒驗過。低 7 位元是頻道，高位是來源／對象種類。
        public static bool IsPlayerChatChannel(XivChatType type)
        {
            switch ((XivChatType)((int)type & 0x7F))
            {
                case XivChatType.Say:
                case XivChatType.Shout:
                case XivChatType.Yell:
                case XivChatType.TellOutgoing:
                case XivChatType.TellIncoming:
                case XivChatType.Party:
                case XivChatType.CrossParty:
                case XivChatType.Alliance:
                case XivChatType.PvPTeam:
                case XivChatType.FreeCompany:
                case XivChatType.NoviceNetwork:
                case XivChatType.CustomEmote:
                case XivChatType.StandardEmote:
                case XivChatType.Echo:
                case XivChatType.Ls1:
                case XivChatType.Ls2:
                case XivChatType.Ls3:
                case XivChatType.Ls4:
                case XivChatType.Ls5:
                case XivChatType.Ls6:
                case XivChatType.Ls7:
                case XivChatType.Ls8:
                case XivChatType.CrossLinkShell1:
                case XivChatType.CrossLinkShell2:
                case XivChatType.CrossLinkShell3:
                case XivChatType.CrossLinkShell4:
                case XivChatType.CrossLinkShell5:
                case XivChatType.CrossLinkShell6:
                case XivChatType.CrossLinkShell7:
                case XivChatType.CrossLinkShell8:
                    return true;
                default:
                    return false;
            }
        }

        public static int GetIndexOfZone(ushort id) => Array.IndexOf(Constants.EurekaZones, id) + 1;

        public static string CombineUrl(string baseUrl, params string[] segments) => string.Join("/", new[] { baseUrl.TrimEnd('/') }.Concat(segments.Select(s => s.Trim('/'))));

        public static IEurekaTracker GetEurekaTracker(ushort territoryId)
        {
            return territoryId switch
            {
                732 or 1 => EurekaAnemos.GetTracker(),
                763 or 2 => EurekaPagos.GetTracker(),
                795 or 3 => EurekaPyros.GetTracker(),
                827 or 4 or _ => EurekaHydatos.GetTracker(),
            };
        }

        public static string GetZoneName(ushort zoneId)
        {
            return zoneId switch
            {
                732 => "Anemos",
                763 => "Pagos",
                795 => "Pyros",
                827 => "Hydatos",
                _ => null
            };
        }

        public static void BuildLgbData()
        {
            foreach (var zone in Constants.EurekaZones)
            {
                List<LayerCommon.InstanceObject> eventData = new();

                var territoryType = DalamudApi.DataManager.GetExcelSheet<TerritoryType>()!.GetRowOrDefault(zone);

                if (territoryType == null)
                    continue;

                var bg = territoryType.Value.Bg.ToString();
                if (string.IsNullOrWhiteSpace(bg))
                    continue;

                var lgbFileName = "bg/" + bg[..(bg.IndexOf("/level/") + 1)] + "level/planevent.lgb";
                var lgbFile = DalamudApi.DataManager.GetFile<LgbFile>(lgbFileName);

                if (lgbFile == null)
                    continue;

                foreach (var lgbGroup in lgbFile.Layers)
                {
                    foreach (var instanceObject in lgbGroup.InstanceObjects)
                    {
                        if (instanceObject.AssetType == LayerEntryType.EventRange)
                            eventData.Add(instanceObject);
                    }
                }

                LgbEventData.Add(zone, eventData);
            }
        }

        public static void GetFatePositionFromLgb(ushort territoryId, List<EurekaFate> fates)
        {
            if (!LgbEventData.TryGetValue(territoryId, out var eventData))
                return;

            var territoryType = DalamudApi.DataManager.GetExcelSheet<TerritoryType>()!.GetRowOrDefault(territoryId);

            if (territoryType == null)
                return;

            foreach (var fate in fates)
            {
                var fateSheetData = DalamudApi.DataManager.GetExcelSheet<Fate>()!.GetRowOrDefault(fate.FateId);
                if (fateSheetData == null || fateSheetData.Value.Location == 0)
                    continue;

                if (!eventData.Exists(x => x.InstanceId == fateSheetData.Value.Location))
                    continue;

                var match = eventData.Find(x => x.InstanceId == fateSheetData.Value.Location);

                var vector = MapUtil.WorldToMap(new Vector2(match.Transform.Translation.X, match.Transform.Translation.Z), territoryType.Value.Map.Value);

                fate.FatePosition = vector;
            }
        }

        public static void CopyToClipboard(string message) => ImGui.SetClipboardText(message);

        public static SeString MapLink(uint territoryId, uint mapId, Vector2 position)
        {
            var mapPayload = new MapLinkPayload(territoryId, mapId, position.X, position.Y);
            var name = $"{mapPayload.PlaceName} ({position.X.ToString("00.0", CultureInfo.InvariantCulture)}, {position.Y.ToString("00.0", CultureInfo.InvariantCulture)})";
            return new SeStringBuilder()
                .AddUiForeground(0x0225)
                .AddUiGlow(0x0226)
                .Add(mapPayload)
                .AddUiForeground(500)
                .AddUiGlow(501)
                .AddText($"{(char)SeIconChar.LinkMarker}")
                .AddUiGlowOff()
                .AddUiForegroundOff()
                .AddText(name)
                .Add(RawPayload.LinkTerminator)
                .AddUiGlowOff()
                .AddUiForegroundOff()
                .BuiltString;
        }

        public static SeString ItemLink(uint itemId, bool isHq = false, string? displayNameOverride = null)
        {
            var itemLink = SeString.CreateItemLink(itemId, isHq, displayNameOverride);
            return new SeStringBuilder()
                .AddText(Loc.Text("Linked Item: "))
                .Append(itemLink)
                .Add(RawPayload.LinkTerminator)
                .BuiltString;
        }

        public static SeStringBuilder ArisuStringbuilder(string nextNmString, string nextWeatherString, DateTime time1, DateTime time2)
        {
            Loc.TryEurekaName(nextNmString, out var nmName);
            var sb = new SeStringBuilder();
            var nextTimeOfWeather = time1;
            if (time1 < DateTime.Now)
            {
                var currTimeDiff = time1 + TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS) - DateTime.Now;
                sb.AddUiForeground(523)
                    .AddText(Loc.Format("{0} weather is up now! It ends in ", nmName))
                    .AddUiForegroundOff()
                    .AddUiForeground(508)
                    .AddText($"{(int)Math.Round(currTimeDiff.TotalMinutes)}m. ");
                nextTimeOfWeather = time2;
            }

            var nextTimeDiff = nextTimeOfWeather - DateTime.Now;
            sb.AddUiForeground(523)
                .AddText(Loc.Format("Next {0} weather ({1}) in ", nmName, Loc.Text(nextWeatherString)))
                .AddUiForegroundOff()
                .AddUiForeground(508)
                .AddText($"{(int)Math.Round(nextTimeDiff.TotalMinutes)}m ")
                .AddUiForegroundOff()
                .AddUiForeground(523)
                .AddText("@ ")
                .AddUiForegroundOff()
                .AddUiForeground(508)
                .AddText($"{nextTimeOfWeather:d MMM yyyy hh:mm tt}")
                .AddUiForegroundOff();
            return sb;
        }

        public static void TextURL(string name, string url, uint color)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.Text(name);
            ImGui.PopStyleColor();

            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }

                DrawUnderline(ImGui.GetColorU32(ImGuiCol.ButtonHovered));
                ImGui.BeginTooltip();
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.Text(FontAwesomeIcon.Link.ToIconString()); ImGui.SameLine(0.0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.PopFont();
                ImGui.Text(url);
                ImGui.EndTooltip();
            }
            else
            {
                DrawUnderline(ImGui.GetColorU32(ImGuiCol.Button));
            }
        }

        public static void DrawUnderline(uint color)
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            min.Y = max.Y;
            ImGui.GetWindowDrawList().AddLine(min, max, color, 1.0f);
        }

        // 依字級換行、停用中也看得到（ImGui.SetTooltip 不換行，長說明會拉成一整條）。
        public static void SetTooltip(string message)
        {
            if (TcUi.Hovered())
                TcUi.Tooltip(message);
        }

        public static void CenterText(string text)
        {
            var result = Vector2.Subtract(ImGui.GetContentRegionAvail(), ImGui.CalcTextSize(text));
            ImGui.SetCursorPos(new Vector2(result.X / 2, result.Y / 2));
            ImGui.Text(text);
        }

        public static void RightAlignTextInColumn(string text, Vector4? color = null)
        {
            var posX = ImGui.GetCursorPosX() + ImGui.GetColumnWidth() - ImGui.CalcTextSize(text).X - ImGui.GetScrollX();
            if (posX > ImGui.GetCursorPosX())
                ImGui.SetCursorPosX(posX);

            if (color == null)
                ImGui.Text(text);
            else
                ImGui.TextColored((Vector4)color, text);
        }

        public static unsafe void SetFlagMarker(ushort territoryId, ushort mapId, Vector2 position, bool openMap = false, bool randomizeCoords = false, bool drawCircle = false)
        {
            var instance = AgentMap.Instance();

            var PosX = randomizeCoords ? GetRandomizeFloat(position.X) : position.X;
            var PosY = randomizeCoords ? GetRandomizeFloat(position.Y) : position.Y;

            if (instance != null)
            {
                var mapPayload = new MapLinkPayload(territoryId, mapId, PosX, PosY);
                instance->FlagMarkerCount = 0;

                if (drawCircle)
                {
                    instance->TempMapMarkerCount = 0;
                    instance->AddGatheringTempMarker(mapPayload.RawX / 1000, mapPayload.RawY / 1000, Constants.MapCircleRadius);
                }

                instance->SetFlagMapMarker(mapPayload.Map.Value.TerritoryType.Value.RowId, mapPayload.Map.RowId, mapPayload.RawX / 1000f, mapPayload.RawY / 1000f);

                if (openMap)
                    instance->OpenMap(mapPayload.Map.RowId, mapPayload.Map.Value.TerritoryType.Value.RowId, type: drawCircle ? FFXIVClientStructs.FFXIV.Client.UI.Agent.MapType.GatheringLog : FFXIVClientStructs.FFXIV.Client.UI.Agent.MapType.FlagMarker);
            }
        }

        public static void SetFlagMarker(EurekaFate fateInfo, bool openMap = false, bool randomizeCoords = false, bool drawCircle = false)
            => SetFlagMarker(fateInfo.TerritoryId, fateInfo.MapId, new Vector2(fateInfo.FatePosition.X, fateInfo.FatePosition.Y), openMap, randomizeCoords, drawCircle);

        public static unsafe void AddMapMarker(ushort territoryId, Vector3 position, uint iconId, bool openMap = false)
        {
            if (DalamudApi.ClientState.TerritoryType != territoryId)
            {
                EurekaHelper.PrintMessage(Loc.Text("You must be in the same zone to place a marker."));
                return;
            }

            var instance = AgentMap.Instance();

            if (instance != null)
            {
                var territoryType = DalamudApi.DataManager.GetExcelSheet<TerritoryType>()!.GetRow(territoryId);
                var mapPosition = position;
                mapPosition.X += territoryType.Map.Value.OffsetX;
                mapPosition.Z += territoryType.Map.Value.OffsetY;

                if (!instance->AddMapMarker(mapPosition, iconId))
                    DalamudApi.Log.Error("Unable to place map marker");

                if (!instance->AddMiniMapMarker(position, iconId))
                    DalamudApi.Log.Error("Unable to place mini map marker");

                if (openMap)
                    instance->OpenMap(territoryType.Map.Value.RowId, territoryType.RowId);
            }
        }

        public static unsafe void ClearMapMarker()
        {
            var instance = AgentMap.Instance();

            if (instance != null)
            {
                instance->ResetMapMarkers();
                instance->ResetMiniMapMarkers();
            }
        }

        public static float GetRandomizeFloat(float centerValue) => (float)(centerValue + (random.NextDouble() * Constants.RandomizeRange * 2.0f - Constants.RandomizeRange));

        public static void SendMessage(string message)
        {
            var sanitized = Chat.SanitiseText(message);
            Chat.SendMessage(sanitized);
        }

        public static int DatacenterToEurekaDatacenterId(string datacenterName) => Constants.DatacenterStringToEurekaId.GetValueOrDefault(datacenterName, 0);

        public static string RandomFormattedText(EurekaFate fate)
        {
            // Select a random custom message
            int index = random.Next(EurekaHelper.Config.CustomMessages.Count);
            string randomMessage = EurekaHelper.Config.CustomMessages[index];

            Loc.TryEurekaName(fate.BossName, out var bossName);
            Loc.TryEurekaName(fate.BossShortName, out var bossShortName);

            return randomMessage
                .Replace("%bossName%", bossName)
                .Replace("%bossShortName%", bossShortName)
                .Replace("%fateName%", fate.FateName)
                .Replace("%flag%", "<flag>");
        }

        public static bool IsWithinMinimumDistance(Vector3 position, Vector3 targetPosition, float minDistance)
        {
            float distance = Vector3.Distance(position, targetPosition);
            return distance < minDistance;
        }

        public static string GetItemName(uint itemId)
        {
            return DalamudApi.DataManager.Excel.GetSheet<Item>()!
                .GetRow(itemId)!.Name
                .ToDalamudString()
                .ToString();
        }

        public static string GetJobCategory(uint itemId)
        {
            return DalamudApi.DataManager.Excel.GetSheet<Item>()!
                .GetRow(itemId)!.ClassJobCategory
                .Value
                .Name
                .ToDalamudString()
                .ToString();
        }

        public static string GetVersion() => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unable to get version";

        //public static string GetGitSha() => Assembly.GetExecutingAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unable to get Git Hash";
        
        public static bool EnumSelector<T>(string label, string? tooltipMessage, ref T enumValue) where T : Enum
        {
            var saved = false;
            var enumType = typeof(T);
            var enumNames = Enum.GetNames(enumType);
            var enumValues = Enum.GetValues(enumType);
            var enumCurrent = Array.IndexOf(enumValues, enumValue);
            if (ImGui.Combo(label, ref enumCurrent, enumNames, enumNames.Length))
            {
                enumValue = (T)enumValues.GetValue(enumCurrent);
                saved = true;
            }

            if (tooltipMessage != null)
            {
                SetTooltip(tooltipMessage);
            }

            return saved;
        }
    }
}
