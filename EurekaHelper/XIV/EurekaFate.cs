using System.Numerics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EurekaHelper.XIV
{
    public class EurekaFate
    {
        public ushort FateId { get; private set; }
        public ushort? TrackerId { get; private set; }
        public ushort TerritoryId { get; private set; }
        public ushort MapId { get; private set; }
        public string FateName { get; private set; }
        public string BossName { get; private set; }
        public string BossShortName { get; private set; }
        public Vector2 FatePosition { get; set; }
        public string SpawnedBy { get; private set; }
        public Vector2 SpawnByPosition { get; private set; }
        public EurekaWeather SpawnRequiredWeather { get; private set; }
        public EurekaWeather SpawnByRequiredWeather { get; private set; }
        public EurekaElement BossElement { get; private set; }
        public EurekaElement SpawnByElement { get; private set; }
        public bool SpawnByRequiredNight { get; private set; }
        // 兩欄各自更新、互不覆蓋：KilledAt＝ffxiv-eureka.com 追蹤器（伺服器每次更新整欄重設），
        // CommunityKilledAt＝社群站回報。顯示與判斷一律取較新的那欄；-1＝沒有。
        private long KilledAt { get; set; }
        private long CommunityKilledAt { get; set; } = -1;
        private long EffectiveKilledAt => Math.Max(KilledAt, CommunityKilledAt);
        public byte FateProgress { get; set; }
        public bool IncludeInTracker { get; private set; }
        public bool IsBunnyFate { get; private set; }
        public int FateLevel { get; private set; }

        private static readonly TimeSpan DefaultRespawnDuration = TimeSpan.FromHours(2);

        // How long after a kill this fate stays "popped"/on cooldown before ticking back to
        // ready. Defaults to the usual 2h Eureka respawn window; overridable per-fate for cases
        // like Ovni whose actual cooldown is much shorter.
        public TimeSpan RespawnDuration { get; private set; }

        public EurekaFate(ushort fateId, ushort? trackerId, ushort territoryId, ushort mapId, string fateName, string bossName, string bossShortName, Vector2 fatePosition, string spawnedBy, Vector2 spawnedByPosition, EurekaWeather spawnRequiredWeather, EurekaWeather spawnByRequiredWeather, EurekaElement bossElement, EurekaElement spawnByElement, bool spawnByRequiredNight, int fateLevel, bool includeInTracker = true, bool isBunnyFate = false, TimeSpan? respawnDuration = null)
        {
            RespawnDuration = respawnDuration ?? DefaultRespawnDuration;
            FateId = fateId;
            TrackerId = trackerId;
            TerritoryId = territoryId;
            MapId = mapId;
            FateName = fateName;
            BossName = bossName;
            BossShortName = bossShortName;
            FatePosition = fatePosition;
            SpawnedBy = spawnedBy;
            SpawnByPosition = spawnedByPosition;
            SpawnRequiredWeather = spawnRequiredWeather;
            SpawnByRequiredWeather = spawnByRequiredWeather;
            BossElement = bossElement;
            SpawnByElement = spawnByElement;
            SpawnByRequiredNight = spawnByRequiredNight;
            KilledAt = -1;
            IncludeInTracker = includeInTracker;
            IsBunnyFate = isBunnyFate;
            FateLevel = fateLevel;
        }

        public bool IsPopped()
        {
            var killedAt = EffectiveKilledAt;
            return killedAt != -1 && (killedAt + (long)RespawnDuration.TotalMilliseconds) > DateTimeOffset.Now.ToUnixTimeMilliseconds();
        }

        public bool IsRespawnTimeWithinRange(TimeSpan timespan) => GetRespawnTimeleft() <= timespan;
        
        // Are as follow:
        // 1. Check if is popped, display time remaining
        // 2. Else, check if spawn mob requires weather
        // 3. Else, check if spawn mob requires night
        // 4. Else, check if fate requires weather
        // 5. Else, it's ready to be spawned
        public List<(string Action, TimeSpan Time)> GetRespawnRequirements(IEurekaTracker tracker)
        {
            // TODO: Add support for 'next possible time' that uses the next pop time + next weather, etc times
            List<(string Action, TimeSpan Time)> respawnRequirements = new();
            if (IsPopped())
            {
                respawnRequirements.Add(("Respawn", GetRespawnTimeleft()));
            }

            if (SpawnByRequiredWeather != EurekaWeather.None && SpawnByRequiredWeather != tracker.GetCurrentWeatherInfo().Weather)
            {
                var (weather, time) = tracker.GetAllNextWeatherTime().Single(x => x.Weather == SpawnByRequiredWeather);
                respawnRequirements.Add((weather.ToFriendlyString(), time));

            }
            else if (SpawnRequiredWeather != EurekaWeather.None && SpawnRequiredWeather != tracker.GetCurrentWeatherInfo().Weather)
            {
                var (weather, time) = tracker.GetAllNextWeatherTime().Single(x => x.Weather == SpawnRequiredWeather);
                respawnRequirements.Add((weather.ToFriendlyString(), time));
            }

            if (SpawnByRequiredNight && EorzeaTime.Now.EorzeaDateTime.Hour >= 6 && EorzeaTime.Now.EorzeaDateTime.Hour < 19)
                respawnRequirements.Add(("Night", EorzeaTime.Now.TimeUntilNight()));

            return respawnRequirements;
        }

        // Null = ready with no expiry (no weather/night requirement at all). Otherwise, how much
        // longer the current "ready to spawn" window lasts before the weather changes or day
        // breaks and it's no longer spawnable. Only meaningful when GetRespawnRequirements()
        // returns empty (i.e. already ready) - doesn't check IsPopped() itself.
        public TimeSpan? GetReadyWindowRemaining(IEurekaTracker tracker)
        {
            TimeSpan? remaining = null;

            if (SpawnByRequiredWeather != EurekaWeather.None && SpawnByRequiredWeather == tracker.GetCurrentWeatherInfo().Weather)
                remaining = tracker.GetCurrentWeatherInfo().Timeleft;
            else if (SpawnRequiredWeather != EurekaWeather.None && SpawnRequiredWeather == tracker.GetCurrentWeatherInfo().Weather)
                remaining = tracker.GetCurrentWeatherInfo().Timeleft;

            if (SpawnByRequiredNight && (EorzeaTime.Now.EorzeaDateTime.Hour < 6 || EorzeaTime.Now.EorzeaDateTime.Hour >= 19))
            {
                var nightRemaining = EorzeaTime.Now.TimeUntilDay();
                if (remaining is null || nightRemaining < remaining)
                    remaining = nightRemaining;
            }

            return remaining;
        }

        public DateTime GetPoppedTime() => EorzeaTime.Zero.AddMilliseconds(EffectiveKilledAt).ToLocalTime();

        public TimeSpan GetRespawnTimeleft() => TimeSpan.FromMilliseconds(EffectiveKilledAt + RespawnDuration.TotalMilliseconds - DateTimeOffset.Now.ToUnixTimeMilliseconds());

        // 只清追蹤器那欄；社群那欄用 ResetCommunityKill。
        public void ResetKill() => KilledAt = -1;

        // Lets a fate's cooldown length vary per-occurrence instead of being fixed at
        // construction - e.g. Ovni/Tristitia use a longer window when their FATE just times out
        // on its own versus a shorter one when players actually kill it (see FateManager).
        public void SetRespawnDuration(TimeSpan duration) => RespawnDuration = duration;

        public void SetKill(long time) => KilledAt = time;

        // 兩欄較新的那個（畫面看到的時間）。
        public long GetKilledAt() => EffectiveKilledAt;

        public void SetCommunityKill(long time) => CommunityKilledAt = time;

        public void ResetCommunityKill() => CommunityKilledAt = -1;

        public long GetCommunityKilledAt() => CommunityKilledAt;
    }
}
