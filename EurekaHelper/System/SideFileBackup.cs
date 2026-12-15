using System;
using System.Collections.Generic;
using System.IO;

namespace EurekaHelper.System
{
    // 選用功能的副檔（AggroRanges／SeenMonsters／Hazards）讀不懂時改用空資料，下一次存檔就會整份覆蓋原檔。
    // （BackupBeforeRewrite 是另一件事：一次性遷移改寫讀得懂的檔之前留原檔。）
    // 覆蓋前先在同目錄留一份 <檔名>.bad-<時間戳>；既有備份不覆寫，同內容只留一份（副檔只在變動時存，
    // 使用者不動時每次載入都會讀到同一份壞檔）。備份失敗不擋載入，但記在 Owed：補到備份之前 TryWrite 不覆寫原檔。
    internal static class SideFileBackup
    {
        private static readonly HashSet<string> Owed = new(StringComparer.OrdinalIgnoreCase);

        // 覆寫副檔的唯一入口。回 false＝讀不進來的原檔還沒保住，這次沒寫；原因在備份失敗當下記過，這裡不再記。
        // 寫檔本身失敗照樣擲（目標被占用是 Win32Exception），由呼叫端記錄。
        public static bool TryWrite(string path, string owner, string contents)
        {
            bool owed;
            lock (Owed)
                owed = Owed.Contains(path);
            if (owed && !BackupUnreadable(path, owner, retry: true))
                return false;

            Dalamud.Utility.FilesystemUtil.WriteAllTextSafe(path, contents);
            return true;
        }

        // 永不擲例外。回 false＝原檔沒保住。
        public static bool BackupUnreadable(string path, string owner, Func<DateTime> now = null, bool retry = false)
        {
            var kept = TryBackup(path, owner, now, retry);
            lock (Owed)
            {
                if (kept)
                    Owed.Remove(path);
                else
                    Owed.Add(path);
            }

            return kept;
        }

        private static bool TryBackup(string path, string owner, Func<DateTime> now, bool retry)
        {
            var name = Path.GetFileName(path);
            try
            {
                if (!File.Exists(path))
                    return true;

                var original = File.ReadAllBytes(path);
                var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                foreach (var old in new DirectoryInfo(dir).EnumerateFiles(name + ".bad-*"))
                {
                    if (old.Length == original.Length && File.ReadAllBytes(old.FullName).AsSpan().SequenceEqual(original))
                    {
                        DalamudApi.Log.Warning($"[{owner}] {name} 讀不懂，相同內容已備份過（{old.Name}），這次不再另存；之後存檔會以目前的資料覆蓋原檔");
                        return true;
                    }
                }

                var backup = Path.Combine(dir, $"{name}.bad-{(now ?? (() => DateTime.Now))():yyyyMMdd-HHmmss-fff}");
                using (var fs = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    fs.Write(original);
                DalamudApi.Log.Warning($"[{owner}] {name} 讀不懂，原檔已備份為 {Path.GetFileName(backup)}；之後存檔會以目前的資料覆蓋原檔");
                return true;
            }
            catch (Exception ex)
            {
                if (!retry)
                    DalamudApi.Log.Warning($"[{owner}] 備份讀不懂的 {name} 失敗：{ex.Message}；存檔前會再試一次，備份不成就不覆寫原檔");
                return false;
            }
        }

        // 改寫使用者副檔前另存原檔為 <檔名>.pre-<tag>-<時間戳>。回傳備份檔名；失敗回 null，呼叫端這次就不得改寫。
        public static string BackupBeforeRewrite(string path, string owner, string tag, Func<DateTime> now = null)
        {
            var name = Path.GetFileName(path);
            try
            {
                var original = File.ReadAllBytes(path);
                var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                var backup = Path.Combine(dir, $"{name}.pre-{tag}-{(now ?? (() => DateTime.Now))():yyyyMMdd-HHmmss-fff}");
                using (var fs = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    fs.Write(original);
                return Path.GetFileName(backup);
            }
            catch (Exception ex)
            {
                DalamudApi.Log.Warning($"[{owner}] 改寫 {name} 前備份失敗：{ex.Message}；這次不改寫，下次載入再試");
                return null;
            }
        }

        // Newtonsoft 對空白／全 NUL 的內容回 null、不擲例外：仍算讀壞，先備份再原樣交回 null，呼叫端照舊改用空資料。
        public static T NullAsUnreadable<T>(T parsed, string path, string owner) where T : class
        {
            if (parsed == null)
            {
                DalamudApi.Log.Warning($"[{owner}] {Path.GetFileName(path)} 內容是空的或無法辨識（解析結果是 null），改用空資料");
                BackupUnreadable(path, owner);
            }

            return parsed;
        }
    }
}
