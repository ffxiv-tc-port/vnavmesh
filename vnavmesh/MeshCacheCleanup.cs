using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Navmesh;

// 契約：快取檔名只由 NavmeshManager.GetCacheKey 組成：<Bg 的 / 換 _>__<篩選鍵>__<節慶>__<共享群組或 scene+雜湊>[__div<分區>][__jump]；唯一讀取點是 BuildNavmesh。
//   改鍵格式或新增讀快取的地方，要同步放寬 ProducibleName，否則新格式的檔會被當成孤兒刪掉。
// - 只認定兩種「現版永遠不會讀」：檔名不可能由現版組出；檔頭格式版本較舊或遊戲版本不同（讀了也是丟掉重建）。
//   其餘（讀不到、被鎖、檔頭看不懂、格式版本較新、自訂化版本不同）一律保留。
// - 副作用只有刪除快取目錄最上層的 .navmesh 檔；不遞迴、不碰符號連結；不依賴 Dalamud（探針直接編進來測）。
internal static class MeshCacheCleanup
{
    public const string Extension = ".navmesh";

    public enum Verdict { Keep, OldKeyFormat, OldFormatVersion, OtherGameVersion }

    public sealed record Result(int Deleted, long DeletedBytes, int OldKeyFormat, int OldFormatVersion, int OtherGameVersion, int Failed, int RemainingFiles, long RemainingBytes);

    // 刻意比實際格式寬（hex 大小寫都收、Bg 段任意）：寬了只會少刪，窄了會刪到要用的檔。
    private static readonly Regex ProducibleName = new(
        @"^.+__[0-9A-Fa-f]+__[0-9A-Fa-f.]*__(?:[0-9A-Fa-f.]*|scene[0-9A-Fa-f]+)(?:__div[0-9]+)?(?:__jump)?$",
        RegexOptions.CultureInvariant);

    public static bool IsProducibleName(string fileNameWithoutExtension) => ProducibleName.IsMatch(fileNameWithoutExtension);

    public static IEnumerable<FileInfo> EnumerateCacheFiles(DirectoryInfo cacheDir)
    {
        var dir = new DirectoryInfo(cacheDir.FullName);
        if (!dir.Exists)
            return [];
        return dir.EnumerateFiles("*" + Extension, SearchOption.TopDirectoryOnly)
            .Where(f => string.Equals(f.Extension, Extension, StringComparison.OrdinalIgnoreCase));
    }

    // 欄位順序與 Navmesh.SerializeWithGameVersion 相同；gameVersion 空字串＝目前不比對遊戲版本（與 Deserialize 同一判準）。
    public static Verdict Classify(FileInfo file, uint magic, uint formatVersion, string gameVersion)
    {
        if (!IsProducibleName(Path.GetFileNameWithoutExtension(file.Name)))
            return Verdict.OldKeyFormat;
        try
        {
            using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512);
            using var reader = new BinaryReader(fs, Encoding.UTF8);
            if (reader.ReadUInt32() != magic)
                return Verdict.Keep;
            var version = reader.ReadUInt32();
            if (version < formatVersion)
                return Verdict.OldFormatVersion;
            if (version > formatVersion || gameVersion.Length == 0)
                return Verdict.Keep;
            reader.ReadInt32(); // 自訂化版本：Bg 與區域不是一對一，從檔名判不出該比哪個版本
            return reader.ReadString() != gameVersion ? Verdict.OtherGameVersion : Verdict.Keep;
        }
        catch (Exception)
        {
            return Verdict.Keep;
        }
    }

    // isInUse 收檔名（含副檔名）；刪除前再問一次，並確認檔案在判定後沒被改寫。取消＝擲 OperationCanceledException。
    public static Result Run(IEnumerable<FileInfo> files, Func<string, bool> isInUse, uint magic, uint formatVersion, string gameVersion, CancellationToken cancel)
    {
        int deleted = 0, oldKey = 0, oldFormat = 0, otherGame = 0, failed = 0, remaining = 0;
        long deletedBytes = 0, remainingBytes = 0;
        foreach (var f in files.ToList())
        {
            cancel.ThrowIfCancellationRequested();
            long len;
            DateTime written;
            try
            {
                if ((f.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                len = f.Length;
                written = f.LastWriteTimeUtc;
            }
            catch (Exception)
            {
                continue; // 列舉後被刪或讀不到屬性：不算進剩餘，也不刪
            }

            var verdict = isInUse(f.Name) ? Verdict.Keep : Classify(f, magic, formatVersion, gameVersion);
            if (verdict != Verdict.Keep)
            {
                try
                {
                    f.Refresh();
                    if (isInUse(f.Name) || f.LastWriteTimeUtc != written)
                    {
                        verdict = Verdict.Keep;
                    }
                    else
                    {
                        f.Delete();
                        ++deleted;
                        deletedBytes += len;
                        switch (verdict)
                        {
                            case Verdict.OldKeyFormat: ++oldKey; break;
                            case Verdict.OldFormatVersion: ++oldFormat; break;
                            case Verdict.OtherGameVersion: ++otherGame; break;
                        }
                        continue;
                    }
                }
                catch (Exception)
                {
                    ++failed;
                }
            }
            ++remaining;
            remainingBytes += len;
        }
        return new(deleted, deletedBytes, oldKey, oldFormat, otherGame, failed, remaining, remainingBytes);
    }
}
