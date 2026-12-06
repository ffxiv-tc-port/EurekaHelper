using System.Collections.Generic;
using System.Linq;

namespace EurekaHelper.System
{
    // AggroRanges.json 一次性遷移。契約：只動兩種條目，其餘（含使用者手調過的）一律不碰——
    // ①錯名鍵裡台服名「確定／高」的改名；②仍是自動分類的視覺型預設值、而現行表給非視覺型的條目改成該型。
    // 純資料轉換、不做 I/O；備份、存檔與「只跑一次」的旗標由呼叫端負責。
    internal static class AggroRangesMigration
    {
        public const int Version = 1;

        // 其餘錯名（四個元精族名、標「台服名待確認」的九個）對不到唯一的台服名，刻意不改。
        private static readonly (string From, string To)[] Renames =
        {
            ("化石暴龍", "龍化石"),
        };

        public sealed class Result
        {
            public readonly List<string> Renamed = new();
            public readonly List<string> Retyped = new();
            public readonly List<string> Skipped = new();
            public bool Changed => Renamed.Count > 0 || Retyped.Count > 0;
        }

        public static Result Apply(
            Dictionary<string, List<AggroRangeConfig>> ranges,
            IReadOnlyDictionary<string, AggroType> knownTypes,
            IReadOnlyDictionary<string, List<AggroRangeConfig>> seed)
        {
            var result = new Result();

            foreach (var (from, to) in Renames)
            {
                if (!ranges.TryGetValue(from, out var moved) || moved == null)
                    continue;

                if (ranges.TryGetValue(to, out var existing))
                {
                    if (!IsAutoVisualDefault(existing))
                    {
                        result.Skipped.Add($"{from}→{to}（{to} 已有調整過的條目）");
                        continue;
                    }

                    CarryNpcId(existing, moved);
                }

                ranges.Remove(from);
                ranges[to] = moved;
                result.Renamed.Add($"{from}→{to}");
            }

            foreach (var name in ranges.Keys.ToList())
            {
                var list = ranges[name];
                if (!IsAutoVisualDefault(list))
                    continue;

                var type = TargetType(name, knownTypes, seed);
                if (type == null)
                    continue;

                var replacement = Replacement(name, type.Value, seed);
                CarryNpcId(list, replacement);
                ranges[name] = replacement;
                result.Retyped.Add($"{name}→{Label(type.Value)}");
            }

            return result;
        }

        // AutoClassify 對查不到的怪寫入的那一筆，一個欄位都沒改過。
        internal static bool IsAutoVisualDefault(List<AggroRangeConfig> list)
        {
            if (list is not { Count: 1 } || list[0] is not { } c)
                return false;

            var (shape, color, radius, coneHalfAngle) = AggroTypeDefaults.Get(AggroType.Visual);
            return c.Type == AggroType.Visual && c.Shape == shape && c.Radius == radius &&
                   c.ConeHalfAngleDegrees == coneHalfAngle && c.Color == color &&
                   c.Thickness == new AggroRangeConfig().Thickness;
        }

        // 碼內表優先（AutoClassify 用的就是它）；碼內表沒有的才看出貨種子檔。
        private static AggroType? TargetType(
            string name,
            IReadOnlyDictionary<string, AggroType> knownTypes,
            IReadOnlyDictionary<string, List<AggroRangeConfig>> seed)
        {
            if (knownTypes.TryGetValue(name, out var known))
                return known == AggroType.Visual ? null : known;

            if (seed != null && seed.TryGetValue(name, out var seeded) && SingleType(seeded) is { } t && t != AggroType.Visual)
                return t;

            return null;
        }

        // 種子檔同型別的那份＝新安裝會拿到的值（含量過的半徑）；沒有才用該型的出廠預設。
        private static List<AggroRangeConfig> Replacement(
            string name, AggroType type, IReadOnlyDictionary<string, List<AggroRangeConfig>> seed)
        {
            if (seed != null && seed.TryGetValue(name, out var seeded) && SingleType(seeded) == type)
                return seeded.Select(Copy).ToList();

            var (shape, color, radius, coneHalfAngle) = AggroTypeDefaults.Get(type);
            return new List<AggroRangeConfig>
            {
                new() { Type = type, Shape = shape, Radius = radius, ConeHalfAngleDegrees = coneHalfAngle, Color = color },
            };
        }

        private static AggroType? SingleType(List<AggroRangeConfig> list)
        {
            if (list is not { Count: > 0 } || list[0] == null)
                return null;

            var type = list[0].Type;
            return list.All(c => c != null && c.Type == type) ? type : null;
        }

        private static AggroRangeConfig Copy(AggroRangeConfig c) => new()
        {
            Type = c.Type,
            Shape = c.Shape,
            Radius = c.Radius,
            ConeHalfAngleDegrees = c.ConeHalfAngleDegrees,
            Color = c.Color,
            Thickness = c.Thickness,
        };

        private static void CarryNpcId(List<AggroRangeConfig> from, List<AggroRangeConfig> to)
        {
            var npcId = from?.FirstOrDefault(c => c != null && c.NpcId != 0)?.NpcId ?? 0;
            if (npcId == 0)
                return;

            foreach (var c in to)
            {
                if (c != null && c.NpcId == 0)
                    c.NpcId = npcId;
            }
        }

        private static string Label(AggroType type) => type switch
        {
            AggroType.Aural => "聽覺型",
            AggroType.Visual => "視覺型",
            AggroType.Magic => "魔法型",
            AggroType.Blood => "血量型",
            _ => "其他",
        };
    }
}
