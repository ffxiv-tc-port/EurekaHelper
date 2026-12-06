using System;
using System.Collections.Generic;
using System.Linq;

namespace EurekaHelper.XIV
{
    public enum EurekaWeather
    {
        Gales,
        Showers,
        FairSkies,
        Snow,
        HeatWaves,
        Thunder,
        Blizzards,
        Fog,
        UmbralWind,
        Thunderstorms,
        Gloom,
        None
    }

    public static class EurekaWeatherExtensions
    {
        public static string ToFriendlyString(this EurekaWeather weather)
        {
            return weather switch
            {
                EurekaWeather.Gales => Loc.Text("Gales"),
                EurekaWeather.Showers => Loc.Text("Showers"),
                EurekaWeather.FairSkies => Loc.Text("Fair Skies"),
                EurekaWeather.Snow => Loc.Text("Snow"),
                EurekaWeather.HeatWaves => Loc.Text("Heat Waves"),
                EurekaWeather.Thunder => Loc.Text("Thunder"),
                EurekaWeather.Blizzards => Loc.Text("Blizzards"),
                EurekaWeather.Fog => Loc.Text("Fog"),
                EurekaWeather.UmbralWind => Loc.Text("Umbral Wind"),
                EurekaWeather.Thunderstorms => Loc.Text("Thunderstorms"),
                EurekaWeather.Gloom => Loc.Text("Gloom"),
                _ => Loc.Text("None"),
            };
        }
    }

    public class EorzeaWeather
    {
        public static int CalculateTarget(DateTime dateTime)
        {
            var unix = (int)(dateTime - EorzeaTime.Zero).TotalSeconds;
            var bell = unix / 175;
            var increment = ((uint)(bell + 8 - (bell % 8))) % 24;

            var totalDays = (uint)(unix / 4200);
            var calcBase = (totalDays * 0x64) + increment;

            var step1 = (calcBase << 0xB) ^ calcBase;
            var step2 = (step1 >> 8) ^ step1;

            return (int)(step2 % 0x64);
        }

        public static EurekaWeather Forecast((int, EurekaWeather)[] weathers, int chance) => weathers.Where(_ => chance < _.Item1).Select(_ => _.Item2).FirstOrDefault();

        public static (EurekaWeather weather, TimeSpan time) GetCurrentWeatherInfo((int, EurekaWeather)[] weathers)
        {
            int chance = CalculateTarget(DateTime.Now.ToUniversalTime());
            EurekaWeather weather = Forecast(weathers, chance);

            var timeNow = EorzeaTime.GetNearestEarthInterval(DateTime.Now);
            timeNow += TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS);

            return (weather, timeNow.ToLocalTime() - DateTime.Now);
        }

        public static List<(EurekaWeather Weather, TimeSpan Time)> GetAllWeathers((int, EurekaWeather)[] weathers)
        {
            List<(EurekaWeather, TimeSpan)> results = new();
            foreach (var weather in weathers)
            {
                var nextInterval = EorzeaTime.GetNearestEarthInterval(DateTime.Now) + TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS);
                do
                {
                    if (Forecast(weathers, CalculateTarget(nextInterval)) == weather.Item2)
                    {
                        results.Add(new(weather.Item2, nextInterval.ToLocalTime() - DateTime.Now));
                        break;
                    }

                    nextInterval += TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS);
                }
                while (true);
            }

            return results;
        }

        public static List<DateTime> GetCountWeatherForecasts(EurekaWeather targetWeather, int count, (int, EurekaWeather)[] weathers)
            => GetCountWeatherForecasts(targetWeather, count, weathers, DateTime.Now);

        // 天氣不在該區天氣表（手改設定或舊資料）時永遠等不到；往後最多找這麼遠，找不到就少回幾筆（可能是 0 筆）。
        public static readonly TimeSpan MaxForecastSearch = TimeSpan.FromDays(30);

        public static List<DateTime> GetCountWeatherForecasts(EurekaWeather targetWeather, int count, (int, EurekaWeather)[] weathers, DateTime start)
        {
            var timeNow = EorzeaTime.GetNearestEarthInterval(start);
            var limit = timeNow + MaxForecastSearch;
            int counter = 0;

            List<DateTime> result = new();
            while (counter < count && timeNow < limit)
            {
                int chance = CalculateTarget(timeNow);
                EurekaWeather weather = Forecast(weathers, chance);

                if (weather == targetWeather)
                {
                    result.Add(timeNow.ToLocalTime());
                    counter++;
                }

                timeNow += TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS);
            }

            return result;
        }

        // null＝MaxForecastSearch 內不會出現這個天氣。
        public static (DateTime Start, DateTime End)? GetWeatherUptime(EurekaWeather targetWeather, (int, EurekaWeather)[] weathers, DateTime start)
        {
            var forecasts = GetCountWeatherForecasts(targetWeather, 1, weathers, start);
            if (forecasts.Count == 0)
                return null;

            var timeStart = forecasts[0];
            var timeEnd = timeStart + TimeSpan.FromMilliseconds(EorzeaTime.EIGHT_HOURS);

            return (timeStart, timeEnd);
        }
    }
}
