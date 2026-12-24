using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FolderVault.Bench;

/// <summary>
/// Q-22 基准：先量清楚"每一次操作在索引上花了多少时间"，再决定要不要改 IO。
/// 只测 Store/Crypto 层，不建容器、不碰真实磁盘根目录（数据目录由 FOLDERVAULT_DATA 重定向到临时目录）。
/// </summary>
internal static class Bench
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private static string _root = "";

    private static void Main(string[] args)
    {
        var sizes = args.Length > 0 ? args.Select(int.Parse).ToArray() : new[] { 500, 5000 };

        string root = Path.Combine(AppContext.BaseDirectory, "_benchtmp", Guid.NewGuid().ToString("N")[..8]);
        _root = root;
        string temp = Path.Combine(root, "tmp");
        string data = Path.Combine(root, "data");
        string vaultRoot = Path.Combine(root, "vaultroot");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        // V02：基准进程同样启用测试隔离闸门（独立 TEMP、数据目录、测试保险箱根），绝不枚举真实驱动器
        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);
        Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS", root);
        TestIsolation.Configure(root);

        Console.WriteLine("# FolderVault 索引 IO 基准（" + Environment.MachineName + "）");
        Console.WriteLine("- 运行时：" + Environment.Version + " / " + Environment.OSVersion.VersionString);
        Console.WriteLine("- 逻辑处理器：" + Environment.ProcessorCount);
        Console.WriteLine();

        var (enc, mac) = Crypto.DeriveKeys("bench-pass-123456", Crypto.NewSalt());
        var sw = Stopwatch.StartNew();
        Crypto.DeriveKeys("bench-pass-123456", Crypto.NewSalt());
        Console.WriteLine("PBKDF2 600k 单次派生：" + sw.Elapsed.TotalMilliseconds.ToString("F0") + " ms");
        Console.WriteLine();

        Console.WriteLine("| 条目 | 场景 | 平均 ms | P50 ms | 说明 |");
        Console.WriteLine("| ---: | --- | ---: | ---: | --- |");

        foreach (int size in sizes)
            RunScale(size, enc, mac);

        MeasureCrypto();

        try { Directory.Delete(root, true); } catch (Exception) { }
    }

    private static void RunScale(int size, byte[] enc, byte[] mac)
    {
        var items = Generate(size);
        string dir = Path.Combine(_root, "scale_" + size);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", dir);

        try
        {
            Store.SaveIndexSnapshot(items, enc, mac);
            long indexBytes = new FileInfo(AppPaths.IndexFile).Length;
            long payloadBytes = indexBytes - 54;

            // 1) 全量快照：两次原子写（主 + 备）
            var snapshot = Measure(3, () => Store.SaveIndexSnapshot(items, enc, mac));
            Report(size, "全量快照（主+备，2 次 fsync）", snapshot,
                (payloadBytes / 1024.0 / 1024.0).ToString("F2") + " MB payload");

            // 2) 增量保存：LoadIndex(解密) + 追加一条 WAL 记录（每次隐藏/删除/改备注都走这条）
            int flip = 0;
            var delta = Measure(20, () =>
            {
                flip++;
                items[flip % items.Count].Note = "bench-" + flip;
                Store.SaveIndex(items, enc, mac);
            });
            long walBytes = File.Exists(AppPaths.IndexWal) ? new FileInfo(AppPaths.IndexWal).Length : 0;
            Report(size, "增量保存（LoadIndex + WAL 追加）", delta, "WAL " + (walBytes / 1024.0).ToString("F0") + " KB");

            // 3) 读取：主索引 + WAL 回放
            var load = Measure(20, () => Store.LoadIndex(enc, mac));
            Report(size, "读取索引（头判新 + 单份解密 + WAL 回放）", load, "含 WAL");

            // 3.1) 优化后：调用方（Persist）锁内已读过磁盘状态，保存时直接当基线
            int flip2 = 0;
            var deltaWithBase = Measure(20, () =>
            {
                var disk = Store.LoadIndex(enc, mac); // 模拟 Persist 已有的那次读取
                flip2++;
                items[flip2 % items.Count].Note = "bench2-" + flip2;
                Store.SaveIndex(items, disk, enc, mac);
            });
            Report(size, "增量保存（含 Persist 的读取，基线复用）", deltaWithBase,
                "完成一次操作的总索引成本");

            // 4) 基线：2.7.0 的"每次保存解密两份、加密一次、写两份"
            var legacySave = Measure(10, () => LegacySave(items, enc, mac));
            Report(size, "【2.7.0 基线】全量保存（解密 2 份 + 写 2 份）", legacySave, "对照用");

            var legacyLoad = Measure(10, () => LegacyLoad(enc, mac));
            Report(size, "【2.7.0 基线】读取索引（解密 2 份）", legacyLoad, "对照用");

            Console.WriteLine();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", Path.Combine(Path.GetTempPath(), "fvb_unused"));
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    /// <summary>2.7.0 的 SaveIndex：先解密两份拿代际，再整体加密并写两份。</summary>
    private static void LegacySave(List<VaultItem> items, byte[] enc, byte[] mac)
    {
        long max = 0;
        foreach (var path in new[] { AppPaths.IndexFile, AppPaths.IndexBackup })
        {
            try
            {
                var raw = Crypto.DecryptBytes(File.ReadAllBytes(path), enc, mac);
                var env = JsonSerializer.Deserialize<IndexEnvelope>(raw, JsonOpts);
                if (env != null && env.Generation > max) max = env.Generation;
            }
            catch (Exception) { }
        }

        var bytes = Crypto.EncryptBytes(
            JsonSerializer.SerializeToUtf8Bytes(new IndexEnvelope { Generation = max + 1, Items = items }, JsonOpts),
            enc, mac);
        Store.WriteAtomic(AppPaths.IndexFile, bytes);
        Store.WriteAtomic(AppPaths.IndexBackup, bytes);
    }

    /// <summary>2.7.0 的 LoadIndex：两份都解密，取代际大的。</summary>
    private static List<VaultItem> LegacyLoad(byte[] enc, byte[] mac)
    {
        IndexEnvelope? a = null;
        IndexEnvelope? b = null;
        try
        {
            a = JsonSerializer.Deserialize<IndexEnvelope>(
                Crypto.DecryptBytes(File.ReadAllBytes(AppPaths.IndexFile), enc, mac), JsonOpts);
        }
        catch (Exception) { }
        try
        {
            b = JsonSerializer.Deserialize<IndexEnvelope>(
                Crypto.DecryptBytes(File.ReadAllBytes(AppPaths.IndexBackup), enc, mac), JsonOpts);
        }
        catch (Exception) { }
        return (b != null && (a == null || b.Generation > a.Generation) ? b : a)?.Items ?? new List<VaultItem>();
    }

    private static void MeasureCrypto()
    {
        byte[] enc = new byte[32];
        byte[] mac = new byte[32];
        Random.Shared.NextBytes(enc);
        Random.Shared.NextBytes(mac);

        byte[] buffer = new byte[8 * 1024 * 1024];
        Random.Shared.NextBytes(buffer);

        var e = Measure(3, () => Crypto.EncryptBytes(buffer, enc, mac));
        Console.WriteLine("AES-256 + HMAC 单线程吞吐（8 MB 缓冲）：" +
                          (8.0 / (e.MeanMs / 1000.0)).ToString("F0") + " MB/s（平均 " +
                          e.MeanMs.ToString("F1") + " ms/次）");
    }

    private readonly record struct Stats(double MeanMs, double P50Ms, double MinMs, double MaxMs);

    private static Stats Measure(int iterations, Action action)
    {
        action(); // 预热
        var samples = new double[iterations];
        var sw = new Stopwatch();
        for (int i = 0; i < iterations; i++)
        {
            sw.Restart();
            action();
            sw.Stop();
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }

        var sorted = samples.OrderBy(x => x).ToArray();
        return new Stats(samples.Average(), sorted[sorted.Length / 2], sorted[0], sorted[^1]);
    }

    private static void Report(int size, string scenario, Stats s, string note) =>
        Console.WriteLine("| " + size + " | " + scenario + " | " + s.MeanMs.ToString("F1") + " | " +
                          s.P50Ms.ToString("F1") + " | " + note + " |");

    private static List<VaultItem> Generate(int count)
    {
        var list = new List<VaultItem>(count);
        string[] kinds = { "项目资料", "会议记录", "设计稿", "合同扫描", "实验数据" };
        string[] exts = { ".xlsx", ".docx", ".pdf", ".png", ".csv" };
        var baseTime = new DateTime(2026, 1, 1);
        for (int i = 0; i < count; i++)
        {
            string name = kinds[i % kinds.Length] + "_2026_" + i.ToString("D5") + exts[i % exts.Length];
            string id = Guid.NewGuid().ToString("N");
            list.Add(new VaultItem
            {
                Id = id,
                Name = name,
                OriginalPath = @"E:\工作\归档\2026\" + (i % 20) + @"\" + name,
                IsDirectory = i % 7 == 0,
                Size = 1024L * (i % 4096),
                HiddenAt = baseTime.AddMinutes(i),
                ContainerPath = @"E:\" + AppPaths.UserVaultDirName + @"\" + id + ".fv",
                Sha256 = Convert.ToBase64String(new byte[32]),
                PayloadSha256 = Convert.ToBase64String(new byte[32]),
                ManifestHash = "",
                Protected = i % 11 == 0,
                Note = i % 2 == 0 ? "第 " + i + " 条备注，用来测试搜索" : ""
            });
        }
        return list;
    }
}
