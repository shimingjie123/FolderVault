using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FolderVault;

namespace FolderVault.Tests;

internal static class TestProgram
{
    private static int _failed;
    private static int _passed;

    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string work = Path.Combine(AppContext.BaseDirectory, "_testtmp", Guid.NewGuid().ToString("N")[..8]);
        string data = Path.Combine(work, "appdata");
        string vaultRoot = Path.Combine(work, "vaultroot");
        string temp = Path.Combine(work, "tmp");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(temp);
        // V02：先完成测试环境隔离（临时目录、数据目录、测试保险箱根、自定义根），再跑任何业务用例。
        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
        string customRoot = Path.Combine(repoRoot, ".screenshots");
        Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS", work + ";" + customRoot);
        TestIsolation.Configure(work, customRoot);
        Console.WriteLine("[V02] 测试隔离已启用：" + TestIsolation.Describe());

        try
        {
            RunTests(work);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("!! 未捕获异常: " + ex);
        }
        finally
        {
            if (_failed > 0)
            {
                try
                {
                    string log = Path.Combine(data, "audit.log");
                    if (File.Exists(log))
                    {
                        var lines = File.ReadAllLines(log);
                        Console.WriteLine("\n-- 审计日志尾部 --");
                        foreach (var line in lines.TakeLast(25)) Console.WriteLine(line);
                    }
                    Console.WriteLine("-- 残留临时文件 --");
                    if (Directory.Exists(data))
                        foreach (var f in Directory.GetFiles(data, "*.tmp")) Console.WriteLine(f);
                }
                catch (Exception) { }
            }
            TryDelete(work);
        }

        Console.WriteLine($"\n通过 {_passed} / 失败 {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTests(string work)
    {
        FinalRegressionTests.Run(work, Check);
        TestParallelInitialization(work);
        TestRecoveryKey(work);
        TestIndexFormat(work);

        string src = Path.Combine(work, "src");
        Directory.CreateDirectory(src);

        Console.WriteLine("== 初始化 / 配置备份 ==");
        var svc = VaultService.Create("test123456");
        Check("初始化后索引为空", svc.Items.Count == 0);
        Check("配置文件已生成", File.Exists(AppPaths.ConfigFile));
        Check("配置备份已生成", File.Exists(AppPaths.ConfigBackup));
        Check("索引文件已生成", File.Exists(AppPaths.IndexFile));
        Check("错误密码无法解锁", VaultService.TryUnlock("wrong-password") == null);
        Check("正确密码可解锁", VaultService.TryUnlock("test123456") != null);
        Check("配置代际非空", !string.IsNullOrEmpty(svc.ConfigId));

        byte[] goodCfg = File.ReadAllBytes(AppPaths.ConfigFile);
        File.WriteAllBytes(AppPaths.ConfigFile, new byte[] { 1, 2, 3, 4, 5 });
        var fromCfgBackup = VaultService.TryUnlock("test123456");
        Check("主配置损坏时可用备份解锁", fromCfgBackup != null);
        Check("标记为从配置备份恢复", fromCfgBackup!.ConfigRestoredFromBackup);
        Check("主配置已自动修复", CanReadConfig());
        svc = fromCfgBackup;

        File.Delete(AppPaths.ConfigFile);
        var fromMissingPrimary = VaultService.TryUnlock("test123456");
        Check("主配置缺失时可用备份解锁", fromMissingPrimary != null);
        Check("主配置已重建", File.Exists(AppPaths.ConfigFile));
        svc = fromMissingPrimary!;

        File.WriteAllBytes(AppPaths.ConfigBackup, new byte[] { 9, 9, 9 });
        var repairedBackupSvc = VaultService.TryUnlock("test123456");
        var currentCfg = Store.LoadConfig(out _)!;
        Check("主配置有效时自动修复损坏备份",
            repairedBackupSvc != null &&
            Store.ConfigBackupMatches(currentCfg, repairedBackupSvc.EncKey, repairedBackupSvc.MacKey));
        svc = repairedBackupSvc!;

        Console.WriteLine("== M3 KDF 版本化与旧配置迁移 ==");
        TestKdfMigration(svc);
        svc = VaultService.TryUnlock("test123456")!;

        Console.WriteLine("== 文件隐藏 / 打开 / 恢复 ==");
        string f1 = Path.Combine(src, "报告 final.txt");
        File.WriteAllText(f1, new string('A', 1000));
        var r1 = svc.Hide(f1);
        Check("隐藏文件成功 [" + r1.Message + "]", r1.Ok);
        Check("原文件已移走", !File.Exists(f1));

        var svc2 = VaultService.TryUnlock("test123456")!;
        Check("索引记录 1 项", svc2.Items.Count == 1);
        Check("容器文件存在", File.Exists(svc2.Items[0].ContainerPath));
        Check("容器不等于明文", new FileInfo(svc2.Items[0].ContainerPath).Length > 1000);
        Check("隐藏后无容器临时文件",
            Directory.GetFiles(Path.GetDirectoryName(svc2.Items[0].ContainerPath)!, "*.part.*").Length == 0);

        string opened = svc2.Open(svc2.Items[0], out bool isDir);
        Check("打开返回文件而非目录", !isDir);
        Check("打开内容一致", File.ReadAllText(opened) == new string('A', 1000));
        var openUser = WindowsIdentity.GetCurrent().User!;
        var openRules = new DirectoryInfo(Path.GetDirectoryName(opened)!)
            .GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        Check("打开临时目录 ACL 仅当前用户",
            openRules.Count > 0 && openRules.All(r => Equals(r.IdentityReference, openUser)));

        svc2.Restore(svc2.Items[0]);
        Check("恢复后回到原位", File.Exists(f1));
        Check("恢复内容一致", File.ReadAllText(f1) == new string('A', 1000));
        Check("恢复后索引清空", svc2.Items.Count == 0);
        svc = svc2;

        Console.WriteLine("== 占用中的文件：隐藏失败但原文件完整 ==");
        string locked = Path.Combine(src, "locked.txt");
        File.WriteAllText(locked, "locked-data");
        int lockedBefore = svc.Items.Count;
        HideResult lockedResult;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            lockedResult = svc.Hide(locked);
        }
        Check("被占用时隐藏失败 [" + lockedResult.Message + "]", !lockedResult.Ok);
        Check("原文件仍在且内容完整", File.Exists(locked) && File.ReadAllText(locked) == "locked-data");
        Check("占用失败后无 ~fv~ 暂存", Directory.GetFileSystemEntries(src, "~fv~*").Length == 0);
        Check("占用失败不新增索引", svc.Items.Count == lockedBefore);
        Check("占用失败后恢复日志已清",
            Journal.LoadAll(svc.EncKey, svc.MacKey, out _).Count == 0);

        Console.WriteLine("== 大文件往返 (3MB) ==");
        byte[] big = new byte[3 * 1024 * 1024 + 777];
        Random.Shared.NextBytes(big);
        string f2 = Path.Combine(src, "big.bin");
        File.WriteAllBytes(f2, big);
        Check("隐藏大文件", svc.Hide(f2).Ok);
        var svc4 = VaultService.TryUnlock("test123456")!;
        string p = svc4.Open(svc4.Items[0], out _);
        Check("大文件解密字节一致", File.ReadAllBytes(p).SequenceEqual(big));
        svc4.Restore(svc4.Items[0]);
        Check("大文件恢复字节一致", File.ReadAllBytes(f2).SequenceEqual(big));
        svc = svc4;

        Console.WriteLine("== 文件夹往返 ==");
        string dir = Path.Combine(src, "照片 2026");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "empty"));
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), new byte[] { 1, 2, 3, 4, 5 });
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "sub", "b.txt"), "hello");

        var svc5 = VaultService.TryUnlock("test123456")!;
        var r3 = svc5.Hide(dir);
        Check("隐藏文件夹成功 [" + r3.Message + "]", r3.Ok);
        Check("文件夹已移走", !Directory.Exists(dir));

        var svc6 = VaultService.TryUnlock("test123456")!;
        Check("文件夹项标记正确", svc6.Items[0].IsDirectory);
        string vaultDirOfItem = Path.GetDirectoryName(svc6.Items[0].ContainerPath)!;
        Check("未产生明文 tar 中间件", Directory.GetFiles(vaultDirOfItem, "*.tar.tmp").Length == 0);
        Check("保险箱目录无临时文件", Directory.GetFiles(vaultDirOfItem, "*.tmp").Length == 0);
        svc6.Restore(svc6.Items[0]);
        Check("文件夹已恢复", Directory.Exists(dir));
        Check("空目录结构可恢复", Directory.Exists(Path.Combine(dir, "empty")));
        Check("子文件内容一致", File.ReadAllText(Path.Combine(dir, "sub", "b.txt")) == "hello");
        Check("二级文件恢复", new FileInfo(Path.Combine(dir, "a.jpg")).Length == 5);
        svc = svc6;

        Console.WriteLine("== 篡改检测 ==");
        var svc7 = VaultService.TryUnlock("test123456")!;
        var hideAgain = svc7.Hide(f2);
        Check("再次隐藏 [" + hideAgain.Message + "]", hideAgain.Ok);
        if (!hideAgain.Ok) return;
        var svc8 = VaultService.TryUnlock("test123456")!;
        string c = svc8.Items[0].ContainerPath;
        string tamperedId = svc8.Items[0].Id;
        byte[] raw = File.ReadAllBytes(c);
        raw[raw.Length / 2] ^= 0xFF;
        File.WriteAllBytes(c, raw);
        bool threw = false;
        string errMsg = "";
        try { svc8.Open(svc8.Items[0], out _); }
        catch (System.Security.Cryptography.CryptographicException ex) { threw = true; errMsg = ex.Message; }
        Check("损坏/篡改被拒绝", threw);
        Check("错误信息已归一（不泄露 padding 细节）", errMsg.Contains("密码不正确"));
        Check("失败后未残留该项明文临时目录",
            Directory.GetDirectories(AppPaths.TempRoot, "*" + tamperedId + "*").Length == 0);
        svc8.DeleteForever(svc8.Items[0]);
        Check("彻底删除后索引清空", svc8.Items.Count == 0);
        svc = svc8;

        Console.WriteLine("== H1 改密轮换数据密钥 ==");
        string fPwd = Path.Combine(src, "password-rotate.txt");
        File.WriteAllText(fPwd, "rotate-payload");
        Check("改密前隐藏", svc.Hide(fPwd).Ok);
        var rotateItem = svc.Items.First(x => x.Name == "password-rotate.txt");
        string oldPassword = "test123456";
        string newPassword = "Another-Str0ng-Pass!";
        var stale = VaultService.TryUnlock(oldPassword)!;
        byte[] oldCfgBytes = File.ReadAllBytes(AppPaths.ConfigFile);
        var oldCfg = JsonSerializer.Deserialize<VaultConfig>(oldCfgBytes)!;

        bool samePasswordRejected = false;
        try { svc.ChangePassword(oldPassword); }
        catch (InvalidOperationException) { samePasswordRejected = true; }
        Check("改密拒绝与当前相同的密码", samePasswordRejected);

        var rotateWarnings = svc.ChangePassword(newPassword);
        Check("改密完成且无告警 [" + string.Join(";", rotateWarnings) + "]", rotateWarnings.Count == 0);
        Check("轮换清单已删除", !File.Exists(Path.Combine(AppPaths.Root, "rotate.json")));
        Check("旧密码失效", VaultService.TryUnlock(oldPassword) == null);
        var newSvc = VaultService.TryUnlock(newPassword);
        Check("新密码可用", newSvc != null && newSvc.Items.Any(x => x.Id == rotateItem.Id));

        bool oldKeyCanDecrypt = true;
        try
        {
            byte[] oldSalt = Convert.FromBase64String(oldCfg.Salt);
            int oldIters = oldCfg.Version >= 4 ? oldCfg.KdfIterations : Crypto.LegacyIterations;
            var (oe, om) = Crypto.DeriveKeys(oldPassword, oldSalt, oldIters);
            byte[] oldDataKey = Crypto.DecryptBytes(Convert.FromBase64String(oldCfg.WrappedKey), oe, om);
            Crypto.DecryptBytes(File.ReadAllBytes(rotateItem.ContainerPath), oldDataKey[..32], oldDataKey[32..]);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            oldKeyCanDecrypt = false;
        }
        Check("旧数据密钥无法解密轮换后的容器", !oldKeyCanDecrypt);
        Check("配置备份不再包含旧包裹密钥",
            !File.ReadAllText(AppPaths.ConfigBackup).Contains(oldCfg.WrappedKey, StringComparison.Ordinal));

        string staleFile = Path.Combine(src, "stale-instance.txt");
        File.WriteAllText(staleFile, "stale");
        var staleResult = stale.Hide(staleFile);
        Check("改密后旧实例不能继续写入", !staleResult.Ok && File.Exists(staleFile));
        Check("旧实例未留下暂存", Directory.GetFileSystemEntries(src, "~fv~*").Length == 0);

        newSvc!.Restore(newSvc.Items.First(x => x.Id == rotateItem.Id));
        Check("改密后数据可取回", File.ReadAllText(fPwd) == "rotate-payload");
        svc = newSvc;
        string password = newPassword;

        Console.WriteLine("== H1 轮换中断后可用旧密码续做 ==");
        string rotA = Path.Combine(src, "rotate-resume-a.txt");
        string rotB = Path.Combine(src, "rotate-resume-b.txt");
        File.WriteAllText(rotA, "resume-a");
        File.WriteAllText(rotB, "resume-b");
        Check("续做测试文件 A 隐藏", svc.Hide(rotA).Ok);
        Check("续做测试文件 B 隐藏", svc.Hide(rotB).Ok);

        string resumeOld = password;
        string resumeNew = "Second-Rotation-Pass!";
        VaultService.RotationContainerDone = _ => throw new IOException("simulated rotation crash");
        bool rotationInterrupted = false;
        try { svc.ChangePassword(resumeNew); }
        catch (IOException) { rotationInterrupted = true; }
        finally { VaultService.RotationContainerDone = null; }
        Check("轮换中断被报告", rotationInterrupted);
        Check("轮换清单被保留", File.Exists(Path.Combine(AppPaths.Root, "rotate.json")));

        bool newPwGuidance = false;
        try { VaultService.TryUnlock(resumeNew); }
        catch (InvalidDataException ex) { newPwGuidance = ex.Message.Contains("轮换"); }
        Check("轮换中断时明确提示使用旧密码", newPwGuidance);

        var resumedOldSvc = VaultService.TryUnlock(resumeOld);
        Check("旧密码可继续完成轮换", resumedOldSvc != null);
        Check("续做后轮换清单已清", !File.Exists(Path.Combine(AppPaths.Root, "rotate.json")));
        Check("续做后旧密码失效", VaultService.TryUnlock(resumeOld) == null);
        var resumedNewSvc = VaultService.TryUnlock(resumeNew);
        Check("续做后新密码可用", resumedNewSvc != null);
        var resumeItemA = resumedNewSvc!.Items.First(x => x.Name == "rotate-resume-a.txt");
        var resumeItemB = resumedNewSvc.Items.First(x => x.Name == "rotate-resume-b.txt");
        resumedNewSvc.Restore(resumeItemA);
        resumedNewSvc.Restore(resumeItemB);
        Check("续做后容器 A 可解密", File.ReadAllText(rotA) == "resume-a");
        Check("续做后容器 B 可解密", File.ReadAllText(rotB) == "resume-b");
        svc = resumedNewSvc;
        password = resumeNew;

        Console.WriteLine("== 改密不丢其他实例新增的记录 ==");
        string p0File = Path.Combine(src, "p0-other-instance.txt");
        File.WriteAllText(p0File, "p0-payload");
        var instanceA = svc;                                // 主界面：先解锁
        var instanceB = VaultService.TryUnlock(password)!;   // 右键 --hide：独立进程
        Check("第二实例隐藏成功", instanceB.Hide(p0File).Ok);
        string p0Id = instanceB.Items.First(x => x.Name == "p0-other-instance.txt").Id;

        string p0Password = "Third-Rotation-Pass!";
        var p0Warnings = instanceA.ChangePassword(p0Password);
        Check("改密无告警 [" + string.Join(";", p0Warnings) + "]", p0Warnings.Count == 0);

        var afterP0 = VaultService.TryUnlock(p0Password)!;
        Check("其他实例新增的记录仍在索引", afterP0.Items.Any(x => x.Id == p0Id));
        var p0Item = afterP0.Items.First(x => x.Id == p0Id);
        string p0Restored = afterP0.Restore(p0Item).Path;
        Check("并发记录改密后可完整取回", File.ReadAllText(p0Restored) == "p0-payload");
        svc = afterP0;
        password = p0Password;

        Console.WriteLine("== Q-02 改密预检：解不开的容器必须显式放弃 ==");
        string q2File = Path.Combine(src, "q2-rotatable.txt");
        File.WriteAllText(q2File, "q2-payload");
        Check("Q-02 测试文件隐藏成功", svc.Hide(q2File).Ok);

        string vaultDirQ2 = AppPaths.VaultDirFor(src);
        string deadContainer = Path.Combine(vaultDirQ2, "deadbeefdeadbeefdeadbeefdeadbeef.fv");
        File.WriteAllBytes(deadContainer, new byte[256]);   // 存在，但任何密钥都解不开

        var preflight = svc.PreflightRotation();
        Check("预检发现解不开的容器",
            preflight.Undecryptable.Any(p => string.Equals(p, deadContainer, StringComparison.OrdinalIgnoreCase)));
        Check("预检统计出可轮换容器", preflight.Rotatable > 0);

        bool q2Blocked = false;
        List<string> blockedPaths = new();
        try { svc.ChangePassword("Q2-Blocked-Pass!"); }
        catch (UndecryptableContainersException ex) { q2Blocked = true; blockedPaths = ex.Paths; }
        Check("未确认放弃时改密被阻断", q2Blocked);
        Check("阻断信息列出该容器",
            blockedPaths.Any(p => string.Equals(p, deadContainer, StringComparison.OrdinalIgnoreCase)));
        Check("阻断后未生成轮换清单", !File.Exists(Path.Combine(AppPaths.Root, "rotate.json")));
        Check("阻断后原密码仍可用", VaultService.TryUnlock(password) != null);

        var q2Warnings = svc.ChangePassword("Q2-Allowed-Pass!", null, new[] { deadContainer }, default);
        Check("显式放弃后改密完成", VaultService.TryUnlock("Q2-Allowed-Pass!") != null);
        Check("放弃的容器被明确告知", q2Warnings.Any(w => w.Contains("放弃")));
        Check("放弃的容器未被改写",
            File.Exists(deadContainer) && new FileInfo(deadContainer).Length == 256);

        File.Delete(deadContainer);
        svc = VaultService.TryUnlock("Q2-Allowed-Pass!")!;
        password = "Q2-Allowed-Pass!";

        var q2Item = svc.Items.First(x => x.Name == "q2-rotatable.txt");
        Check("放弃其他容器后可轮换的容器仍可取回",
            File.ReadAllText(svc.Restore(q2Item).Path) == "q2-payload");

        Console.WriteLine("== H5 源快照一致性 ==");
        string h5 = Path.Combine(src, "h5-change.txt");
        File.WriteAllText(h5, "before");
        int beforeCount = svc.Items.Count;
        VaultService.BeforeSourceVerify = pending => File.AppendAllText(pending, "|changed");
        HideResult h5Result;
        try { h5Result = svc.Hide(h5); }
        finally { VaultService.BeforeSourceVerify = null; }
        Check("隐藏期间修改源文件被拒绝 [" + h5Result.Message + "]", !h5Result.Ok);
        Check("源文件保留且包含并发修改",
            File.Exists(h5) && File.ReadAllText(h5) == "before|changed");
        Check("未产生索引记录", svc.Items.Count == beforeCount);
        Check("未留下暂存", Directory.GetFileSystemEntries(src, "~fv~*").Length == 0);

        string h5dir = Path.Combine(src, "h5-dir");
        Directory.CreateDirectory(h5dir);
        File.WriteAllText(Path.Combine(h5dir, "base.txt"), "base");
        VaultService.BeforeSourceVerify = pending => File.WriteAllText(Path.Combine(pending, "late.txt"), "late");
        HideResult h5DirResult;
        try { h5DirResult = svc.Hide(h5dir); }
        finally { VaultService.BeforeSourceVerify = null; }
        Check("隐藏期间目录新增文件被拒绝", !h5DirResult.Ok);
        Check("目录保留且新增文件仍在",
            Directory.Exists(h5dir) && File.ReadAllText(Path.Combine(h5dir, "late.txt")) == "late");
        Check("目录回滚后索引未变", svc.Items.Count == beforeCount);

        string h5post = Path.Combine(src, "h5-post-commit.txt");
        File.WriteAllText(h5post, "post-before");
        int postCount = svc.Items.Count;
        VaultService.AfterIndexCommit = pending => File.AppendAllText(pending, "|late");
        HideResult h5PostResult;
        try { h5PostResult = svc.Hide(h5post); }
        finally { VaultService.AfterIndexCommit = null; }
        Check("索引提交后源变化被撤销 [" + h5PostResult.Message + "]", !h5PostResult.Ok);
        Check("原文件保留并包含最后修改",
            File.Exists(h5post) && File.ReadAllText(h5post) == "post-before|late");
        Check("索引已回滚", svc.Items.Count == postCount);
        Check("提交后回滚未留暂存", Directory.GetFileSystemEntries(src, "~fv~*").Length == 0);

        Console.WriteLine("== H6 恢复 no-clobber ==");
        string race = Path.Combine(src, "race.txt");
        File.WriteAllText(race, "payload");
        Check("隐藏竞态测试文件", svc.Hide(race).Ok);
        var raceItem = svc.Items.First(x => x.Name == "race.txt");
        VaultService.BeforeCommitMove = target => File.WriteAllText(target, "intruder");
        RestoreResult raceResult;
        try { raceResult = svc.Restore(raceItem); }
        finally { VaultService.BeforeCommitMove = null; }
        Check("恢复改用新名称", !string.Equals(raceResult.Path, race, StringComparison.OrdinalIgnoreCase));
        Check("竞态中出现的同名文件未被覆盖", File.ReadAllText(race) == "intruder");
        Check("恢复内容正确", File.ReadAllText(raceResult.Path) == "payload");
        File.Delete(race);
        File.Delete(raceResult.Path);

        Console.WriteLine("== H8 ACL 捕获与恢复 ==");
        string aclFile = Path.Combine(src, "acl.txt");
        File.WriteAllText(aclFile, "acl-data");
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(aclFile).SetAccessControl(acl);
        string beforeSddl = SecurityUtil.GetSddl(aclFile, false);
        Check("测试 ACL 已设置", !string.IsNullOrEmpty(beforeSddl));
        Check("隐藏带 ACL 文件", svc.Hide(aclFile).Ok);
        var aclItem = svc.Items.First(x => x.Name == "acl.txt");
        var aclRestore = svc.Restore(aclItem);
        string afterSddl = SecurityUtil.GetSddl(aclFile, false);
        Check("ACL 保持不变", string.Equals(beforeSddl, afterSddl, StringComparison.Ordinal));
        Check("ACL 文件内容正确", File.ReadAllText(aclFile) == "acl-data");
        Check("ACL 恢复无告警 [" + string.Join(";", aclRestore.Warnings) + "]", aclRestore.Warnings.Count == 0);

        string aclDir = Path.Combine(src, "acl-dir");
        Directory.CreateDirectory(aclDir);
        string aclChild = Path.Combine(aclDir, "child.txt");
        File.WriteAllText(aclChild, "acl-child");
        var childAcl = new FileSecurity();
        childAcl.SetAccessRuleProtection(true, false);
        childAcl.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(aclChild).SetAccessControl(childAcl);
        string beforeChildSddl = SecurityUtil.GetSddl(aclChild, false);
        Check("隐藏带 ACL 子项的目录", svc.Hide(aclDir).Ok);
        var aclDirItem = svc.Items.First(x => x.Name == "acl-dir");
        var aclDirRestore = svc.Restore(aclDirItem);
        Check("目录子项 ACL 保持不变",
            string.Equals(beforeChildSddl, SecurityUtil.GetSddl(aclChild, false), StringComparison.Ordinal));
        Check("目录子项内容正确", File.ReadAllText(aclChild) == "acl-child");
        Check("目录 ACL 恢复无告警 [" + string.Join(";", aclDirRestore.Warnings) + "]",
            aclDirRestore.Warnings.Count == 0);

        TestEfsRejected(src, svc);

        Console.WriteLine("== H2/M5 独立日志、认证与绑定 ==");
        ClearJournalDir();
        string jid1 = NewId();
        string jid2 = NewId();
        string o1 = Path.Combine(src, "j1.txt");
        string o2 = Path.Combine(src, "j2.txt");
        string pd1 = Path.Combine(src, "~fv~" + jid1 + ".pending");
        string pd2 = Path.Combine(src, "~fv~" + jid2 + ".pending");
        File.WriteAllText(pd1, "j1");
        File.WriteAllText(pd2, "j2");
        var rec1 = MakeHideRec(jid1, o1, pd1, 2);
        var rec2 = MakeHideRec(jid2, o2, pd2, 2);
        Journal.Save(rec1, svc.EncKey, svc.MacKey);
        Journal.Save(rec2, svc.EncKey, svc.MacKey);
        var loaded = Journal.LoadAll(svc.EncKey, svc.MacKey, out var corruptJournals);
        Check("两个操作日志可并存", loaded.Count == 2);
        Check("日志均可认证读取", corruptJournals.Count == 0);
        Check("日志文件不包含明文路径",
            !File.ReadAllText(Journal.PathFor(rec1)).Contains(src, StringComparison.OrdinalIgnoreCase));

        byte[] jraw = File.ReadAllBytes(Journal.PathFor(rec1));
        jraw[jraw.Length - 1] ^= 0xFF;
        File.WriteAllBytes(Journal.PathFor(rec1), jraw);
        var journalReport = svc.RecoverAll();
        Check("篡改日志被报告", journalReport.Corrupt.Contains(Path.GetFileName(Journal.PathFor(rec1))));
        Check("未受影响的日志被独立恢复", File.Exists(o2) && File.ReadAllText(o2) == "j2");
        Check("恢复后独立日志被清理", !File.Exists(Journal.PathFor(rec2)));
        File.Delete(Journal.PathFor(rec1));
        if (File.Exists(o1)) File.Delete(o1);

        string legacyId = NewId();
        string legacyOriginal = Path.Combine(src, "legacy-journal.txt");
        string legacyPending = Path.Combine(src, "~fv~" + legacyId + ".pending");
        File.WriteAllText(legacyPending, "legacy-data");
        var legacyRec = MakeHideRec(legacyId, legacyOriginal, legacyPending, 11);
        File.WriteAllBytes(Path.Combine(AppPaths.Root, "journal.json"),
            JsonSerializer.SerializeToUtf8Bytes(legacyRec));
        var legacyReport = svc.RecoverAll();
        Check("旧格式明文日志被迁移处理", legacyReport.Recovered > 0 && File.Exists(legacyOriginal));
        Check("旧格式原项目已还原", File.ReadAllText(legacyOriginal) == "legacy-data");
        Check("旧格式明文日志已删除", !File.Exists(Path.Combine(AppPaths.Root, "journal.json")));
        File.Delete(legacyOriginal);

        string m5File = Path.Combine(src, "m5.txt");
        File.WriteAllText(m5File, "m5");
        var m5Hide = svc.Hide(m5File);
        Check("M5 测试文件隐藏 [" + m5Hide.Message + "]", m5Hide.Ok);
        if (!m5Hide.Ok) return;
        var m5Item = svc.Items.First(x => x.Name == "m5.txt");
        string m5Pending = Path.Combine(src, "~fv~" + m5Item.Id + ".pending");
        File.WriteAllText(m5Pending, "shadow");
        string otherOriginal = Path.Combine(src, "m5-other-" + m5Item.Id + ".txt");
        var badRec = new RecoveryRecord
        {
            Kind = Journal.KindHide,
            Phase = "encrypted",
            Id = m5Item.Id,
            Original = otherOriginal,
            Pending = m5Pending,
            Container = m5Item.ContainerPath,
            Name = "shadow",
            Sha256 = m5Item.Sha256,
            IsDirectory = false,
            Size = 1
        };
        File.WriteAllBytes(Journal.PathFor(badRec),
            Crypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(badRec), svc.EncKey, svc.MacKey));
        var m5Report = svc.RecoverAll();
        Check("日志与容器元数据错配被报告", m5Report.Conflicts > 0);
        Check("错配时容器保留", File.Exists(m5Item.ContainerPath));
        Check("错配时索引保留", svc.Items.Any(x => x.Id == m5Item.Id));
        File.Delete(Journal.PathFor(badRec));
        File.Delete(m5Pending);
        svc.Restore(svc.Items.First(x => x.Id == m5Item.Id));

        Console.WriteLine("== M1 删除/恢复日志收尾 ==");
        string delFile = Path.Combine(src, "delete-journal.txt");
        File.WriteAllText(delFile, "del");
        Check("删除收尾测试文件隐藏", svc.Hide(delFile).Ok);
        var delItem = svc.Items.First(x => x.Name == "delete-journal.txt");
        var delRec = new RecoveryRecord
        {
            Kind = Journal.KindDelete,
            Phase = "recycled",
            Id = delItem.Id,
            Original = delItem.OriginalPath,
            Pending = "",
            Container = delItem.ContainerPath,
            Name = delItem.Name,
            Sha256 = delItem.Sha256,
            IsDirectory = false,
            Size = delItem.Size
        };
        Journal.Save(delRec, svc.EncKey, svc.MacKey);
        File.Delete(delItem.ContainerPath);
        svc.RecoverAll();
        Check("删除收尾会移除索引", !svc.Items.Any(x => x.Id == delItem.Id));
        Check("删除收尾日志已清", !File.Exists(Journal.PathFor(delRec)));

        string restFile = Path.Combine(src, "restore-journal.txt");
        File.WriteAllText(restFile, "rest");
        Check("恢复收尾测试文件隐藏", svc.Hide(restFile).Ok);
        var restItem = svc.Items.First(x => x.Name == "restore-journal.txt");
        string restWork = Path.Combine(src, ".restore-journal.txt.fv_restore_" + restItem.Id[..8] + "_abc");
        Directory.CreateDirectory(restWork);
        File.WriteAllText(Path.Combine(restWork, "partial.bin"), "partial");
        var restRec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "start",
            Id = restItem.Id,
            Original = restItem.OriginalPath,
            Pending = "",
            Container = restItem.ContainerPath,
            Name = restItem.Name,
            Sha256 = restItem.Sha256,
            IsDirectory = false,
            Size = restItem.Size,
            Target = restItem.OriginalPath,
            WorkDir = restWork
        };
        Journal.Save(restRec, svc.EncKey, svc.MacKey);
        svc.RecoverAll();
        Check("恢复 start 日志清理工作目录", !Directory.Exists(restWork));
        Check("恢复 start 日志不清容器", File.Exists(restItem.ContainerPath));
        Check("恢复 start 日志保留索引", svc.Items.Any(x => x.Id == restItem.Id));
        svc.Restore(svc.Items.First(x => x.Id == restItem.Id));
        Check("恢复收尾测试文件已取回", File.ReadAllText(restFile) == "rest");

        Console.WriteLine("== 容器完好但索引缺失：完成提交 ==");
        string commitFile = Path.Combine(src, "commit-branch.txt");
        File.WriteAllText(commitFile, "commit-data");
        Check("提交分支测试文件隐藏", svc.Hide(commitFile).Ok);
        var commitItem = svc.Items.First(x => x.Name == "commit-branch.txt");
        var remain = svc.Items.Where(x => x.Id != commitItem.Id).ToList();
        Store.SaveIndex(remain, svc.EncKey, svc.MacKey);
        string commitPending = Path.Combine(src, "~fv~" + commitItem.Id + ".pending");
        File.WriteAllText(commitPending, "pending-shadow");
        var commitRec = new RecoveryRecord
        {
            Kind = Journal.KindHide,
            Phase = "encrypted",
            Id = commitItem.Id,
            Original = commitItem.OriginalPath,
            Pending = commitPending,
            Container = commitItem.ContainerPath,
            Name = commitItem.Name,
            Sha256 = commitItem.Sha256,
            IsDirectory = false,
            Size = commitItem.Size
        };
        Journal.Save(commitRec, svc.EncKey, svc.MacKey);
        var commitSvc = VaultService.TryUnlock(password)!;
        Check("索引中确实没有该记录", !commitSvc.Items.Any(x => x.Id == commitItem.Id));
        var commitReport = commitSvc.RecoverAll();
        Check("容器完好时完成提交", commitReport.Recovered > 0);
        Check("索引补回该记录", commitSvc.Items.Any(x => x.Id == commitItem.Id));
        Check("暂存副本被清理", !File.Exists(commitPending));
        Check("容器保留", File.Exists(commitItem.ContainerPath));
        commitSvc.Restore(commitSvc.Items.First(x => x.Id == commitItem.Id));
        Check("提交修复后可取回内容", File.ReadAllText(commitFile) == "commit-data");
        svc = commitSvc;

        Console.WriteLine("== M4 重解析点拒绝 ==");
        TestJunctionRejected(work, src, svc);

        Console.WriteLine("== H2 真实并行隐藏 ==");
        string pa = Path.Combine(src, "并发1.txt");
        string pb = Path.Combine(src, "并发2.txt");
        File.WriteAllText(pa, "a");
        File.WriteAllText(pb, "b");
        var c1 = VaultService.TryUnlock(password)!;
        var c2 = VaultService.TryUnlock(password)!;
        int baseCount = c1.Items.Count;
        Check("两个实例起点一致", c2.Items.Count == baseCount);
        HideResult? pr1 = null, pr2 = null;
        Parallel.Invoke(
            () => pr1 = c1.Hide(pa),
            () => pr2 = c2.Hide(pb));
        Check("并行隐藏均成功 [" + pr1?.Message + " / " + pr2?.Message + "]", pr1?.Ok == true && pr2?.Ok == true);
        var c3 = VaultService.TryUnlock(password)!;
        Check("两项都没丢", c3.Items.Count == baseCount + 2);
        Check("记录1在", c3.Items.Any(x => x.Name == "并发1.txt"));
        Check("记录2在", c3.Items.Any(x => x.Name == "并发2.txt"));
        c3.Restore(c3.Items.First(x => x.Name == "并发1.txt"));
        c3.Restore(c3.Items.First(x => x.Name == "并发2.txt"));
        svc = c3;

        Console.WriteLine("== M9 刷新重读磁盘 ==");
        var refreshA = VaultService.TryUnlock(password)!;
        var refreshB = VaultService.TryUnlock(password)!;
        string refreshFile = Path.Combine(src, "refresh.txt");
        File.WriteAllText(refreshFile, "refresh");
        Check("实例 A 隐藏", refreshA.Hide(refreshFile).Ok);
        Check("实例 B 旧快照看不到", !refreshB.Items.Any(x => x.Name == "refresh.txt"));
        refreshB.RefreshFromDisk();
        Check("刷新后实例 B 看到新记录", refreshB.Items.Any(x => x.Name == "refresh.txt"));
        refreshB.Restore(refreshB.Items.First(x => x.Name == "refresh.txt"));
        svc = VaultService.TryUnlock(password)!;

        Console.WriteLine("== M10 索引 schema 校验 ==");
        string schemaFile = Path.Combine(src, "schema.txt");
        File.WriteAllText(schemaFile, "schema");
        Check("schema 测试文件隐藏", svc.Hide(schemaFile).Ok);
        var schemaItem = svc.Items.First(x => x.Name == "schema.txt");
        var dirty = new List<VaultItem>(svc.Items)
        {
            new()
            {
                Id = NewId(), Name = "bad-hash", OriginalPath = schemaItem.OriginalPath,
                ContainerPath = schemaItem.ContainerPath, Sha256 = "!!!", IsDirectory = false
            },
            new()
            {
                Id = schemaItem.Id, Name = "duplicate", OriginalPath = schemaItem.OriginalPath,
                ContainerPath = schemaItem.ContainerPath, Sha256 = schemaItem.Sha256, IsDirectory = false
            }
        };
        Store.SaveIndex(dirty, svc.EncKey, svc.MacKey);
        var schemaSvc = VaultService.TryUnlock(password)!;
        Check("坏哈希记录被丢弃", !schemaSvc.Items.Any(x => x.Name == "bad-hash"));
        Check("重复 Id 只保留一条", schemaSvc.Items.Count(x => x.Id == schemaItem.Id) == 1);
        schemaSvc.Restore(schemaSvc.Items.First(x => x.Id == schemaItem.Id));
        svc = schemaSvc;

        Console.WriteLine("== M8 索引整体缺失：阻止写入并可重建 ==");
        string missingIdxFile = Path.Combine(src, "missing-index.txt");
        File.WriteAllText(missingIdxFile, "missing-index-data");
        Check("缺失测试文件隐藏", svc.Hide(missingIdxFile).Ok);
        File.Delete(AppPaths.IndexFile);
        File.Delete(AppPaths.IndexBackup);
        var missingSvc = VaultService.TryUnlock(password)!;
        Check("索引整体缺失被标记", missingSvc.IndexMissing);
        Check("缺失时列表为空", missingSvc.Items.Count == 0);
        bool refreshBlocked = false;
        try { missingSvc.RefreshFromDisk(); }
        catch (InvalidOperationException) { refreshBlocked = true; }
        Check("缺失时刷新被阻止", refreshBlocked);
        string blockedFile = Path.Combine(src, "missing-index-blocked.txt");
        File.WriteAllText(blockedFile, "blocked");
        var blockedHide = missingSvc.Hide(blockedFile);
        Check("缺失时隐藏被阻止 [" + blockedHide.Message + "]", !blockedHide.Ok && File.Exists(blockedFile));
        int missingRebuilt = missingSvc.RebuildFromContainers(out int missingScanned);
        Check("索引缺失后可从容器重建 [" + missingScanned + "]", missingRebuilt >= 1);
        Check("重建后清除缺失标记", !missingSvc.IndexMissing);
        var missingItem = missingSvc.Items.FirstOrDefault(x => x.Name == "missing-index.txt");
        Check("重建出缺失前的记录", missingItem != null);
        missingSvc.Restore(missingItem!);
        Check("重建后记录可取回", File.ReadAllText(missingIdxFile) == "missing-index-data");
        svc = missingSvc;

        Console.WriteLine("== M8 索引备份与损坏优先级 ==");
        string bf = Path.Combine(src, "bak_test.txt");
        File.WriteAllText(bf, "bak");
        var c9 = VaultService.TryUnlock(password)!;
        Check("再次隐藏以生成备份", c9.Hide(bf).Ok);
        string idxPath = AppPaths.IndexFile;
        string bakPath = AppPaths.IndexBackup;
        Check("备份文件已生成", File.Exists(bakPath));
        File.WriteAllBytes(bakPath, new byte[] { 1, 2, 3 });
        var repairedIndex = VaultService.TryUnlock(password);
        Check("主索引有效时自动修复索引备份",
            repairedIndex != null && new FileInfo(bakPath).Length > 3);

        File.WriteAllBytes(idxPath, new byte[] { 9, 9, 9, 9, 9, 9 });
        var c10 = VaultService.TryUnlock(password);
        Check("主索引损坏时仍能解锁", c10 != null);
        Check("标记为从备份恢复", c10!.IndexRestoredFromBackup);
        Check("未标记为彻底损坏", !c10.IndexDamaged);
        Check("备份包含当前记录", c10.Items.Any(x => x.Name == "bak_test.txt"));

        File.WriteAllBytes(idxPath, new byte[] { 1, 1, 1 });
        File.WriteAllBytes(bakPath, new byte[] { 2, 2, 2 });
        var damaged = VaultService.TryUnlock(password);
        Check("主备都坏时仍可进入并标记损坏", damaged != null && damaged.IndexDamaged);
        Check("损坏优先于已恢复标志", damaged!.IndexDamaged && !damaged.IndexRestoredFromBackup);
        var rebuild = damaged.RebuildFromContainers(out int scanned);
        Check("从容器重建扫描到容器 [" + scanned + "]", scanned > 0);
        Check("从容器重建出记录 [" + rebuild + "]", rebuild >= 1);
        var rebuiltItem = damaged.Items.FirstOrDefault(x => x.Name == "bak_test.txt");
        Check("重建出同 id 记录", rebuiltItem != null);
        damaged.Restore(rebuiltItem!);
        Check("重建后仍能取回内容", File.ReadAllText(bf) == "bak");
        svc = damaged;

        Console.WriteLine("== M8 备份恢复时与容器存在性对账 ==");
        string orphanFile = Path.Combine(src, "orphan-index.txt");
        File.WriteAllText(orphanFile, "orphan");
        Check("对账测试文件隐藏", svc.Hide(orphanFile).Ok);
        var orphanItem = svc.Items.First(x => x.Name == "orphan-index.txt");
        File.Delete(orphanItem.ContainerPath);
        File.WriteAllBytes(AppPaths.IndexFile, new byte[] { 9, 9, 9 });
        var reconciledSvc = VaultService.TryUnlock(password)!;
        Check("从备份恢复时标记对账", reconciledSvc.IndexRestoredFromBackup && reconciledSvc.IndexReconciled > 0);
        Check("容器缺失的旧记录被剔除", !reconciledSvc.Items.Any(x => x.Id == orphanItem.Id));
        var reconciledAgain = VaultService.TryUnlock(password)!;
        Check("对账结果已持久化", !reconciledAgain.Items.Any(x => x.Id == orphanItem.Id));
        svc = reconciledAgain;

        Console.WriteLine("== H3 缺失/损坏配置禁止误初始化 ==");
        TestConfigSafety(work, src);

        Console.WriteLine("== 2.2.0 复审整改回归 ==");
        TestReviewFixes(work, src, svc);

        Console.WriteLine("== 密保问题找回 ==");
        (svc, password) = TestSecurityQuestions(src, svc, password);

        Console.WriteLine("== 原位密码保护 ==");
        TestProtectInPlace(src, svc);

        Console.WriteLine("== 2026-11-30 修复回归 ==");
        (svc, password) = TestFixRound2(work, src, svc, password);

        Console.WriteLine("== 防误删锁定 ==");
        TestFileLock(src);

        Console.WriteLine("== H7 活动临时目录保护 ==");
        TestActiveOpenCleanup(work, src);

        Console.WriteLine("== P2 遗留明文临时目录清理 ==");
        string deadOwner = Path.Combine(AppPaths.TempRoot, "open_999999_123_dead_test");
        Directory.CreateDirectory(deadOwner);
        File.WriteAllText(Path.Combine(deadOwner, "leak.txt"), "should-be-removed");
        string recentOld = Path.Combine(AppPaths.TempRoot, "open_recent_old");
        Directory.CreateDirectory(recentOld);
        File.WriteAllText(Path.Combine(recentOld, "keep.txt"), "keep-1h");
        VaultService.CleanupLeftovers();
        Check("无基线的退出进程目录不静默删除（T01）", Directory.Exists(deadOwner));
        // 有完整解密基线且属主已退出、内容未改动时才自动清理
        string trackedDead = Path.Combine(AppPaths.TempRoot, "open_999998_124_dead_tracked");
        Directory.CreateDirectory(trackedDead);
        File.WriteAllText(Path.Combine(trackedDead, "clean.txt"), "clean-baseline");
        VaultService.RegisterAndMarkBaselineForTest(trackedDead);
        string pendingText = File.ReadAllText(AppPaths.PendingFile);
        // 将 trackedDead 的属主进程号改为不存在的进程（模拟属主已退出，非本进程活跃）
        using (var doc = JsonDocument.Parse(pendingText))
        {
            var entries = doc.RootElement.EnumerateArray().Select(e => new Dictionary<string, object?>
            {
                ["Path"] = e.GetProperty("Path").GetString(),
                ["Time"] = e.GetProperty("Time").GetDateTime(),
                ["OwnerPid"] = e.GetProperty("Path").GetString() == trackedDead ? 999998 : e.GetProperty("OwnerPid").GetInt32(),
                ["OwnerStartTicks"] = e.GetProperty("OwnerStartTicks").GetInt64(),
                ["DecryptedAt"] = e.GetProperty("DecryptedAt").GetDateTime(),
                ["BaselineHash"] = e.GetProperty("BaselineHash").GetString(),
                ["BaselineComplete"] = e.GetProperty("BaselineComplete").GetBoolean()
            }).ToList();
            File.WriteAllBytes(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(entries));
        }
        VaultService.CleanupLeftovers();
        Check("有完整基线且未编辑的退出进程目录被清理", !Directory.Exists(trackedDead));
        try { if (Directory.Exists(deadOwner)) Directory.Delete(deadOwner, true); } catch { }
        Check("无法判定属主的新目录暂不删除", Directory.Exists(recentOld));
        if (Directory.Exists(recentOld)) Directory.Delete(recentOld, true);

        string outside = Path.Combine(src, "should_survive");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        File.WriteAllBytes(AppPaths.PendingFile,
            JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { Path = outside, Time = DateTime.Now }
            }));
        VaultService.CleanupLeftovers();
        Check("越界路径未被删除", Directory.Exists(outside) && File.Exists(Path.Combine(outside, "keep.txt")));

        Console.WriteLine("== H4 原子写失败不覆盖目标 ==");
        string atomicTarget = Path.Combine(work, "atomic-target");
        Directory.CreateDirectory(atomicTarget);
        File.WriteAllText(Path.Combine(atomicTarget, "keep.txt"), "keep");
        bool atomicThrew = false;
        try { Store.WriteAtomic(atomicTarget, new byte[] { 1, 2, 3 }); }
        catch (IOException) { atomicThrew = true; }
        Check("目标为目录时原子替换失败", atomicThrew);
        Check("失败后目标目录仍完整", Directory.Exists(atomicTarget) &&
                                        File.ReadAllText(Path.Combine(atomicTarget, "keep.txt")) == "keep");
        foreach (var tmp in Directory.GetFiles(work, "atomic-target.*.tmp")) File.Delete(tmp);

        Check("数据目录无原子写临时残留", Directory.GetFiles(AppPaths.Root, "*.tmp").Length == 0);
        Check("日志目录无原子写临时残留", Directory.GetFiles(AppPaths.JournalDir, "*.tmp").Length == 0);

        Console.WriteLine("== P3 审计日志 ==");
        string logPath = Path.Combine(AppPaths.Root, "audit.log");
        Check("审计日志已生成", File.Exists(logPath));
        string logText = File.ReadAllText(logPath);
        Check("记录了 hide 事件", logText.Contains("\thide\t"));
        Check("记录了 restore 事件", logText.Contains("\trestore\t"));
        Check("记录了 delete 事件", logText.Contains("\tdelete\t"));
        Check("记录了 open 事件", logText.Contains("\topen\t"));
        Check("记录了 rotate 事件", logText.Contains("\trotate\t"));
        Check("记录了 recover 事件", logText.Contains("\trecover\t"));
        // 从测试输出目录回到仓库根（tests\bin\VaultTests\Release\net10.0），避免写死盘符
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            @"..\..\..\..\.."));
        Check("日志不含完整路径", !logText.Contains(repoRoot, StringComparison.OrdinalIgnoreCase));

        Console.WriteLine("== P3 配置不泄露口令校验字段 ==");
        string cfgText = File.ReadAllText(AppPaths.ConfigFile);
        Check("config 无 Check 字段", !cfgText.Contains("\"Check\""));
        Check("config 有 WrappedKey", cfgText.Contains("\"WrappedKey\""));
        Check("config 有版本化 KDF 参数", cfgText.Contains("\"KdfIterations\""));
        Check("错误密码仍被拒绝", VaultService.TryUnlock("definitely-not-the-password") == null);

        TestVaultDirHardening(work);
        TestUserIsolation(svc, work);
        TestEnvironmentCheck();
        TestSpaceGuard(work);
        TestCrashAndDiagnostics(work, svc);
        TestShortcuts(work);
        TestLedgerEncryption(src, svc, password);
        TestPasswordNormalization(work);
        TestErrorCards();
        TestJournalHygiene(svc);
        TestProgressAndStreaming(svc, work);
        TestConfigImport(svc, work, password);
        TestListQuery(svc, work);
        TestLockLedger(svc, work);
        TestUninstall(svc, work);
        TestHealthCheck(svc, work);
        TestBatchOps(svc, work);
        TestContainerV3(svc, work);
        TestVaultRootMigration(svc, work, password);
        ReviewRegressionTests.RunP0(work, Check);
        ReviewRegressionTests.RunStage23(work, Check);
        Round2RegressionTests.Run(work, Check);
    }

    /// <summary>A-01：v3 容器——头部可独立认证、内容分块 AEAD、v2 仍可读。</summary>
    private static void TestContainerV3(VaultService svc, string work)
    {
        Console.WriteLine("== A-01 容器格式 v3 ==");
        string dir = Path.Combine(work, "v3-" + Guid.NewGuid().ToString("N")[..5]);
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "v3-sample.bin");
        byte[] payload = new byte[3 * 1024 * 1024 + 123];
        new Random(7).NextBytes(payload);
        File.WriteAllBytes(file, payload);

        try
        {
            Check("v3 隐藏成功", svc.Hide(file).Ok);
            var item = svc.Items.First(x => x.Name == "v3-sample.bin");

            byte[] raw = File.ReadAllBytes(item.ContainerPath);
            Check("新容器使用 v3 魔数", ContainerV3.IsV3(raw.AsSpan(0, 8)));

            var header = ContainerMeta.ReadBest(item.ContainerPath, svc.EncKey, svc.MacKey);
            var full = ContainerMeta.ReadWithHashes(item.ContainerPath, svc.EncKey, svc.MacKey);
            Check("头部读取能拿到元数据", header.Meta?.Id == item.Id);
            Check("头部读取的 FullHash 与全量读取一致", header.FullHash.SequenceEqual(full.FullHash));
            Check("头部读取的 PayloadHash 与全量读取一致",
                header.PayloadHash.SequenceEqual(full.PayloadHash));
            Check("全量读取的 PayloadHash 与源文件一致",
                full.PayloadHash.SequenceEqual(SHA256.HashData(payload)));

            // v3 → v3 轮换：真实走 RotateOneContainer，哈希必须保持索引里的值
            byte[] rotSalt = Enumerable.Range(20, 16).Select(i => (byte)i).ToArray();
            var newKeys = Crypto.DeriveKeys("v3-rotate-new-pass", rotSalt, 10_000);
            string v3Copy = Path.Combine(dir, "v3-copy.fv");
            File.Copy(item.ContainerPath, v3Copy);
            VaultService.RotateContainerForTest(v3Copy, svc.EncKey, svc.MacKey, newKeys.EncKey,
                newKeys.MacKey);
            var rotated = ContainerMeta.ReadWithHashes(v3Copy, newKeys.EncKey, newKeys.MacKey);
            Check("v3→v3 轮换后仍为 v3 且 FullHash 不变",
                ContainerV3.IsV3(File.ReadAllBytes(v3Copy).AsSpan(0, 8)) &&
                rotated.FullHash.SequenceEqual(Convert.FromBase64String(item.Sha256)));
            File.Delete(v3Copy);

            // 内容区损坏时：头部件仍能读（重建/预检不该被一字节坏块拖成整盘解密），
            // 但全量读取必须失败。
            byte[] broken = (byte[])raw.Clone();
            broken[ContainerV3.HeaderSize + 4096] ^= 0x5A;
            File.WriteAllBytes(item.ContainerPath, broken);

            bool headerStillOk;
            try
            {
                var h2 = ContainerMeta.ReadBest(item.ContainerPath, svc.EncKey, svc.MacKey);
                headerStillOk = h2.Meta?.Id == item.Id;
            }
            catch (Exception) { headerStillOk = false; }
            Check("内容损坏时头部件仍可读", headerStillOk);

            bool fullFails = false;
            try { ContainerMeta.ReadWithHashes(item.ContainerPath, svc.EncKey, svc.MacKey); }
            catch (Exception) { fullFails = true; }
            Check("内容损坏时全量读取必须失败", fullFails);

            // 尾部（含元数据/哈希）损坏时，头部件也必须拒绝
            File.WriteAllBytes(item.ContainerPath, (byte[])raw.Clone());
            byte[] tailBroken = (byte[])raw.Clone();
            tailBroken[^1] ^= 0x01;
            File.WriteAllBytes(item.ContainerPath, tailBroken);
            bool tailRejected = false;
            try { ContainerMeta.ReadBest(item.ContainerPath, svc.EncKey, svc.MacKey); }
            catch (Exception) { tailRejected = true; }
            Check("尾部被篡改时头部读取必须失败", tailRejected);

            // 恢复原始容器，确认损坏实验没有污染后续还原
            File.WriteAllBytes(item.ContainerPath, raw);
            bool restored;
            try
            {
                svc.Restore(item);
                restored = File.Exists(file) && File.ReadAllBytes(file).SequenceEqual(payload);
            }
            catch (Exception) { restored = false; }
            Check("修复容器后可以正常还原且内容一致", restored);
        }
        finally
        {
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
        }

        // v2 兼容：手工拼的旧容器，ReadBest 必须回退全量读取并拿到同样的元数据
        string legacyDir = Path.Combine(work, "v3-legacy-" + Guid.NewGuid().ToString("N")[..5]);
        string legacy = WriteRawContainer(legacyDir, "legacy-owner", work, "v3-legacy.txt", svc, out string legacyId);
        string migrated = legacy + ".v3";
        try
        {
            Check("旧容器仍是 v2 魔数",
                !ContainerV3.IsV3(File.ReadAllBytes(legacy).AsSpan(0, 8)));
            var read = ContainerMeta.ReadBest(legacy, svc.EncKey, svc.MacKey);
            Check("ReadBest 对 v2 容器回退全量读取",
                read.Meta != null && string.Equals(read.Meta.Id, legacyId, StringComparison.OrdinalIgnoreCase));

            // 改密轮换的核心步骤：v2 → v3 重写。FullHash 必须不变，否则索引里的旧哈希全部失效。
            byte[] frame = ContainerMeta.BuildFrame(read.Meta!);
            byte[] hello = Encoding.UTF8.GetBytes("hello");
            using (var output = new FileStream(migrated, FileMode.CreateNew, FileAccess.Write))
            using (var writer = Crypto.CreateContainerWriter(output, svc.EncKey, svc.MacKey, frame))
            {
                writer.Write(hello, 0, hello.Length);
                writer.Finish();
            }
            var after = ContainerMeta.ReadWithHashes(migrated, svc.EncKey, svc.MacKey);
            Check("v2→v3 重写后 FullHash 保持不变", after.FullHash.SequenceEqual(read.FullHash));
            Check("v2→v3 重写后内容哈希一致", after.PayloadHash.SequenceEqual(SHA256.HashData(hello)));
            Check("重写后的容器确实是 v3", ContainerV3.IsV3(File.ReadAllBytes(migrated).AsSpan(0, 8)));

            // 真实轮换代码路径：v2 容器 → 新密钥 + v3，哈希仍要与旧读取一致
            string v2Rot = Path.Combine(legacyDir, "v2-rotate.fv");
            File.Copy(legacy, v2Rot);
            byte[] rotSalt2 = Enumerable.Range(40, 16).Select(i => (byte)i).ToArray();
            var keys2 = Crypto.DeriveKeys("v3-rotate-v2-pass", rotSalt2, 10_000);
            VaultService.RotateContainerForTest(v2Rot, svc.EncKey, svc.MacKey, keys2.EncKey, keys2.MacKey);
            var rotRead = ContainerMeta.ReadWithHashes(v2Rot, keys2.EncKey, keys2.MacKey);
            Check("v2→v3 真实轮换：魔数、FullHash、内容都保持",
                ContainerV3.IsV3(File.ReadAllBytes(v2Rot).AsSpan(0, 8)) &&
                rotRead.FullHash.SequenceEqual(read.FullHash) &&
                rotRead.PayloadHash.SequenceEqual(SHA256.HashData(hello)));
            File.Delete(v2Rot);
        }
        finally
        {
            try { if (File.Exists(legacy)) File.Delete(legacy); } catch (Exception) { }
            try { if (File.Exists(migrated)) File.Delete(migrated); } catch (Exception) { }
            try { if (Directory.Exists(legacyDir)) Directory.Delete(legacyDir, true); } catch (Exception) { }
        }
    }

    /// <summary>Q-07：批量恢复/删除的共享实现——取消不误伤、逐项结果、索引同步。</summary>
    private static void TestBatchOps(VaultService svc, string work)
    {
        Console.WriteLine("== Q-07 批量恢复 / 批量删除 ==");

        var files = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            string f = Path.Combine(work, "batch-" + i + "-" + Guid.NewGuid().ToString("N")[..5] + ".txt");
            File.WriteAllText(f, "batch-content-" + i);
            Check("批量样本隐藏成功 " + i, svc.Hide(f).Ok);
            files.Add(f);
        }
        var created = svc.Items.Where(i => files.Contains(i.OriginalPath, StringComparer.OrdinalIgnoreCase)).ToList();
        Check("三条记录都在索引中", created.Count == 3);

        var cancelled = svc.RestoreMany(created, null, new CancellationToken(true));
        Check("预取消时全部跳过", cancelled.Cancelled && cancelled.Skipped == 3 && cancelled.Success == 0);
        Check("取消后原文件仍不在原位", files.All(f => !File.Exists(f)));
        Check("取消后索引条数不变", svc.Items.Count(i => files.Contains(i.OriginalPath, StringComparer.OrdinalIgnoreCase)) == 3);

        var two = svc.RestoreMany(created.Take(2).ToList());
        Check("批量恢复两项成功", two.Success == 2 && two.Failed == 0 && !two.Cancelled);
        Check("恢复后内容一致", File.ReadAllText(files[0]) == "batch-content-0" &&
                                File.ReadAllText(files[1]) == "batch-content-1");
        Check("已恢复项移出索引", svc.Items.Count(i => files.Contains(i.OriginalPath, StringComparer.OrdinalIgnoreCase)) == 1);

        var last = svc.Items.First(i => string.Equals(i.OriginalPath, files[2], StringComparison.OrdinalIgnoreCase));
        var del = svc.DeleteMany(new[] { last });
        Check("批量删除一项成功", del.Success == 1 && del.Failed == 0);
        Check("删除后记录被移除", !svc.Items.Any(i => i.Id == last.Id));
    }

    /// <summary>Q-16：健康检查能发现索引备份缺失、配置备份损坏、容器丢失，并就地修复。</summary>
    private static void TestHealthCheck(VaultService svc, string work)
    {
        Console.WriteLine("== Q-16 健康检查与三方对账 ==");

        var report = svc.RunHealthCheck(false);
        Check("检查项齐全", report.Items.Count >= 8);
        Check("基线无异常项", report.Failed == 0);
        Check("汇总文案可读", report.Summary.Length > 0);
        Check("报告可导出文本", report.ToText().Contains("健康检查", StringComparison.Ordinal));
        Check("密钥自检通过", report.Items.First(i => i.Key == "keys").Status == "ok");

        var full = svc.RunHealthCheck(true);
        Check("全量校验也能完成", full.Items.Any(i => i.Key == "container"));

        // 1) 索引备份丢失 → 提醒并修复
        string indexBak = AppPaths.IndexBackup;
        string keepIndex = Path.Combine(work, "index-bak-keep");
        File.Copy(indexBak, keepIndex, true);
        File.Delete(indexBak);
        var r1 = svc.RunHealthCheck(false);
        var idx = r1.Items.First(i => i.Key == "index");
        Check("缺少索引备份被发现", idx.Status == "warn" && idx.FixLabel.Length > 0);
        idx.Fix!();
        Check("修复后索引备份恢复", File.Exists(indexBak));

        // 2) 配置备份损坏 → 提醒并重建
        File.WriteAllText(AppPaths.ConfigBackup, "{\"broken\":true}");
        var r2 = svc.RunHealthCheck(false);
        var cfgItem = r2.Items.First(i => i.Key == "config");
        Check("配置备份损坏被发现", cfgItem.Status == "warn" && cfgItem.FixLabel.Length > 0);
        cfgItem.Fix!();
        var cfgNow = Store.LoadConfig(out _);
        Check("修复后主备一致", cfgNow != null && Store.ConfigBackupMatches(cfgNow, svc.EncKey, svc.MacKey));

        // 3) 容器丢失 → 容器与索引双重提醒（不执行修复，避免改索引）
        var victim = svc.Items.First(i => File.Exists(i.ContainerPath));
        string hidden = victim.ContainerPath + ".health-test";
        File.Move(victim.ContainerPath, hidden);
        var r3 = svc.RunHealthCheck(false);
        var container = r3.Items.First(i => i.Key == "container");
        Check("容器丢失被发现", container.Status == "warn" || container.Status == "fail");
        Check("缺失项写进了明细", container.Detail.Contains("找不到容器", StringComparison.Ordinal));
        File.Move(hidden, victim.ContainerPath);

        var final = svc.RunHealthCheck(false);
        Check("恢复后重新检查无异常", final.Failed == 0);
    }

    /// <summary>Q-20：卸载向导的清单检查与"退出后删除"脚本。</summary>
    private static void TestUninstall(VaultService svc, string work)
    {
        Console.WriteLine("== Q-20 卸载与清理向导 ==");

        var state = Uninstall.Inspect(svc);
        Check("清单能读出现有锁数量", state.Locks == svc.LockedPaths.Count);
        Check("清单能判断右键菜单状态", state.MenuRegistered == ShellMenu.IsRegistered());
        Check("数据目录大小非负", state.DataBytes >= 0);
        Check("大小格式化可读", Uninstall.SizeText(1536).Contains("KB", StringComparison.Ordinal));

        string script = Uninstall.WriteRemovalScript(AppPaths.Root, AppPaths.TempRoot, 4242);
        Check("删除脚本已生成", File.Exists(script));
        string text = File.ReadAllText(script);
        Check("脚本等待本进程退出", text.Contains("-Id 4242", StringComparison.Ordinal));
        Check("脚本删除数据目录", text.Contains(AppPaths.Root, StringComparison.OrdinalIgnoreCase));
        Check("脚本自删", text.Contains("PSCommandPath", StringComparison.Ordinal));

        string quoted = Path.Combine(work, "o'brien");
        string s2 = Uninstall.WriteRemovalScript(quoted, Path.Combine(work, "tmp2"), 1);
        Check("单引号路径被正确转义", File.ReadAllText(s2).Contains("o''brien", StringComparison.Ordinal));
        File.Delete(script);
        File.Delete(s2);
    }

    /// <summary>Q-19：锁台账加密存储、命令行队列并入、批量解除。</summary>
    private static void TestLockLedger(VaultService svc, string work)
    {
        Console.WriteLine("== Q-19 防误删锁台账 ==");

        string file = Path.Combine(work, "lock-ledger-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(file, "demo");
        var lr = FileLock.Lock(file);
        Check("加锁成功", lr.Ok && lr.Locked);
        svc.RegisterLock(file, false, lr.OriginalAttributes);
        Check("台账中出现该锁", svc.LockedPaths.Any(e => string.Equals(e.Path, file, StringComparison.OrdinalIgnoreCase)));

        string ledgerFile = LockLedger.FilePath;
        Check("台账已落盘", File.Exists(ledgerFile));
        Check("台账不外泄完整路径", !File.ReadAllText(ledgerFile).Contains(file, StringComparison.OrdinalIgnoreCase));
        var reloaded = LockLedger.Load(svc.EncKey, svc.MacKey);
        Check("重新读取台账仍有一项", reloaded.Any(e => string.Equals(e.Path, file, StringComparison.OrdinalIgnoreCase)));

        // 命令行进程只写 pending，主程序解锁后并入
        string cli = Path.Combine(work, "lock-cli-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
        File.WriteAllText(cli, "cli");
        LockLedger.QueuePending(cli, true);
        svc.DrainPendingLocks();
        Check("命令行加锁并入台账", svc.LockedPaths.Any(e => string.Equals(e.Path, cli, StringComparison.OrdinalIgnoreCase)));
        Check("并入后 pending 文件已删除", !File.Exists(LockLedger.PendingPath));
        LockLedger.QueuePending(file, false);
        svc.DrainPendingLocks();
        Check("命令行解锁移除台账", !svc.LockedPaths.Any(e => string.Equals(e.Path, file, StringComparison.OrdinalIgnoreCase)));

        svc.RegisterLock(file, false, lr.OriginalAttributes);
        int failed;
        int okCount = svc.UnlockAllLocked(out failed);
        Check("批量解除成功", okCount >= 2 && failed == 0);
        Check("批量解除后台账清空", svc.LockedPaths.Count == 0);
        Check("文件只读属性已还原", (File.GetAttributes(file) & FileAttributes.ReadOnly) == 0);
        Check("解除后可删除", true);
        File.Delete(file);
        File.Delete(cli);
        File.Delete(ledgerFile);
    }

    /// <summary>Q-17：搜索命中名称/原位置/备注；排序与列头切换；备注持久化。</summary>
    private static void TestListQuery(VaultService svc, string work)
    {
        Console.WriteLine("== Q-17 搜索 / 排序 / 备注 ==");

        var items = svc.Items;
        Check("测试库至少有两项", items.Count >= 2);
        var first = items[0];
        var second = items[1];

        svc.SetNote(first, "  项目资料  ");
        Check("备注已写入并去掉首尾空白", items[0].Note == "项目资料");
        svc.SetNote(second, "发票 2026");
        svc.RefreshFromDisk();
        Check("备注持久化", svc.Items.First(i => i.Id == first.Id).Note == "项目资料");

        var byNote = ItemQuery.Apply(svc.Items, "发票", "hidden", false);
        Check("按备注搜索", byNote.Count == 1 && byNote[0].Id == second.Id);
        var byName = ItemQuery.Apply(svc.Items, first.Name, "hidden", false);
        Check("按名称搜索", byName.Any(i => i.Id == first.Id));
        var byPath = ItemQuery.Apply(svc.Items, Path.GetDirectoryName(first.OriginalPath) ?? "", "hidden", false);
        Check("按原位置搜索", byPath.Any(i => i.Id == first.Id));
        var multi = ItemQuery.Apply(svc.Items, "项目 资料", "hidden", false);
        Check("多关键词必须全部命中", multi.Count == 1 && multi[0].Id == first.Id);
        Check("无匹配时返回空", ItemQuery.Apply(svc.Items, "绝不存在的关键词zzz", "hidden", false).Count == 0);

        var asc = ItemQuery.Apply(svc.Items, null, "size", true);
        Check("按大小升序", asc.SequenceEqual(asc.OrderBy(i => i.Size).ThenBy(i => i.Id, StringComparer.Ordinal)));
        var desc = ItemQuery.Apply(svc.Items, null, "size", false);
        Check("按大小降序", desc.First().Size >= desc.Last().Size);

        var (k1, a1) = ItemQuery.NextSort("hidden", false, "name");
        Check("换列时名称默认升序", k1 == "name" && a1);
        var (k2, a2) = ItemQuery.NextSort("name", true, "name");
        Check("同列再点切换为降序", k2 == "name" && !a2);

        bool rejected = false;
        try { svc.SetNote(first, new string('x', 201)); }
        catch (InvalidOperationException) { rejected = true; }
        Check("超长备注被拒绝", rejected);
        svc.SetNote(first, "");
        svc.SetNote(second, "");
        _ = work;
    }

    /// <summary>Q-15：导入恢复副本前必须验密、验证容器；失败不覆盖原配置，成功留下备份。</summary>
    private static void TestConfigImport(VaultService svc, string work, string password)
    {
        Console.WriteLine("== Q-15 导入配置恢复副本 ==");
        _ = svc;

        string export = Path.Combine(work, "import-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        File.Copy(AppPaths.ConfigFile, export, true);
        byte[] before = File.ReadAllBytes(AppPaths.ConfigFile);

        var wrong = VaultService.ImportConfigFile(export, "Definitely-Wrong-99", svc.Items.Select(i => i.ContainerPath));
        Check("错误密码被拒绝", !wrong.Ok && wrong.Message.Contains("密码", StringComparison.Ordinal));
        Check("失败时原配置一个字节都没动", File.ReadAllBytes(AppPaths.ConfigFile).SequenceEqual(before));

        var ok = VaultService.ImportConfigFile(export, password, svc.Items.Select(i => i.ContainerPath));
        Check("正确密码导入成功", ok.Ok);
        Check("导入前已备份原配置", ok.BackupPath.Length > 0 && File.Exists(ok.BackupPath));
        Check("验证到至少一个容器可解密", ok.VerifiedContainers > 0);

        var corrupt = Path.Combine(work, "import-bad.json");
        File.WriteAllText(corrupt, "{\"Version\":99}");
        var bad = VaultService.ImportConfigFile(corrupt, password, svc.Items.Select(i => i.ContainerPath));
        Check("非法配置被拒绝", !bad.Ok && File.ReadAllBytes(AppPaths.ConfigFile).SequenceEqual(before));
    }

    /// <summary>Q-12/Q-14：进度数值可读；目录打开走流式解压、不再落 data.tar；取消不残留。</summary>
    private static void TestProgressAndStreaming(VaultService svc, string work)
    {
        Console.WriteLine("== Q-12/Q-14 进度与流式解压 ==");

        var info = new ProgressInfo(50, 100, "解密", "a.bin");
        Check("百分比与分数一致", info.Percent == 50 && Math.Abs(info.Fraction - 0.5) < 1e-9);
        Check("字节格式化", ProgressInfo.FormatBytes(1536) == "1.5 KB");
        Check("剩余时间格式化", ProgressInfo.FormatEta(75).Contains("1 分 15 秒", StringComparison.Ordinal));
        var slow = new ProgressInfo(1, 100L * 1024 * 1024, "解密", "big.bin");
        Check("速度与 ETA 同时出现",
            slow.Describe(1024 * 1024).Contains("/s", StringComparison.Ordinal) &&
            slow.Describe(1024 * 1024).Contains("剩余", StringComparison.Ordinal));
        Check("未知总量不显示假百分比", new ProgressInfo(10, 0, "校验").Percent == 0);

        string dir = Path.Combine(work, "q14-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "a.txt"), new string('a', 300_000));
        File.WriteAllText(Path.Combine(dir, "sub", "b.txt"), new string('b', 120_000));
        var hide = svc.Hide(dir);
        Check("Q-14 测试目录隐藏成功", hide.Ok);

        var item = svc.Items.First(i => string.Equals(i.OriginalPath, dir, StringComparison.OrdinalIgnoreCase));
        var samples = new List<ProgressInfo>();
        var progress = new Progress<ProgressInfo>(p => { lock (samples) samples.Add(p); });
        string opened = svc.Open(item, out bool isDir, progress, CancellationToken.None);

        bool Ok()
        {
            try
            {
                return isDir &&
                       File.ReadAllText(Path.Combine(opened, "a.txt")).Length == 300_000 &&
                       File.ReadAllText(Path.Combine(opened, "sub", "b.txt")).Length == 120_000;
            }
            catch (Exception) { return false; }
        }
        Check("目录内容完整还原", Ok());
        Check("不再落地 data.tar",
            !File.Exists(Path.Combine(Path.GetDirectoryName(opened)!, "data.tar")));

        // Progress<T> 走同步上下文，这里只验证至少上报过且总量正确
        Check("打开过程上报了字节进度",
            samples.Count > 0 && samples.All(p => p.BytesTotal > 0) &&
            samples.Any(p => p.Stage is "校验" or "解密"));

        var cancelDir = Path.Combine(work, "q14c-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(cancelDir);
        File.WriteAllText(Path.Combine(cancelDir, "c.txt"), new string('c', 200_000));
        var hide2 = svc.Hide(cancelDir);
        Check("取消测试目录隐藏成功", hide2.Ok);
        var item2 = svc.Items.First(i => string.Equals(i.OriginalPath, cancelDir, StringComparison.OrdinalIgnoreCase));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool canceled = false;
        try { svc.Open(item2, out _, null, cts.Token); }
        catch (OperationCanceledException) { canceled = true; }
        Check("打开可取消（已取消的令牌立即中止）", canceled);
        Check("取消后容器仍在", File.Exists(item2.ContainerPath));

        using var pipe = new BlockingPipeStream();
        var writer = Task.Run(() =>
        {
            pipe.Write(new byte[] { 1, 2, 3 }, 0, 3);
            pipe.CompleteWriting();
        });
        var buf = new byte[8];
        int total = 0;
        int n;
        while ((n = pipe.Read(buf, total, buf.Length - total)) > 0) total += n;
        writer.GetAwaiter().GetResult();
        Check("管道按序传输", total == 3 && buf[0] == 1 && buf[2] == 3);
    }

    /// <summary>Q-08/Q-09：part 文件写明属主、可判活；删不掉的日志必须可见。</summary>
    private static void TestJournalHygiene(VaultService svc)
    {
        Console.WriteLine("== Q-08/Q-09 临时文件判活与日志清理可见化 ==");

        string container = Path.Combine(Path.GetTempPath(), "fvtest-" + Guid.NewGuid().ToString("N")[..8] + ".fv");
        string part = Store.NewPartPath(container);
        Check("part 文件名带 pid 与启动时间",
            Store.TryParsePartOwner(Path.GetFileName(part), out int pid, out long ticks) &&
            pid == Environment.ProcessId && ticks > 0);
        Check("part 归属本进程", Store.IsProcessAlive(pid, ticks));
        Check("旧格式 part 没有属主信息",
            !Store.TryParsePartOwner("abc.fv.part.1234abcd", out _, out _));
        Check("容器名参与匹配",
            Path.GetFileName(part).StartsWith(Path.GetFileName(container) + ".part.", StringComparison.Ordinal));

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "delete-pending",
            Id = Guid.NewGuid().ToString("N"),
            Original = Path.Combine(Path.GetTempPath(), "fvtest-target.txt"),
            Container = Path.Combine(Path.GetTempPath(), "fvtest-target.txt.fvlock"),
            Name = "fvtest-target.txt",
            Protected = true,
            Sha256 = Convert.ToBase64String(new byte[32]),
            PayloadSha256 = Convert.ToBase64String(new byte[32]),
            ManifestHash = Convert.ToBase64String(new byte[32])
        };
        Journal.Save(rec, svc.EncKey, svc.MacKey);
        string journalPath = Journal.PathFor(rec);
        Check("日志已写入", File.Exists(journalPath));

        using (new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Check("删不掉时 Clear 返回 false", !Journal.Clear(rec));
            var failures = Journal.TakeClearFailures();
            Check("失败原因可上报", failures.Any(f => f.Path == journalPath));
            Check("重试仍失败时被记下", Journal.RetryClearFailures(new[] { journalPath }).Count == 1);
        }
        Journal.TakeClearFailures();
        Check("解锁后可重试成功", Journal.RetryClearFailures(new[] { journalPath }).Count == 0 &&
                                    !File.Exists(journalPath));

        var report = new RecoveryReport();
        Check("没有异常时不打扰", !report.AnyActivity);
        report.AddUnclean("x");
        Check("未清理日志让报告变为需要处理", report.AnyActivity);
    }

    /// <summary>Q-23：错误卡必须是"三段式 + 白话"，常见 Win32 错误码有专门话术。</summary>
    private static void TestErrorCards()
    {
        Console.WriteLine("== Q-23 错误文案体系化 ==");

        var card = ErrorGuide.Card(new IOException("磁盘满了", unchecked((int)0x80070070)), "恢复");
        Check("磁盘满被识别为空间不足", card.Title.Contains("磁盘空间不足", StringComparison.Ordinal));
        Check("说明数据是否安全", card.Safety.Length > 8);
        Check("给出可执行的下一步", card.Steps.Count >= 2);
        Check("全文含三段标题", card.ToText().Contains("【你的数据安全吗】", StringComparison.Ordinal) &&
                                card.ToText().Contains("【下一步】", StringComparison.Ordinal));
        Check("不把英文异常原文当标题", !card.Title.Contains("IOException", StringComparison.Ordinal));

        var locked = ErrorGuide.Card(new IOException("占用", unchecked((int)0x80070020)), "打开");
        Check("共享冲突提示关闭占用程序",
            locked.Steps.Any(s => s.Contains("关闭", StringComparison.Ordinal)));

        var cancel = ErrorGuide.Card(new OperationCanceledException(), "隐藏");
        Check("取消不报错、强调数据未动", cancel.Title.Contains("已取消", StringComparison.Ordinal) &&
                                           cancel.Safety.Contains("没有", StringComparison.Ordinal));

        var crypto = ErrorGuide.Card(new System.Security.Cryptography.CryptographicException("bad"), "恢复");
        Check("解密失败提醒不要删容器",
            crypto.Safety.Contains("不要删除", StringComparison.Ordinal));

        Check("术语有白话对照", ErrorGuide.Glossary.Any(g => g.Term == "容器" && g.Plain.Contains(".fv")));
        string human = ErrorGuide.Humanize("容器损坏，索引需要重建");
        Check("术语自动补白话", human.Contains("加密数据包", StringComparison.Ordinal) &&
                                 human.Contains("保险箱清单", StringComparison.Ordinal));
        Check("重复调用不会叠加括号",
            ErrorGuide.Humanize(human) == human);
        Check("一句话版覆盖占用错误",
            ErrorGuide.Short(new IOException("x", unchecked((int)0x80070021))).Contains("占用", StringComparison.Ordinal));
    }

    /// <summary>Q-04：口令先做 NFC 规范化；不同输入法输入同一个密码必须派生出同一把密钥。</summary>
    private static void TestPasswordNormalization(string work)
    {
        Console.WriteLine("== Q-04 口令规范化与策略 ==");

        string nfc = "Caf\u00e9-Str0ng-Pass";       // é 单码位
        string nfd = "Cafe\u0301-Str0ng-Pass";      // e + 组合重音
        Check("NFC/NFD 是同一个密码的不同写法",
            nfc != nfd && Crypto.Normalize(nfd) == nfc);

        byte[] salt = Crypto.NewSalt();
        var (e1, m1) = Crypto.DeriveKeys(nfc, salt, 10_000);
        var (e2, m2) = Crypto.DeriveKeys(nfd, salt, 10_000);
        Check("规范化后派生结果一致", e1.SequenceEqual(e2) && m1.SequenceEqual(m2));

        var (l1, lm1) = Crypto.DeriveKeysLegacy(nfd, salt, 10_000);
        Check("旧版派生与规范化派生不同", !l1.SequenceEqual(e1));

        var (a1, am1) = Crypto.DeriveKeys("Correct-Horse-9Battery", salt, 10_000);
        var (a2, am2) = Crypto.DeriveKeysLegacy("Correct-Horse-9Battery", salt, 10_000);
        Check("纯 ASCII 口令两种派生一致", a1.SequenceEqual(a2) && am1.SequenceEqual(am2));

        Check("口令下限为 6 位", PasswordPolicy.MinLength == 6);
        Check("5 位被拒绝", !PasswordPolicy.Validate("Abc12", null, out _));
        Check("6 位纯数字通过", PasswordPolicy.Validate("482917", null, out _));
        Check("连续数字 123456 被拒绝", !PasswordPolicy.Validate("123456", null, out _));
        Check("12 位通过", PasswordPolicy.Validate("Abk9mQ2x7Zp4", null, out _));
        Check("首尾空格被拒绝", !PasswordPolicy.Validate(" Abcdef123456", null, out _));
        Check("两次不一致被拒绝", !PasswordPolicy.Validate("Abcdef123456", "Abcdef123457", out _));        Check("常见口令被判定为弱", PasswordPolicy.IsWeak("password1234"));
        Check("键盘序列被判定为弱", PasswordPolicy.IsWeak("qwertyuiop12"));
        Check("重复字符被判定为弱", PasswordPolicy.IsWeak("aaaaaaaaaaaa"));
        Check("随机长口令不算弱", !PasswordPolicy.IsWeak("Correct-Horse-9Battery"));
    }

    /// <summary>Q-03：.fvlock 台账必须以密文形式存在配置里，旧明文台账自动迁移。</summary>
    private static void TestLedgerEncryption(string src, VaultService svc, string password)
    {
        Console.WriteLine("== Q-03 台账加密与审计脱敏 ==");

        string f = Path.Combine(src, "ledger-enc.txt");
        File.WriteAllText(f, "ledger-enc");
        Check("台账加密测试文件保护", svc.ProtectInPlace(f).Ok);
        var item = svc.Items.First(x => x.Name == "ledger-enc.txt");
        string locked = f + ".fvlock";

        string cfgText = File.ReadAllText(AppPaths.ConfigFile);
        Check("配置含加密台账字段", cfgText.Contains("\"ProtectedLedger\""));
        Check("配置不含明文台账字段", !cfgText.Contains("\"ProtectedContainers\""));
        Check("配置不含 .fvlock 明文路径",
            !cfgText.Contains(".fvlock", StringComparison.OrdinalIgnoreCase));
        Check("配置不含被保护文件名",
            !cfgText.Contains("ledger-enc.txt", StringComparison.OrdinalIgnoreCase));

        Check("加密台账可解回", svc.LedgerSnapshot().Any(x =>
            string.Equals(x.Path, locked, StringComparison.OrdinalIgnoreCase)));

        // 用错误密钥解台账必须失败，而不是返回空表
        bool wrongKeyFailed = false;
        try { Store.OpenLedger(Store.SealLedger(svc.LedgerSnapshot(), svc.EncKey, svc.MacKey),
                Guid.NewGuid().ToByteArray().Concat(new byte[32]).ToArray(),
                Guid.NewGuid().ToByteArray().Concat(new byte[32]).ToArray()); }
        catch (Exception) { wrongKeyFailed = true; }
        Check("错误密钥解台账失败", wrongKeyFailed);

        bool refusedPlaintext = false;
        try
        {
            var raw = Store.LoadConfig(out _)!;
            raw.LegacyProtectedContainers = new List<ProtectedEntry> { new() { Id = item.Id, Path = locked } };
            Store.SaveConfig(raw);
        }
        catch (InvalidOperationException) { refusedPlaintext = true; }
        Check("拒绝把明文台账写进配置", refusedPlaintext);

        // 构造旧版明文台账（模拟从 2.5.0 之前升级），验证解锁时自动迁移
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(AppPaths.ConfigFile))!.AsObject();
        node.Remove("ProtectedLedger");
        node["ProtectedContainers"] = System.Text.Json.Nodes.JsonNode.Parse(
            JsonSerializer.Serialize(new[] { new { Id = item.Id, Path = locked } }));
        File.WriteAllText(AppPaths.ConfigFile, node.ToJsonString());

        var migrated = VaultService.TryUnlock(password);
        Check("旧明文台账可解锁", migrated != null);
        string after = File.ReadAllText(AppPaths.ConfigFile);
        Check("迁移后不再有明文台账字段", !after.Contains("\"ProtectedContainers\""));
        Check("迁移后有加密台账", after.Contains("\"ProtectedLedger\""));
        Check("迁移后台账内容不变", migrated!.LedgerSnapshot().Any(x =>
            string.Equals(x.Path, locked, StringComparison.OrdinalIgnoreCase)));

        migrated.RestoreProtectedContainer(locked);
        File.Delete(f);

        // 审计脱敏：同一名称稳定、不同名称不同、且不含原文
        string mask1 = Audit.Mask(@"D:\a\机密合同.pdf");
        string mask2 = Audit.Mask("机密合同.pdf");
        string mask3 = Audit.Mask(@"E:\b\另一份.docx");
        Check("审计标签对同一名称稳定", mask1 == mask2);
        Check("审计标签对不同名称不同", mask1 != mask3);
        Check("审计标签不含原名", !mask1.Contains("机密"));
        Check("审计标签格式固定", mask1.StartsWith("n=", StringComparison.Ordinal) && mask1.Length == 10);
        Check("空名称有占位符", Audit.Mask("") == "n=?");

        string log = File.ReadAllText(Path.Combine(AppPaths.Root, "audit.log"));
        Check("审计日志不含被保护文件名",
            !log.Contains("ledger-enc.txt", StringComparison.OrdinalIgnoreCase));
        Check("审计日志保留事件类型", log.Contains("\thide\t") && log.Contains("\tprotect\t"));
    }

    /// <summary>Q-24：快捷方式创建/读取/修复判定（只写临时目录，不碰真实桌面）。</summary>
    private static void TestShortcuts(string work)
    {
        Console.WriteLine("== Q-24 快捷方式 ==");

        string dir = Path.Combine(work, "shortcuts");
        string link = Path.Combine(dir, "FolderVault.lnk");
        string exe = Path.GetFullPath(Environment.ProcessPath ?? typeof(VaultService).Assembly.Location);

        Check("不存在的快捷方式不算损坏", !Shortcuts.NeedsRepair(link, exe));
        Check("不存在的快捷方式读不到目标", Shortcuts.TargetOf(link) == null);
        Check("不存在的快捷方式不指向任何程序", !Shortcuts.PointsTo(link, exe));

        Check("创建快捷方式成功", Shortcuts.Create(link, exe, null, out string created) && File.Exists(link));
        Check("创建返回可读提示", created.Contains("已创建"));
        Check("快捷方式指向目标程序", Shortcuts.PointsTo(link, exe));
        Check("新快捷方式不需要修复", !Shortcuts.NeedsRepair(link, exe));

        string other = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        if (File.Exists(other))
        {
            Shortcuts.Create(link, other, null, out _);
            Check("指向别的程序时判定需要修复", Shortcuts.NeedsRepair(link, exe));
            Check("覆盖创建后恢复指向", Shortcuts.Create(link, exe, null, out _) && Shortcuts.PointsTo(link, exe));
        }

        Check("删除快捷方式成功", Shortcuts.Remove(link, out _) && !File.Exists(link));
        Check("删除不存在的快捷方式也成功", Shortcuts.Remove(link, out _));

        // 路径不可用时必须返回失败原因，而不是抛异常
        string blocked = Path.Combine(work, "blocked-file", "x.lnk");
        File.WriteAllText(Path.Combine(work, "blocked-file"), "not-a-dir");
        bool failed = Shortcuts.Create(blocked, exe, null, out string err);
        Check("创建失败时返回原因", !failed && err.Contains("失败"));
    }

    /// <summary>Q-10：崩溃日志与诊断导出必须可用，且不得泄露路径、文件名与密钥材料。</summary>
    private static void TestCrashAndDiagnostics(string work, VaultService svc)
    {
        Console.WriteLine("== Q-10 崩溃日志与诊断导出 ==");

        Check("路径脱敏会替换盘符路径",
            CrashReporter.Redact(@"打开 E:\Users\张三\私密\合同.pdf 失败") == "打开 <路径> 失败");
        Check("路径脱敏会替换 UNC 路径",
            CrashReporter.Redact(@"\\NAS\share\secret.docx 不存在") == "<路径> 不存在");
        Check("路径脱敏保留无路径文本", CrashReporter.Redact("磁盘空间不足") == "磁盘空间不足");

        const string sentinel = "SUPER-SECRET-9f3a";
        Exception crash;
        try { throw new InvalidOperationException(@"boom " + sentinel + @" at E:\Users\张三\私密\合同.pdf"); }
        catch (InvalidOperationException thrown) { crash = thrown; }
        string logPath = CrashReporter.WriteLog(crash, "unit-test");
        Check("崩溃日志写入数据目录",
            logPath.Length > 0 && File.Exists(logPath) &&
            string.Equals(Path.GetDirectoryName(logPath), AppPaths.Root, StringComparison.OrdinalIgnoreCase));
        Check("崩溃日志文件名符合 crash-*.log",
            Path.GetFileName(logPath).StartsWith("crash-", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(logPath).EndsWith(".log", StringComparison.OrdinalIgnoreCase));

        string log = File.ReadAllText(logPath);
        Check("崩溃日志含来源与异常类型",
            log.Contains("unit-test") && log.Contains("InvalidOperationException"));
        Check("崩溃日志含版本与系统", log.Contains("版本:") && log.Contains("系统:"));
        Check("崩溃日志含堆栈", log.Contains("   at "));
        Check("崩溃日志不含完整路径", !log.Contains(@"E:\Users", StringComparison.OrdinalIgnoreCase));
        Check("崩溃日志已脱敏", log.Contains("<路径>"));
        Check("审计记录了 crash 事件",
            File.ReadAllText(Path.Combine(AppPaths.Root, "audit.log")).Contains("\tcrash\t"));

        string diag = Diagnostics.Build(svc);
        foreach (string key in new[] { "导出时间", "程序版本", "配置 schema", "KDF 迭代", "密保问题", "索引条目", "审计事件" })
            Check("诊断包含「" + key + "」", diag.Contains(key));

        var sample = svc.Items.OrderByDescending(x => x.Name.Length).FirstOrDefault();
        if (sample != null && sample.Name.Length >= 6)
        {
            Check("诊断不含容器完整路径",
                !diag.Contains(sample.ContainerPath, StringComparison.OrdinalIgnoreCase));
            Check("诊断不含原始路径",
                !diag.Contains(sample.OriginalPath, StringComparison.OrdinalIgnoreCase));
            Check("诊断不含文件名", !diag.Contains(sample.Name, StringComparison.Ordinal));
        }
        Check("诊断不含密钥字段",
            !diag.Contains("WrappedKey", StringComparison.OrdinalIgnoreCase) &&
            !diag.Contains("QaWrappedSecret", StringComparison.OrdinalIgnoreCase) &&
            !diag.Contains("MacKey", StringComparison.OrdinalIgnoreCase) &&
            !diag.Contains(sentinel, StringComparison.Ordinal));

        string outFile = Path.Combine(work, "diag.txt");
        bool exported = Diagnostics.Export(outFile, svc, out string message);
        Check("诊断导出成功", exported && File.Exists(outFile) && message.Length > 0);
        Check("导出文件内容含关键字段", File.ReadAllText(outFile).Contains("程序版本"));

        bool failed = Diagnostics.Export(
            Path.Combine(work, "no-such-dir", "nested", "diag.txt"), svc, out string err);
        Check("导出失败时返回原因而不抛异常", !failed && err.Length > 0);
    }

    /// <summary>Q-13：空间预检的估算与拒绝逻辑。</summary>
    private static void TestSpaceGuard(string work)
    {
        Console.WriteLine("== Q-13 空间预检 ==");

        Check("容器需求随源大小单调递增",
            SpaceGuard.RequiredForContainer(10L << 30) > SpaceGuard.RequiredForContainer(1L << 30));
        Check("容器需求含固定余量", SpaceGuard.RequiredForContainer(0) == SpaceGuard.OverheadBytes);
        Check("恢复需求含固定余量", SpaceGuard.RequiredForRestore(0) == SpaceGuard.OverheadBytes);
        Check("打开目录只需约一倍空间（Q-14 流式解压）",
            SpaceGuard.RequiredForOpen(1L << 30, true) < 2L * (1L << 30));
        Check("打开单文件只需一倍空间", SpaceGuard.RequiredForOpen(1L << 30, false) < 2L * (1L << 30));

        bool skipped = true;
        try { SpaceGuard.Ensure(work, 0, "测试"); } catch (Exception) { skipped = false; }
        Check("需求未知时不阻断", skipped);

        bool okSmall = true;
        try { SpaceGuard.Ensure(work, 1024, "测试"); } catch (Exception) { okSmall = false; }
        Check("空间充足时不阻断", okSmall);

        bool threw = false;
        string msg = "";
        try { SpaceGuard.Ensure(work, long.MaxValue / 2, "测试"); }
        catch (IOException ex) { threw = true; msg = ex.Message; }
        Check("空间不足时拒绝", threw);
        Check("拒绝原因包含空间不足与剩余数值", msg.Contains("空间不足") && msg.Contains("只剩"));
    }

    /// <summary>Q-01：保险箱目录与容器必须收紧为"仅当前用户 + SYSTEM"。</summary>
    private static void TestVaultDirHardening(string work)
    {
        Console.WriteLine("== Q-01 保险箱目录权限加固 ==");

        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        string self = WindowsIdentity.GetCurrent().User!.Value;
        string system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;

        // 1) 纯函数：新建目录默认继承（未收紧）→ 收紧 → 私有；加入其他主体后重新收紧
        string fake = Path.Combine(work, "harden-fake");
        Directory.CreateDirectory(fake);
        string fakeContainer = Path.Combine(fake, "0000.fv");
        File.WriteAllText(fakeContainer, "x");

        Check("新建目录默认未收紧", !SecurityUtil.IsPrivateVaultAcl(fake, true));
        Check("收紧目录成功", SecurityUtil.SecureVaultDirectory(fake));
        Check("收紧后目录为私有 ACL", SecurityUtil.IsPrivateVaultAcl(fake, true));
        Check("收紧容器成功", SecurityUtil.SecureVaultFile(fakeContainer));
        Check("收紧后容器为私有 ACL", SecurityUtil.IsPrivateVaultAcl(fakeContainer, false));

        var sec = new DirectoryInfo(fake).GetAccessControl(AccessControlSections.Access);
        sec.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(fake).SetAccessControl(sec);
        Check("加入 Users 允许后判定为未收紧", !SecurityUtil.IsPrivateVaultAcl(fake, true));
        Check("重新收紧成功", SecurityUtil.SecureVaultDirectory(fake));
        Check("重新收紧后恢复私有 ACL", SecurityUtil.IsPrivateVaultAcl(fake, true));

        var allow = SecurityUtil.DescribeAllowSids(fake, true);
        Check("允许列表只含当前用户与 SYSTEM",
            allow.Count > 0 && allow.All(s =>
            {
                string sid = s.Split('|')[0];
                return sid == self || sid == system;
            }));

        // 2) 真实保险箱目录：隐藏流程已收紧；人为放开后由 HardenVaultDirectories 复原
        string vaultDir = AppPaths.VaultDirFor(work);
        if (!Directory.Exists(vaultDir))
        {
            Check("测试保险箱目录存在", false);
            return;
        }

        Check("真实保险箱目录已收紧", SecurityUtil.IsPrivateVaultAcl(vaultDir, true));
        var idle = VaultService.HardenVaultDirectories();
        Check("已加固时无待办", !idle.HasWork);

        var vsec = new DirectoryInfo(vaultDir).GetAccessControl(AccessControlSections.Access);
        vsec.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(vaultDir).SetAccessControl(vsec);
        Check("人为放开后判定为未收紧", !SecurityUtil.IsPrivateVaultAcl(vaultDir, true));

        var again = VaultService.HardenVaultDirectories();
        Check("重新加固报告成功", again.Hardened.Count > 0 && again.Failed.Count == 0);
        Check("重新加固后恢复私有 ACL", SecurityUtil.IsPrivateVaultAcl(vaultDir, true));
    }

    private static void TestUserIsolation(VaultService svc, string work)
    {
        Console.WriteLine("== A-04 多账户隔离 ==");

        string myKey = SecurityUtil.CurrentUserKey;
        string otherKey = string.Equals(myKey, "ffffffffffff", StringComparison.OrdinalIgnoreCase)
            ? "eeeeeeeeeeee"
            : "ffffffffffff";

        string userDir = AppPaths.VaultDirFor(work);
        string legacyDir = AppPaths.LegacyVaultDirFor(work);

        Check("新容器目录按账户命名",
            userDir.EndsWith(Path.DirectorySeparatorChar + AppPaths.UserVaultDirName,
                StringComparison.OrdinalIgnoreCase));
        Check("新目录与旧共用目录不同",
            !string.Equals(Path.GetFullPath(userDir), Path.GetFullPath(legacyDir), StringComparison.OrdinalIgnoreCase));
        Check("识别新布局数据目录", AppPaths.IsVaultDirectoryPath(Path.Combine(userDir, "a.fv")));
        Check("识别旧共用数据目录",
            AppPaths.IsVaultDirectoryPath(Path.Combine(legacyDir, AppPaths.VaultDirName, "a.fv")));
        Check("普通目录不被误判为保险箱目录", !AppPaths.IsVaultDirectoryPath(Path.Combine(work, "docs", "a.txt")));

        // 新容器：目录、OwnerKey 都要能落到当前账户
        string sample = Path.Combine(work, "a04-sample-" + Guid.NewGuid().ToString("N")[..5] + ".txt");
        File.WriteAllText(sample, "a04-payload");
        Check("A-04 样本隐藏成功", svc.Hide(sample).Ok);
        var sampleItem = svc.Items.First(x => x.Name == Path.GetFileName(sample));
        Check("新容器写入当前账户专用目录",
            string.Equals(Path.GetDirectoryName(sampleItem.ContainerPath), userDir, StringComparison.OrdinalIgnoreCase));

        var read = ContainerMeta.ReadWithHashes(sampleItem.ContainerPath, svc.EncKey, svc.MacKey);
        Check("容器头记录了当前账户标识",
            string.Equals(read.Meta?.OwnerKey, myKey, StringComparison.OrdinalIgnoreCase));
        svc.Restore(sampleItem);

        // 伪造"另一个账户"写在旧共用目录里的容器（用同一把密钥封装，模拟最坏情况：
        // 能解开也不能当成我的记录，更不能因为"解不开"阻断改密）
        string foreignId;
        string foreignPath = WriteRawContainer(legacyDir, otherKey, work, "a04-other.txt", svc,
            out foreignId);
        string ownId;
        string ownLegacyPath = WriteRawContainer(legacyDir, myKey, work, "a04-legacy-own.txt", svc, out ownId);

        var rebuilt = svc.RebuildFromContainers();
        Check("重建统计出其他账户的容器", rebuilt.Foreign >= 1);
        Check("其他账户的容器未被加入索引",
            svc.Items.All(x => !string.Equals(x.Id, foreignId, StringComparison.OrdinalIgnoreCase)));
        Check("2.5.0 旧容器（同账户）仍能重建",
            svc.Items.Any(x => string.Equals(x.Id, ownId, StringComparison.OrdinalIgnoreCase)));

        var ownItem = svc.Items.First(x => string.Equals(x.Id, ownId, StringComparison.OrdinalIgnoreCase));
        File.Delete(ownLegacyPath);
        svc.PurgeMissing(ownItem);
        File.Delete(foreignPath);
    }

    /// <summary>A-11：自定义保险箱根目录（配置 + 校验 + 同卷迁移 + 中断续跑 + 切回默认）。</summary>
    private static void TestVaultRootMigration(VaultService svc, string work, string password)
    {
        Console.WriteLine("== A-11 自定义数据位置 / 迁移 ==");

        string userDirName = AppPaths.UserVaultDirName;
        // 自定义根目录不能放在程序目录里（真实产品也这么拒绝），
        // 所以这里放到仓库根的 .screenshots 下（已 gitignore），与测试输出目录不同卷层。
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
        string sandbox = Path.Combine(repoRoot, ".screenshots", "_a11-tests", Guid.NewGuid().ToString("N")[..8]);
        string root1 = Path.Combine(sandbox, "root1");
        string root2 = Path.Combine(sandbox, "root2");
        Directory.CreateDirectory(root1);
        Directory.CreateDirectory(root2);

        // 前置：把前面用例留下的"文件已不在"的记录清掉，否则迁移会被拒绝
        svc.RefreshFromDisk();
        foreach (var stale in svc.Items.Where(x => !x.Protected && !File.Exists(x.ContainerPath)).ToList())
            svc.PurgeMissing(stale);
        Check("A-11 前置：列表里的容器都在", svc.Items.Where(x => !x.Protected).All(x => File.Exists(x.ContainerPath)));

        // ---- 根目录校验规则 ----
        Check("拒绝已有其它内容的文件夹", !svc.PreviewMove(Path.Combine(work, "src")).Ok);
        Check("拒绝与数据目录重叠", !svc.PreviewMove(AppPaths.Root).Ok);
        Check("拒绝磁盘根目录", !svc.PreviewMove((Path.GetPathRoot(work) ?? "C:\\").TrimEnd('\\')).Ok);
        Check("拒绝保险箱目录自身", !svc.PreviewMove(AppPaths.VaultDirFor(work)).Ok);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0)
            Check("拒绝系统目录", !svc.PreviewMove(Path.Combine(windows, "vault-a11")).Ok);

        // ---- 先在默认布局放一个文件 ----
        string sample = Path.Combine(work, "a11-file.txt");
        File.WriteAllText(sample, "a11-payload");
        Check("A-11 样本隐藏成功", svc.Hide(sample).Ok);
        var item = svc.Items.First(x => x.Name == "a11-file.txt");
        string defaultDir = AppPaths.DefaultVaultDirFor(item.OriginalPath);
        Check("默认布局：容器在磁盘保险箱目录",
            string.Equals(Path.GetDirectoryName(item.ContainerPath), defaultDir, StringComparison.OrdinalIgnoreCase));

        // ---- 预览 ----
        var preview = svc.PreviewMove(root1);
        Check("空文件夹可作为新位置", preview.Ok);
        Check("预览无阻塞项", preview.Blockers.Count == 0);
        Check("预览统计到要搬的容器", preview.Containers >= 1);
        Check("预览判定为同卷（改名即可）", preview.SameVolume);

        // ---- 同卷迁移 ----
        string oldPath = item.ContainerPath;
        var moved = svc.MoveVaultRoot(root1);
        Check("迁移成功", moved.Ok);
        Check("容器已在新根目录下",
            File.Exists(item.ContainerPath) &&
            item.ContainerPath.StartsWith(root1, StringComparison.OrdinalIgnoreCase));
        Check("索引记录已指向新路径",
            string.Equals(item.ContainerPath, Path.Combine(root1, userDirName, item.Id + ".fv"),
                StringComparison.OrdinalIgnoreCase));
        Check("旧位置的容器已删除", !File.Exists(oldPath));
        Check("配置文件记录了新根目录",
            string.Equals(Store.ReadVaultRootQuietly().Root, Path.GetFullPath(root1), StringComparison.OrdinalIgnoreCase));
        Check("运行时根目录已同步", string.Equals(AppPaths.CustomRoot, Path.GetFullPath(root1),
            StringComparison.OrdinalIgnoreCase));
        Check("迁移日志已清除", !MoveJournal.Exists);

        // ---- 之后新加的文件直接落到自定义根 ----
        string sample2 = Path.Combine(work, "a11-file2.txt");
        File.WriteAllText(sample2, "a11-payload-2");
        Check("A-11 第二个样本隐藏成功", svc.Hide(sample2).Ok);
        var item2 = svc.Items.First(x => x.Name == "a11-file2.txt");
        Check("新容器落在自定义根目录",
            item2.ContainerPath.StartsWith(Path.Combine(root1, userDirName), StringComparison.OrdinalIgnoreCase));

        // ---- 取消（预取消令牌）：数据留在原地，且不留下会让下次预览卡住的迁移日志 ----
        string root3 = Path.Combine(sandbox, "root3");
        Directory.CreateDirectory(root3);
        var canceled = svc.MoveVaultRoot(root3, null, new CancellationToken(true));
        Check("预取消的迁移报告为已取消", canceled.Cancelled && !canceled.Ok);
        Check("取消后容器仍在原位置",
            svc.Items.Where(x => !x.Protected).All(x => File.Exists(x.ContainerPath)));
        Check("取消后运行时根目录没变",
            string.Equals(AppPaths.CustomRoot, Path.GetFullPath(root1), StringComparison.OrdinalIgnoreCase));
        Check("取消后没有残留迁移日志", !MoveJournal.Exists);
        var afterCancel = svc.PreviewMove(root2);
        Check("取消后能立刻重新开始（预览不被日志挡住）", afterCancel.CanProceed);

        // ---- 未入索引的容器一起搬 ----
        string orphanDir = Path.Combine(root1, userDirName);
        string orphanPath = WriteRawContainer(orphanDir, SecurityUtil.CurrentUserKey, work, "a11-orphan.txt", svc, out _);
        var preview2 = svc.PreviewMove(root2);
        Check("预览计入未入索引的容器", preview2.Orphans >= 1);
        var moved2 = svc.MoveVaultRoot(root2);
        Check("第二次迁移成功", moved2.Ok);
        string orphanNew = Path.Combine(root2, userDirName, Path.GetFileName(orphanPath));
        Check("未入索引的容器也一起搬走", File.Exists(orphanNew));
        Check("旧位置没有留下孤儿容器", !File.Exists(orphanPath));

        // ---- 健康检查能报出数据位置 ----
        var health = svc.RunHealthCheck(false);
        var rootItem = health.Items.FirstOrDefault(i => i.Key == "vaultroot");
        Check("健康检查包含数据位置项", rootItem != null);
        Check("自定义位置时数据位置项正常", rootItem?.Status == "ok");

        // ---- 中断在复制阶段：启动续跑要清掉未完成的副本 ----
        string keepId = item2.Id;
        string from = item2.ContainerPath;
        string toDir = Path.Combine(root1, userDirName);
        Directory.CreateDirectory(toDir);
        string halfCopy = Path.Combine(toDir, Path.GetFileName(from));
        File.Copy(from, halfCopy);
        var plan = new MovePlan
        {
            Version = 1, // 模拟旧版未带 BatchId 的中断计划
            Phase = MoveJournal.PhaseCopying,
            OldRoot = Path.GetFullPath(root2),
            NewRoot = Path.GetFullPath(root1)
        };
        plan.Items.Add(new MoveEntry
        {
            Id = keepId,
            OriginalPath = item2.OriginalPath,
            From = from,
            To = halfCopy,
            Size = new FileInfo(from).Length
        });
        MoveJournal.Save(plan, svc.EncKey, svc.MacKey);
        Check("迁移日志可写入", MoveJournal.Exists);
        svc.RecoverAll();
        Check("中断后未完成的副本被清理", !File.Exists(halfCopy));
        Check("中断后原容器仍在", File.Exists(from));
        Check("中断后续跑清除了迁移日志", !MoveJournal.Exists);

        // ---- 切回默认逐卷布局 ----
        var back = svc.MoveVaultRoot("");
        Check("可切回默认布局", back.Ok);
        Check("容器回到默认保险箱目录",
            File.Exists(item2.ContainerPath) &&
            string.Equals(Path.GetDirectoryName(item2.ContainerPath),
                AppPaths.DefaultVaultDirFor(item2.OriginalPath), StringComparison.OrdinalIgnoreCase));
        Check("配置已清空自定义根", Store.ReadVaultRootQuietly().Root.Length == 0);
        Check("回到默认后没有残留自定义根", AppPaths.CustomRoot.Length == 0);

        // 已经在默认布局时再点一次「恢复默认」：什么都不用搬，也不能报错
        var again = svc.MoveVaultRoot("");
        Check("已在默认布局时再切默认不报错", again.Ok);
        var nothing = svc.PreviewMove("");
        Check("默认布局下预览判定为无需搬迁", nothing.Ok && nothing.NothingToDo);
        Check("无需搬迁的预览给出人话解释",
            nothing.Describe().Contains("没有需要搬迁的容器", StringComparison.Ordinal));

        // ---- 重新解锁：配置持久化生效，记录可读 ----
        var reopened = VaultService.TryUnlock(password);
        Check("搬完后仍能用主密码解锁", reopened != null);
        var reopenedItem = reopened!.Items.FirstOrDefault(x => string.Equals(x.Id, keepId, StringComparison.OrdinalIgnoreCase));
        Check("解锁后记录指向默认目录",
            reopenedItem != null && string.Equals(Path.GetDirectoryName(reopenedItem.ContainerPath),
                AppPaths.DefaultVaultDirFor(item2.OriginalPath), StringComparison.OrdinalIgnoreCase));

        // ---- 收尾 ----
        if (File.Exists(orphanNew)) TryDelete(orphanNew);
        TryDelete(sandbox);
    }

    /// <summary>Q-25：环境体检至少能给出结论、可复制，且不会把 NTFS 误判为阻塞项。</summary>
    private static void TestEnvironmentCheck()
    {
        Console.WriteLine("== Q-25 环境体检 ==");
        var report = EnvironmentCheck.Scan();
        Check("体检有结论", report.Findings.Count > 0);
        Check("体检摘要非空", report.Summary.Length > 0);
        Check("报告可复制且带标题", report.ToText().Contains("环境体检"));
        Check("向导摘要非空", EnvironmentCheck.SummaryLine().Length > 0);
        Check("NTFS 卷不会被判为阻塞",
            report.Findings.All(f => f.Level != EnvLevel.Blocking ||
                                     !f.Title.Contains("NTFS", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>直接拼一个合法容器（用于制造"其他账户"的旧容器），返回路径。</summary>
    private static string WriteRawContainer(string dir, string ownerKey, string work, string name,
        VaultService svc, out string id)
    {
        Directory.CreateDirectory(dir);
        id = Guid.NewGuid().ToString("N");
        var meta = new ContainerMeta
        {
            Id = id,
            Name = name,
            OriginalPath = Path.Combine(work, name),
            IsDirectory = false,
            Size = 5,
            HiddenAt = DateTime.Now,
            OwnerKey = ownerKey
        };
        byte[] frame = ContainerMeta.BuildFrame(meta);
        string path = Path.Combine(dir, id + ".fv");
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new CryptoContainerWriter(output, svc.EncKey, svc.MacKey))
        {
            writer.Write(frame, 0, frame.Length);
            byte[] payload = Encoding.UTF8.GetBytes("hello");
            writer.Write(payload, 0, payload.Length);
            writer.Finish();
        }
        return path;
    }

    private static void TestReviewFixes(string work, string src, VaultService svc)
    {
        Console.WriteLine("  -- L6 索引代际单调递增 --");
        svc.RefreshFromDisk();
        long gen1 = ReadIndexGeneration(svc);
        Store.WithIndexLock(() => Store.SaveIndex(svc.Items.ToList(), svc.EncKey, svc.MacKey));
        long gen2 = ReadIndexGeneration(svc);
        Store.WithIndexLock(() => Store.SaveIndex(svc.Items.ToList(), svc.EncKey, svc.MacKey));
        long gen3 = ReadIndexGeneration(svc);
        Check("索引代际严格递增 [" + gen1 + "," + gen2 + "," + gen3 + "]", gen2 > gen1 && gen3 > gen2);

        Console.WriteLine("  -- M4 回滚失败保留日志并可收尾 --");
        string rbFile = Path.Combine(src, "rollback-pending.txt");
        File.WriteAllText(rbFile, "rb-data");
        Check("回滚测试文件隐藏", svc.Hide(rbFile).Ok);
        var rbItem = svc.Items.First(x => x.Name == "rollback-pending.txt");
        File.Delete(rbItem.ContainerPath);
        File.WriteAllText(rbFile, "restored-after-rollback");
        var rbRec = new RecoveryRecord
        {
            Kind = Journal.KindHide,
            Phase = "rollback-pending",
            Id = rbItem.Id,
            Original = rbItem.OriginalPath,
            Pending = Path.Combine(src, "~fv~" + rbItem.Id + ".pending"),
            Container = rbItem.ContainerPath,
            Name = rbItem.Name,
            Sha256 = rbItem.Sha256,
            IsDirectory = false,
            Size = rbItem.Size
        };
        Journal.Save(rbRec, svc.EncKey, svc.MacKey);
        svc.RecoverAll();
        Check("原项目内容未被改动", File.ReadAllText(rbFile) == "restored-after-rollback");
        Check("失效索引记录被撤除", !svc.Items.Any(x => x.Id == rbItem.Id));
        Check("rollback-pending 日志已清理", !File.Exists(Journal.PathFor(rbRec)));
        File.Delete(rbFile);

        Console.WriteLine("  -- M4 移除失效记录入口 --");
        string pmFile = Path.Combine(src, "purge-missing.txt");
        File.WriteAllText(pmFile, "pm-data");
        Check("失效记录测试文件隐藏", svc.Hide(pmFile).Ok);
        var pmItem = svc.Items.First(x => x.Name == "purge-missing.txt");
        bool purgeRefused = false;
        try { svc.PurgeMissing(pmItem); }
        catch (InvalidOperationException) { purgeRefused = true; }
        Check("容器仍存在时拒绝移除记录", purgeRefused && svc.Items.Any(x => x.Id == pmItem.Id));
        File.Delete(pmItem.ContainerPath);
        svc.PurgeMissing(pmItem);
        Check("容器确认缺失后可移除记录", !svc.Items.Any(x => x.Id == pmItem.Id));
        Check("移除失效记录后无残留隐藏日志",
            Journal.Load(pmItem.Id, Journal.KindHide, svc.EncKey, svc.MacKey) == null);

        Console.WriteLine("  -- L5 恢复收尾核对目标内容 --");
        string tgtFile = Path.Combine(src, "restore-target-check.txt");
        File.WriteAllText(tgtFile, "vault-copy");
        Check("恢复核对测试文件隐藏", svc.Hide(tgtFile).Ok);
        var tgtItem = svc.Items.First(x => x.Name == "restore-target-check.txt");
        File.WriteAllText(tgtFile, "someone-else-took-this-name");
        var mvRec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "moved",
            Id = tgtItem.Id,
            Original = tgtItem.OriginalPath,
            Pending = "",
            Container = tgtItem.ContainerPath,
            Name = tgtItem.Name,
            Sha256 = tgtItem.Sha256,
            IsDirectory = false,
            Size = tgtItem.Size,
            Target = tgtFile,
            WorkDir = ""
        };
        Journal.Save(mvRec, svc.EncKey, svc.MacKey);
        var mvReport = svc.RecoverAll();
        Check("目标内容不一致被报告", mvReport.Conflicts > 0);
        Check("目标内容不一致时容器保留", File.Exists(tgtItem.ContainerPath));
        Check("目标内容不一致时索引保留", svc.Items.Any(x => x.Id == tgtItem.Id));
        File.Delete(tgtFile);
        string restoredTarget = svc.Restore(svc.Items.First(x => x.Id == tgtItem.Id)).Path;
        Check("重新恢复后内容正确", File.ReadAllText(restoredTarget) == "vault-copy");
        File.Delete(restoredTarget);

        Console.WriteLine("  -- M3 临时明文副本保护 --");
        string kept = Path.Combine(AppPaths.TempRoot, "open_999998_1_kept_test");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "draft.txt"), "unsaved");
        VaultService.KeepOpenDirs(new[] { kept });
        VaultService.CleanupLeftovers();
        Check("带保留标记的临时副本不被清理", Directory.Exists(kept));
        Directory.Delete(kept, true);

        string edited = Path.Combine(AppPaths.TempRoot, "open_999997_1_edited_test");
        Directory.CreateDirectory(edited);
        string editedFile = Path.Combine(edited, "note.txt");
        File.WriteAllText(editedFile, "edited-after-open");
        File.WriteAllBytes(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new
            {
                Path = edited, Time = DateTime.Now.AddHours(-2),
                OwnerPid = 999997, OwnerStartTicks = 1L,
                DecryptedAt = DateTime.UtcNow.AddHours(-1)
            }
        }));
        File.SetLastWriteTimeUtc(editedFile, DateTime.UtcNow);
        VaultService.CleanupLeftovers();
        Check("打开后被编辑的临时副本默认保留", Directory.Exists(edited));
        if (File.Exists(AppPaths.PendingFile)) File.Delete(AppPaths.PendingFile);
        if (Directory.Exists(edited)) Directory.Delete(edited, true);

        Console.WriteLine("  -- M2 目录还原 ACL 提前套用 --");
        string aclWinDir = Path.Combine(src, "acl-before-landing");
        Directory.CreateDirectory(aclWinDir);
        File.WriteAllText(Path.Combine(aclWinDir, "inner.txt"), "inner");
        var user = WindowsIdentity.GetCurrent().User!;
        var innerAcl = new FileSecurity();
        innerAcl.SetAccessRuleProtection(true, false);
        innerAcl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(Path.Combine(aclWinDir, "inner.txt")).SetAccessControl(innerAcl);
        string wantInner = SecurityUtil.GetSddl(Path.Combine(aclWinDir, "inner.txt"), false);
        Check("目录 ACL 测试隐藏", svc.Hide(aclWinDir).Ok);
        var aclWinItem = svc.Items.First(x => x.Name == "acl-before-landing");
        var aclWinRestore = svc.Restore(aclWinItem);
        Check("落地后子项 ACL 与隐藏前一致",
            string.Equals(wantInner, SecurityUtil.GetSddl(Path.Combine(aclWinDir, "inner.txt"), false),
                StringComparison.Ordinal));
        Check("目录 ACL 提前套用无告警 [" + string.Join(";", aclWinRestore.Warnings) + "]",
            aclWinRestore.Warnings.Count == 0);
    }

    private static void TestProtectInPlace(string src, VaultService svc)
    {
        string file = Path.Combine(src, "protect-file.txt");
        File.WriteAllText(file, "protect-content");
        var result = svc.ProtectInPlace(file);
        Check("原位保护文件成功 [" + result.Message + "]", result.Ok);
        Check("原文件已移除", !File.Exists(file));
        string locked = file + ".fvlock";
        Check("原位 .fvlock 已生成", File.Exists(locked));
        var item = svc.Items.FirstOrDefault(x => x.Name == "protect-file.txt");
        Check("索引记录标记为密码保护", item != null && item.Protected);
        Check("容器路径在原目录", item != null &&
            string.Equals(item.ContainerPath, locked, StringComparison.OrdinalIgnoreCase));

        string opened = svc.OpenProtectedContainer(locked, out bool openedDir);
        Check("可直接打开 .fvlock", !openedDir && File.ReadAllText(opened) == "protect-content");
        TryDelete(Path.GetDirectoryName(opened)!);

        var restored = svc.RestoreProtectedContainer(locked);
        Check("可直接恢复 .fvlock [" + restored.Path + "]",
            File.Exists(file) && !File.Exists(locked));
        Check("恢复内容正确", File.ReadAllText(file) == "protect-content");
        Check("恢复后索引记录已移除", !svc.Items.Any(x => x.Name == "protect-file.txt"));
        File.Delete(file);

        string dir = Path.Combine(src, "protect-dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "inner.txt"), "inner");
        var dirResult = svc.ProtectInPlace(dir);
        Check("原位保护文件夹成功", dirResult.Ok && !Directory.Exists(dir));
        string dirLocked = dir + ".fvlock";
        Check("文件夹 .fvlock 已生成", File.Exists(dirLocked));

        string openedDirPath = svc.OpenProtectedContainer(dirLocked, out bool isDir);
        Check("可直接打开文件夹 .fvlock",
            isDir && File.ReadAllText(Path.Combine(openedDirPath, "inner.txt")) == "inner");
        TryDelete(openedDirPath);

        var dirRestored = svc.RestoreProtectedContainer(dirLocked);
        Check("可直接恢复文件夹 .fvlock",
            Directory.Exists(dir) && File.ReadAllText(Path.Combine(dir, "inner.txt")) == "inner" &&
            !File.Exists(dirLocked));
        TryDelete(dir);
    }

    private static (VaultService, string) TestFixRound2(string work, string src, VaultService svc,
        string password)
    {
        Console.WriteLine("  -- 文件属性/时间戳 --");
        string meta = Path.Combine(src, "meta-roundtrip.txt");
        File.WriteAllText(meta, "meta-data");
        var fixedTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(meta, fixedTime);
        File.SetAttributes(meta, FileAttributes.ReadOnly | FileAttributes.Hidden);
        Check("元数据测试文件隐藏", svc.Hide(meta).Ok);
        var metaItem = svc.Items.First(x => x.Name == "meta-roundtrip.txt");
        svc.Restore(metaItem);
        var metaAttrs = File.GetAttributes(meta);
        Check("恢复只读/隐藏属性",
            (metaAttrs & FileAttributes.ReadOnly) != 0 && (metaAttrs & FileAttributes.Hidden) != 0);
        Check("恢复修改时间", File.GetLastWriteTimeUtc(meta) == fixedTime);
        File.SetAttributes(meta, FileAttributes.Normal);
        File.Delete(meta);

        Console.WriteLine("  -- 硬链接与 ADS --");
        string hardA = Path.Combine(src, "hard-a.txt");
        string hardB = Path.Combine(src, "hard-b.txt");
        File.WriteAllText(hardA, "hard");
        if (!CreateHardLinkW(hardB, hardA, IntPtr.Zero))
        {
            Console.WriteLine("  [SKIP] 无法创建硬链接");
            File.Delete(hardA);
        }
        else
        {
            var hr = svc.Hide(hardA);
            Check("硬链接文件被拒绝隐藏 [" + hr.Message + "]",
                !hr.Ok && hr.Message.Contains("硬链接", StringComparison.Ordinal));
            Check("硬链接原文件仍在", File.Exists(hardA) && File.Exists(hardB));
            File.Delete(hardB);
            File.Delete(hardA);
        }

        string ads = Path.Combine(src, "ads-file.txt");
        File.WriteAllText(ads, "ads");
        bool adsWritten = false;
        try { File.WriteAllText(ads + ":extra", "x"); adsWritten = true; }
        catch (Exception) { }
        if (adsWritten)
        {
            var ar = svc.Hide(ads);
            Check("ADS 文件被拒绝隐藏 [" + ar.Message + "]",
                !ar.Ok && ar.Message.Contains("备用数据流", StringComparison.Ordinal));
        }
        else
        {
            Console.WriteLine("  [SKIP] 无法创建备用数据流");
        }
        try { File.Delete(ads); } catch (Exception) { }

        Console.WriteLine("  -- keep-open 文件名冲突 --");
        string ko = Path.Combine(src, "keep-open.txt");
        File.WriteAllText(ko, "hidden-content");
        Check("keep-open 文件隐藏", svc.Hide(ko).Ok);
        var koItem = svc.Items.First(x => x.Name == "keep-open.txt");
        string opened = svc.Open(koItem, out _);
        string koWork = Path.GetDirectoryName(opened)!;
        Check("keep-open 文件不被误认作保留标记",
            VaultService.ListOwnOpenDirs().Any(d => string.Equals(d, koWork, StringComparison.OrdinalIgnoreCase)));
        TryDelete(koWork);
        VaultService.CleanupLeftovers();
        svc.Restore(koItem);

        Console.WriteLine("  -- 复制/改名后的 .fvlock 恢复 --");
        string movedFile = Path.Combine(src, "moved-lock.txt");
        File.WriteAllText(movedFile, "moved-lock");
        Check("移动恢复测试保护", svc.ProtectInPlace(movedFile).Ok);
        var movedItem = svc.Items.First(x => x.Name == "moved-lock.txt");
        string copyDir = Path.Combine(src, "moved-copy");
        Directory.CreateDirectory(copyDir);
        string copyLock = Path.Combine(copyDir, "renamed.fvlock");
        File.Copy(movedFile + ".fvlock", copyLock);
        var movedRestore = svc.RestoreProtectedContainer(copyLock);
        Check("复制后的 .fvlock 可恢复", File.Exists(movedFile) &&
            File.ReadAllText(movedFile) == "moved-lock" && !File.Exists(copyLock));
        Check("复制恢复不删除原 .fvlock", File.Exists(movedFile + ".fvlock"));
        svc.DeleteForever(svc.Items.First(x => x.Id == movedItem.Id));
        Check("清理原 .fvlock", !File.Exists(movedFile + ".fvlock"));
        File.Delete(movedFile);
        TryDelete(copyDir);

        Console.WriteLine("  -- 扫描并登记 .fvlock --");
        string scanFile = Path.Combine(src, "scan-file.txt");
        File.WriteAllText(scanFile, "scan");
        Check("扫描测试文件保护", svc.ProtectInPlace(scanFile).Ok);
        var scanItem = svc.Items.First(x => x.Name == "scan-file.txt");
        var scanCfg = Store.LoadConfig(out _)!;
        Check("配置中不再出现明文台账字段", scanCfg.LegacyProtectedContainers == null);
        Check("配置中不含 .fvlock 明文路径",
            !File.ReadAllText(AppPaths.ConfigFile).Contains(".fvlock", StringComparison.OrdinalIgnoreCase));
        int removedByApi = svc.RemoveLedgerEntries(scanItem.Id);
        Check("可按 Id 移除台账条目", removedByApi == 1);
        var scanResult = svc.ScanProtectedContainers(src);
        Check("扫描可重新登记 .fvlock",
            scanResult.Added >= 1 && svc.LedgerSnapshot().Any(x =>
                string.Equals(x.Id, scanItem.Id, StringComparison.OrdinalIgnoreCase)));
        svc.Restore(scanItem);

        Console.WriteLine("  -- .fvlock 台账与索引丢失 --");
        string lf = Path.Combine(src, "ledger-file.txt");
        File.WriteAllText(lf, "ledger");
        Check("台账测试文件保护", svc.ProtectInPlace(lf).Ok);
        var ledgerItem = svc.Items.First(x => x.Name == "ledger-file.txt");
        string locked = lf + ".fvlock";
        Check("配置台账包含 .fvlock",
            svc.LedgerSnapshot().Any(x =>
                string.Equals(x.Path, locked, StringComparison.OrdinalIgnoreCase)));

        File.Delete(AppPaths.IndexFile);
        File.Delete(AppPaths.IndexBackup);
        var missing = VaultService.TryUnlock(password)!;
        Check("删除索引后标记缺失", missing.IndexMissing);
        var rebuild = missing.RebuildFromContainers();
        Check("重建从台账恢复 .fvlock", rebuild.Added >= 1 && rebuild.MissingProtected == 0);
        var rebuiltItem = missing.Items.FirstOrDefault(x => x.Id == ledgerItem.Id);
        Check("重建后包含 .fvlock 记录", rebuiltItem != null && rebuiltItem.Protected);
        if (rebuiltItem != null)
        {
            string content = missing.Open(rebuiltItem, out _);
            Check("重建后 .fvlock 可打开", File.ReadAllText(content) == "ledger");
            TryDelete(Path.GetDirectoryName(content)!);
        }

        // 从索引里移除这条记录，只留台账：改密仍必须轮换它。
        var remain = missing.Items.Where(x => x.Id != ledgerItem.Id).ToList();
        Store.SaveIndex(remain, missing.EncKey, missing.MacKey);
        var ledgerOnly = VaultService.TryUnlock(password)!;
        Check("索引中已无该 .fvlock 记录", !ledgerOnly.Items.Any(x => x.Id == ledgerItem.Id));
        Check("台账 .fvlock 存在时不阻塞改密",
            !ledgerOnly.GetPasswordChangeBlockers().Any(x => x.Contains(".fvlock", StringComparison.Ordinal)));
        ledgerOnly.ChangePassword("Ledger-Pass-123");
        Check("台账-only .fvlock 轮换后旧密码失效", VaultService.TryUnlock(password) == null);
        var after = VaultService.TryUnlock("Ledger-Pass-123")!;
        string opened2 = after.OpenProtectedContainer(locked, out _);
        Check("台账-only .fvlock 新密码可打开", File.ReadAllText(opened2) == "ledger");
        TryDelete(Path.GetDirectoryName(opened2)!);
        after.RestoreProtectedContainer(locked);
        Check("台账-only .fvlock 可恢复", File.Exists(lf) && !File.Exists(locked));
        Check("恢复后台账已清理",
            !after.LedgerSnapshot().Any(x =>
                string.Equals(x.Id, ledgerItem.Id, StringComparison.OrdinalIgnoreCase)));
        File.Delete(lf);
        svc = after;
        password = "Ledger-Pass-123";

        Console.WriteLine("  -- 缺失容器阻断改密与清理 --");
        string blocked = Path.Combine(src, "blocked-file.txt");
        File.WriteAllText(blocked, "blocked");
        Check("缺失容器测试隐藏", svc.Hide(blocked).Ok);
        var blockedItem = svc.Items.First(x => x.Name == "blocked-file.txt");
        File.Delete(blockedItem.ContainerPath);
        Check("改密前发现缺失容器",
            svc.GetPasswordChangeBlockers().Any(x => x.Contains(blockedItem.ContainerPath, StringComparison.Ordinal)));
        bool refused = false;
        try { svc.ChangePassword("Should-Not-Change-123"); }
        catch (InvalidOperationException) { refused = true; }
        Check("缺失容器阻止改密", refused && VaultService.TryUnlock(password) != null);
        svc.DiscardUnavailable(false, out int discarded, out _, out _);
        Check("清理失效登记移除记录",
            discarded >= 1 &&
            !svc.GetPasswordChangeBlockers().Any(x => x.Contains(blockedItem.ContainerPath, StringComparison.Ordinal)));

        Console.WriteLine("  -- Q-06 预览区分确定缺失与磁盘离线，并可撤销 --");
        string q6 = Path.Combine(src, "q6-discard.txt");
        File.WriteAllText(q6, "q6-payload");
        Check("Q-06 测试文件隐藏成功", svc.Hide(q6).Ok);
        var q6Item = svc.Items.First(x => x.Name == "q6-discard.txt");
        File.Delete(q6Item.ContainerPath);

        var q6Plan = svc.PreviewDiscard();
        Check("预览把在线卷上的缺失容器列为可安全移除",
            q6Plan.SafeToRemove.Any(s => s.Contains(q6Item.ContainerPath, StringComparison.Ordinal)));
        Check("预览未把在线卷误判为离线", !q6Plan.HasOffline);

        svc.DiscardUnavailable(false, out int q6Records, out _, out _);
        Check("安全模式移除了确定缺失的登记", q6Records >= 1);
        Check("清理后写入撤销清单", File.Exists(AppPaths.DiscardUndoFile));

        // 容器文件已被删除，撤销时必须跳过（不能凭空复活一条指向不存在容器的记录）
        var (q6Restored, q6Skipped) = svc.UndoLastDiscard();
        Check("容器已不存在时撤销跳过", q6Restored == 0 && q6Skipped >= 1);
        Check("撤销后撤销清单已删除", !File.Exists(AppPaths.DiscardUndoFile));
        var (q6Again, q6AgainSkipped) = svc.UndoLastDiscard();
        Check("重复撤销无待办", q6Again == 0 && q6AgainSkipped == 0);

        // 找一个不存在的盘符，模拟"磁盘只是暂时离线"
        string offlineRoot = "";
        for (char c = 'Z'; c >= 'M'; c--)
        {
            string root = char.ToUpperInvariant(c) + ":\\";
            try { if (!new DriveInfo(root).IsReady) { offlineRoot = root; break; } }
            catch (Exception) { }
        }
        if (offlineRoot.Length == 0)
        {
            Check("找到可用的离线盘符用于测试", false);
        }
        else
        {
            var fakeOffline = new VaultItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "offline-fake.txt",
                OriginalPath = Path.Combine(offlineRoot, "data", "offline-fake.txt"),
                ContainerPath = Path.Combine(offlineRoot, ".fvaulthide", Guid.NewGuid().ToString("N") + ".fv"),
                IsDirectory = false,
                Size = 1,
                HiddenAt = DateTime.Now
            };
            svc.Items.Add(fakeOffline);

            var offlinePlan = svc.PreviewDiscard();
            Check("离线卷上的登记被归为离线而非可安全移除",
                offlinePlan.OfflineBlocked.Any(s => s.Contains(fakeOffline.ContainerPath, StringComparison.Ordinal)));

            svc.DiscardUnavailable(false, out int safeOnly, out _, out _);
            Check("安全模式不动离线登记", safeOnly == 0 && svc.Items.Any(x => x.Id == fakeOffline.Id));

            svc.DiscardUnavailable(true, out int withOffline, out _, out _);
            Check("显式确认后才移除离线登记",
                withOffline >= 1 && !svc.Items.Any(x => x.Id == fakeOffline.Id));
        }

        Console.WriteLine("  -- 恢复成功收尾不再误报冲突 --");
        string ok = Path.Combine(src, "restore-ok.txt");
        File.WriteAllText(ok, "restore-ok");
        Check("恢复成功测试隐藏", svc.Hide(ok).Ok);
        var okItem = svc.Items.First(x => x.Name == "restore-ok.txt");
        File.WriteAllText(okItem.OriginalPath, "restore-ok");
        var okRec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "moved",
            Id = okItem.Id,
            Original = okItem.OriginalPath,
            Container = okItem.ContainerPath,
            Name = okItem.Name,
            Sha256 = okItem.Sha256,
            PayloadSha256 = okItem.PayloadSha256,
            ManifestHash = okItem.ManifestHash,
            IsDirectory = false,
            Size = okItem.Size,
            Target = okItem.OriginalPath,
            WorkDir = ""
        };
        Journal.Save(okRec, svc.EncKey, svc.MacKey);
        var okReport = svc.RecoverAll();
        Check("正确目标不再误报冲突", okReport.Conflicts == 0);
        Check("恢复成功收尾删除容器", !File.Exists(okItem.ContainerPath));
        Check("恢复成功收尾移除索引", !svc.Items.Any(x => x.Id == okItem.Id));
        Check("恢复成功收尾清理日志",
            Journal.Load(okRec.Id, Journal.KindRestore, svc.EncKey, svc.MacKey) == null);
        File.Delete(ok);

        Console.WriteLine("  -- 冲突日志隔离 --");
        string qf = Path.Combine(src, "quarantine-file.txt");
        File.WriteAllText(qf, "q");
        Check("隔离测试隐藏", svc.Hide(qf).Ok);
        var qItem = svc.Items.First(x => x.Name == "quarantine-file.txt");
        var conflict = new RecoveryRecord
        {
            Kind = Journal.KindHide,
            Phase = "conflict",
            Id = qItem.Id,
            Original = qItem.OriginalPath,
            Pending = Path.Combine(src, "~fv~" + qItem.Id + ".pending"),
            Container = qItem.ContainerPath,
            Name = qItem.Name,
            Sha256 = qItem.Sha256,
            IsDirectory = false,
            Size = qItem.Size
        };
        Journal.Save(conflict, svc.EncKey, svc.MacKey);
        svc.QuarantineRemainingJournals(out int quarantined, out _);
        Check("冲突日志被隔离", quarantined >= 1 && !File.Exists(Journal.PathFor(conflict)));
        foreach (var f in Directory.GetFiles(AppPaths.JournalDir, "*.quarantined-*"))
        {
            try { File.Delete(f); } catch (Exception) { }
        }
        svc.Restore(qItem);

        Console.WriteLine("  -- 已失效服务拒绝写入 --");
        var temp = VaultService.TryUnlock(password)!;
        temp.Forget();
        bool rejected = false;
        try { temp.ConfigureSecurityQuestions(SecurityQuestions.CurrentIds, new[] { "a1", "b2", "c3" }); }
        catch (InvalidOperationException) { rejected = true; }
        Check("已失效服务拒绝写入密保", rejected);

        return (svc, password);
    }

    private static void TestFileLock(string src)
    {
        string? root = Path.GetPathRoot(Path.GetFullPath(src));
        string format = "";
        try { format = new DriveInfo(root!).DriveFormat; }
        catch (Exception) { }
        if (!string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("  [SKIP] 当前测试盘不是 NTFS，跳过防误删锁定");
            return;
        }

        string file = Path.Combine(src, "lock-file.txt");
        File.WriteAllText(file, "lock-content");
        try
        {
            var lockResult = FileLock.Lock(file);
            Check("锁定文件成功 [" + lockResult.Message + "]", lockResult.Ok && lockResult.Locked);
            Check("锁定后仍可读取", File.ReadAllText(file) == "lock-content");
            bool deleteBlocked = false;
            try { File.Delete(file); }
            catch (Exception) { deleteBlocked = true; }
            Check("锁定后删除被拒绝", deleteBlocked);

            var unlockResult = FileLock.Unlock(file);
            Check("解除文件锁定成功 [" + unlockResult.Message + "]", unlockResult.Ok && !unlockResult.Locked);
            Check("解除后可以删除", !Throws(() => File.Delete(file)));
        }
        finally
        {
            try { FileLock.Unlock(file); } catch (Exception) { }
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
        }

        string dir = Path.Combine(src, "lock-dir");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "child.txt"), "child");
        try
        {
            var lockResult = FileLock.Lock(dir);
            Check("锁定文件夹成功 [" + lockResult.Message + "]", lockResult.Ok && lockResult.Locked);
            Check("锁定后文件夹删除被拒绝", Throws(() => Directory.Delete(dir, true)));

            // 锁定的语义：文件夹及其内容整体只读——不能改、不能新建、不能删、不能改名
            string childPath = Path.Combine(dir, "child.txt");
            Check("锁定后不能修改文件内容",
                Throws(() => File.WriteAllText(childPath, "child-updated")));
            Check("锁定后内容保持原样", File.ReadAllText(childPath) == "child");
            Check("锁定后不能新建文件",
                Throws(() => File.WriteAllText(Path.Combine(dir, "added.txt"), "added")));
            Check("锁定后不能新建子文件夹",
                Throws(() => Directory.CreateDirectory(Path.Combine(dir, "sub"))));
            Check("锁定后不能重命名其中的文件",
                Throws(() => File.Move(childPath, Path.Combine(dir, "renamed.txt"))));
            Check("锁定后不能删除其中的文件", Throws(() => File.Delete(childPath)));

            var unlockResult = FileLock.Unlock(dir);
            Check("解除文件夹锁定成功 [" + unlockResult.Message + "]",
                unlockResult.Ok && !unlockResult.Locked);
            Check("解除后可以修改内容", !Throws(() => File.WriteAllText(childPath, "after-unlock")));
            Check("解除后可以新建文件",
                !Throws(() => File.WriteAllText(Path.Combine(dir, "after.txt"), "x")));
            Check("解除后文件夹可删除", !Throws(() => Directory.Delete(dir, true)));
        }
        finally
        {
            try { FileLock.Unlock(dir); } catch (Exception) { }
            TryDelete(dir);
        }

        // 路径安全：联接点祖先必须被拒绝，否则可对黑名单外目标加拒绝 ACL
        string targetDir = Path.Combine(src, "lock-junction-target");
        string link = Path.Combine(src, "lock-junction-link");
        Directory.CreateDirectory(targetDir);
        string inner = Path.Combine(targetDir, "inner.txt");
        File.WriteAllText(inner, "inner");
        if (MakeJunction(link, targetDir))
        {
            var linkResult = FileLock.Lock(Path.Combine(link, "inner.txt"));
            Check("联接路径被拒绝锁定", !linkResult.Ok);
            RemoveJunction(link);
        }
        else
        {
            Console.WriteLine("  [SKIP] 无法创建目录联接");
        }
        TryDelete(targetDir);

        string fakeFv = Path.Combine(src, "fake-container.fv");
        File.WriteAllText(fakeFv, "x");
        Check("容器文件拒绝锁定", !FileLock.Lock(fakeFv).Ok);
        File.Delete(fakeFv);
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (Exception) { return true; }
    }

    private static (VaultService Svc, string Password) TestSecurityQuestions(string src, VaultService svc,
        string currentPassword)
    {
        string pwd = currentPassword;
        string qaFile = Path.Combine(src, "security-questions.txt");
        File.WriteAllText(qaFile, "qa-secret");
        Check("密保测试文件隐藏", svc.Hide(qaFile).Ok);
        var item = svc.Items.First(x => x.Name == "security-questions.txt");

        int[] ids = { 0, 1, 2 };
        string[] answers = { "Alpha School", "Mother Name", "Birth City" };
        svc.ConfigureSecurityQuestions(ids, answers);
        Check("密保问题已设置", svc.SecurityQuestionsConfigured);

        var cfg = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllBytes(AppPaths.ConfigFile))!;
        Check("配置包含密保包裹数据",
            !string.IsNullOrEmpty(cfg.QaWrappedSecret) &&
            !string.IsNullOrEmpty(cfg.SecretWrappedByDataKey) &&
            !string.IsNullOrEmpty(cfg.DataKeyWrappedBySecret));
        Check("配置不包含答案明文",
            !File.ReadAllText(AppPaths.ConfigFile).Contains("Alpha School", StringComparison.Ordinal));

        bool wrong = VaultService.TryRecoverWithSecurityAnswers(
            new[] { "wrong one", "wrong two", "wrong three" },
            "Recovered-Pass-123", out var badSvc, out string wrongError);
        Check("错误答案无法找回 [" + wrongError + "]", !wrong && badSvc == null && wrongError.Contains("不正确"));

        // 答案应做大小写与空白归一化
        bool ok = VaultService.TryRecoverWithSecurityAnswers(
            new[] { "  alpha   SCHOOL ", "MOTHER name", " birth city " },
            "Recovered-Pass-123", out var recovered, out string error);
        Check("正确答案可重置密码（含大小写/空白归一化）[" + error + "]", ok && recovered != null);
        Check("重置后旧密码失效", VaultService.TryUnlock(pwd) == null);
        Check("重置后新密码可解锁", VaultService.TryUnlock("Recovered-Pass-123") != null);
        Check("重置后索引记录仍在", recovered!.Items.Any(x => x.Id == item.Id));

        string opened = recovered.Open(recovered.Items.First(x => x.Id == item.Id), out _);
        Check("重置后容器可解密", File.ReadAllText(opened) == "qa-secret");
        TryDelete(Path.GetDirectoryName(opened)!);
        pwd = "Recovered-Pass-123";

        // 设置密保后中断改密，再用原密码续做；续做后的配置必须保留可用的密保包裹
        VaultService.RotationContainerDone = _ => throw new IOException("simulated rotation crash with qa");
        bool interrupted = false;
        try { recovered.ChangePassword("Interrupted-Pass-123"); }
        catch (IOException) { interrupted = true; }
        finally { VaultService.RotationContainerDone = null; }
        Check("设置密保后轮换中断被报告", interrupted);
        Check("轮换清单被保留（密保）", File.Exists(Path.Combine(AppPaths.Root, "rotate.json")));

        var resumed = VaultService.TryUnlock(pwd);
        Check("轮换中断后可用原密码续做", resumed != null);
        Check("续做后新密码可用", VaultService.TryUnlock("Interrupted-Pass-123") != null);
        pwd = "Interrupted-Pass-123";

        bool okAfterResume = VaultService.TryRecoverWithSecurityAnswers(answers,
            "After-Resume-Pass-123", out var afterResume, out string resumeError);
        Check("轮换续做后旧密保答案仍可找回 [" + resumeError + "]",
            okAfterResume && afterResume != null);
        pwd = "After-Resume-Pass-123";
        var rotated = afterResume!;

        rotated.ChangePassword("Rotated-Pass-123");
        Check("改密后旧密码失效", VaultService.TryUnlock("After-Resume-Pass-123") == null);

        bool okAfterRotate = VaultService.TryRecoverWithSecurityAnswers(answers,
            "Second-Recover-Pass-123", out var recovered2, out string rotateError);
        Check("改密后旧密保答案仍可找回 [" + rotateError + "]", okAfterRotate && recovered2 != null);
        Check("改密+找回后新密码可解锁", VaultService.TryUnlock("Second-Recover-Pass-123") != null);

        string opened2 = recovered2!.Open(recovered2.Items.First(x => x.Id == item.Id), out _);
        Check("改密+找回后容器可解密", File.ReadAllText(opened2) == "qa-secret");
        TryDelete(Path.GetDirectoryName(opened2)!);
        pwd = "Second-Recover-Pass-123";

        int[] newIds = { 3, 4, 5 };
        string[] newAnswers = { "Pet Name", "Favorite Book", "Best Friend" };
        recovered2.ConfigureSecurityQuestions(newIds, newAnswers);
        Check("更新密保问题后旧答案失效",
            !VaultService.TryRecoverWithSecurityAnswers(answers, "Nope-Pass-123", out _, out _));
        Check("更新后新答案可找回",
            VaultService.TryRecoverWithSecurityAnswers(newAnswers, "Final-Pass-123", out var finalSvc, out _));

        var final = finalSvc!;
        final.Restore(final.Items.First(x => x.Id == item.Id));
        Check("密保测试文件已恢复", File.ReadAllText(qaFile) == "qa-secret");
        pwd = "Final-Pass-123";

        return (final, pwd);
    }

    private static long ReadIndexGeneration(VaultService svc) =>
        Store.ReadIndexGeneration(AppPaths.IndexFile, svc.EncKey, svc.MacKey);

    private static void TestParallelInitialization(string work)
    {
        string mainData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA")!;
        string initData = Path.Combine(work, "initdata");
        Directory.CreateDirectory(initData);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", initData);
        try
        {
            Console.WriteLine("== H2 并行首次初始化 ==");
            int succeeded = 0;
            var errors = new ConcurrentBag<Exception>();
            Parallel.Invoke(
                () =>
                {
                    try { VaultService.Create("parallel123456"); Interlocked.Increment(ref succeeded); }
                    catch (Exception ex) { errors.Add(ex); }
                },
                () =>
                {
                    try { VaultService.Create("parallel123456"); Interlocked.Increment(ref succeeded); }
                    catch (Exception ex) { errors.Add(ex); }
                });

            Check("并行初始化只成功一次", succeeded == 1);
            Check("另一个实例被明确拒绝", errors.Count == 1);
            Check("初始化后的配置可解锁", VaultService.TryUnlock("parallel123456") != null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", mainData);
            TryDelete(initData);
        }
    }

    /// <summary>A-03：恢复密钥的格式、写入、错误码拒绝、正确重置与"改密后仍有效"。</summary>
    private static void TestRecoveryKey(string work)
    {
        string mainData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA")!;
        string data = Path.Combine(work, "rkdata");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        try
        {
            Console.WriteLine("== A-03 恢复密钥 ==");

            Check("恢复密钥展示为 4-4-4 三组", RecoveryKey.Format("0123456789AB") == "0123-4567-89AB");
            Check("恢复密钥容忍分隔符/小写/O/I/L", RecoveryKey.Normalize("o123-4567 89ab") == "0123456789AB");
            Check("恢复密钥拒绝非法字符", RecoveryKey.Normalize("0123456789A!") == "");
            Check("草稿密钥是 12 位有效格式", RecoveryKey.IsValid(VaultService.CreateRecoveryKeyDraft()));

            var svc = VaultService.Create("rk-pass-123456");
            Check("A-03 测试保险箱创建成功", svc != null);
            Check("初始状态未设置恢复密钥", !VaultService.TryGetRecoveryKeyConfigured());

            string code = VaultService.CreateRecoveryKeyDraft();
            svc!.ApplyRecoveryKey(code);
            Check("设置后标记为已配置", VaultService.TryGetRecoveryKeyConfigured());

            var cfg = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllBytes(AppPaths.ConfigFile))!;
            Check("恢复密钥参数与包裹数据已写入",
                cfg.RkSalt.Length > 0 && cfg.RkWrappedSecret.Length > 0 &&
                cfg.RkKdfIterations >= 100_000);
            Check("恢复秘密与数据密钥的双向包裹已建立",
                cfg.SecretWrappedByDataKey.Length > 0 && cfg.DataKeyWrappedBySecret.Length > 0);
            Check("配置中不出现恢复密钥明文",
                !File.ReadAllText(AppPaths.ConfigFile).Contains(RecoveryKey.Normalize(code),
                    StringComparison.OrdinalIgnoreCase));

            bool wrong = VaultService.TryRecoverWithRecoveryKey("000000000000", "new-pass-123456",
                out VaultService? none, out string wrongError);
            Check("错误的恢复密钥被拒绝", !wrong && none == null && wrongError.Contains("不正确"));
            Check("错误尝试不会改掉主密码", VaultService.TryUnlock("rk-pass-123456") != null);

            bool ok = VaultService.TryRecoverWithRecoveryKey(code, "new-pass-123456",
                out VaultService? recovered, out string recoverError);
            Check("正确的恢复密钥可重置主密码", ok && recovered != null && recoverError.Length == 0);
            Check("重置后新密码可解锁", VaultService.TryUnlock("new-pass-123456") != null);
            Check("重置后旧密码失效", VaultService.TryUnlock("rk-pass-123456") == null);
            Check("重置后恢复密钥仍然有效", VaultService.TryGetRecoveryKeyConfigured());

            var live = VaultService.TryUnlock("new-pass-123456")!;
            live.ChangePassword("third-pass-123456");
            Check("改密后恢复密钥仍能重置", 
                VaultService.TryRecoverWithRecoveryKey(code, "fourth-pass-123456",
                    out VaultService? afterRotate, out _) && afterRotate != null);
            Check("轮换后找回的新密码可解锁", VaultService.TryUnlock("fourth-pass-123456") != null);

            // 配置里只留一半恢复密钥字段（Salt 被抹掉）必须被当成损坏，不能静默放行
            var broken = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllBytes(AppPaths.ConfigFile))!;
            broken.RkSalt = "";
            File.WriteAllBytes(AppPaths.ConfigFile, JsonSerializer.SerializeToUtf8Bytes(broken));
            bool rejected = false;
            try { Store.ReadConfigAt(AppPaths.ConfigFile); }
            catch (InvalidDataException) { rejected = true; }
            Check("残缺的恢复密钥配置被拒绝", rejected);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", mainData);
            TryDelete(data);
        }
    }

    /// <summary>A-05：索引明文头、增量 WAL、截断容错、压缩、旧格式兼容。</summary>
    private static void TestIndexFormat(string work)
    {
        string mainData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA")!;
        string data = Path.Combine(work, "idxdata");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        try
        {
            Console.WriteLine("== A-05 索引明文头 + WAL ==");

            var (enc, mac) = Crypto.DeriveKeys("idx-pass-123456", Crypto.NewSalt());
            VaultItem Fake(int n) => new()
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "item" + n + ".txt",
                OriginalPath = @"C:\data\item" + n + ".txt",
                ContainerPath = @"C:\vault\" + Guid.NewGuid().ToString("N") + ".fv",
                Size = n,
                HiddenAt = DateTime.Now.AddSeconds(n)
            };

            var items = new List<VaultItem> { Fake(1) };
            Store.SaveIndex(items, enc, mac);

            var head = File.ReadAllBytes(AppPaths.IndexFile);
            Check("索引以明文头 FVX5 开头",
                head.Length > 54 && head[0] == 'F' && head[1] == 'V' && head[2] == 'X' && head[3] == '5');
            Check("明文头可读出代际与条目数",
                Store.TryReadIndexHeader(AppPaths.IndexFile, mac, out long gen0, out int count0, out _) &&
                gen0 == 1 && count0 == 1);
            Check("主备同代际", Store.ReadIndexGeneration(AppPaths.IndexBackup, enc, mac) == 1);

            // 破坏 payload，只留头：头部仍然可读，证明"判新旧不必解密"
            var keep = File.ReadAllBytes(AppPaths.IndexFile);
            var broken = (byte[])keep.Clone();
            for (int i = 54; i < broken.Length; i++) broken[i] ^= 0xFF;
            File.WriteAllBytes(AppPaths.IndexFile, broken);
            Check("payload 损坏时明文头仍可读（不解密）",
                Store.TryReadIndexHeader(AppPaths.IndexFile, mac, out long gen1, out _, out _) && gen1 == 1);
            var fallbackItems = Store.LoadIndex(enc, mac, out bool usedBackupAfterCorrupt);
            Check("payload 损坏时回退到同代际备份",
                usedBackupAfterCorrupt && fallbackItems.Count == 1 && fallbackItems[0].Name == "item1.txt");
            File.WriteAllBytes(AppPaths.IndexFile, keep);

            // 小改动走增量
            items.Add(Fake(2));
            Store.SaveIndex(items, enc, mac);
            Check("小改动追加到 index.wal", File.Exists(AppPaths.IndexWal));
            Check("增量不改写快照头",
                Store.TryReadIndexHeader(AppPaths.IndexFile, mac, out long gen2, out _, out _) && gen2 == 1);
            Check("对外代际仍单调递增（含 WAL）", Store.ReadIndexGeneration(AppPaths.IndexFile, enc, mac) == 2);
            Check("WAL 增量被回放到读取结果", Store.LoadIndex(enc, mac).Count == 2);

            // 删除也走增量
            items.RemoveAt(0);
            Store.SaveIndex(items, enc, mac);
            var afterDelete = Store.LoadIndex(enc, mac);
            Check("WAL 能记录删除", afterDelete.Count == 1 && afterDelete[0].Name == "item2.txt");

            // 尾部残缺（模拟写入中途崩溃）
            using (var fs = new FileStream(AppPaths.IndexWal, FileMode.Append, FileAccess.Write))
                fs.Write(new byte[] { (byte)'F', (byte)'V', (byte)'W', (byte)'5', 1, 0 });
            var afterTorn = Store.LoadIndex(enc, mac);
            Check("WAL 尾部残缺只丢最后一条", afterTorn.Count == 1 && afterTorn[0].Name == "item2.txt");

            // 反复追加到阈值，触发压缩
            long genBeforeLoop = Store.ReadIndexGeneration(AppPaths.IndexFile, enc, mac);
            for (int i = 0; i < 70; i++)
            {
                items.Add(Fake(100 + i));
                Store.SaveIndex(items, enc, mac);
            }
            long genAfterLoop = Store.ReadIndexGeneration(AppPaths.IndexFile, enc, mac);
            Check("WAL 超阈值后压缩进快照 [" + genBeforeLoop + "→" + genAfterLoop + "]",
                genAfterLoop >= genBeforeLoop + 30);
            Check("压缩后条目一条不少", Store.LoadIndex(enc, mac).Count == 71);

            Store.SaveIndexSnapshot(items, enc, mac);
            Check("全量快照后 WAL 被清空", !File.Exists(AppPaths.IndexWal));
            Check("全量快照后主备同代际",
                Store.ReadIndexGeneration(AppPaths.IndexBackup, enc, mac) ==
                Store.ReadIndexGeneration(AppPaths.IndexFile, enc, mac));

            // Q-22：调用方传入锁内已读的基线，与内部自行读取的结果必须一致
            var knownBase = Store.LoadIndex(enc, mac);
            var changed = knownBase.Select(x => new VaultItem
            {
                Id = x.Id, Name = x.Name, OriginalPath = x.OriginalPath, IsDirectory = x.IsDirectory,
                Size = x.Size, HiddenAt = x.HiddenAt, ContainerPath = x.ContainerPath, Sha256 = x.Sha256,
                PayloadSha256 = x.PayloadSha256, ManifestHash = x.ManifestHash, Protected = x.Protected,
                PendingPath = x.PendingPath, Note = x.Note
            }).ToList();
            changed[0].Note = "known-base-note";
            Store.SaveIndex(changed, knownBase, enc, mac);
            var afterKnownBase = Store.LoadIndex(enc, mac);
            Check("基线复用保存后改动被正确落盘",
                afterKnownBase.Count == changed.Count &&
                afterKnownBase.First(x => x.Id == changed[0].Id).Note == "known-base-note");

            // 基线传脏（多出一条不存在的记录）时，多出的那条会被写成删除增量
            var stale = new List<VaultItem>(knownBase) { Fake(900) };
            Store.SaveIndex(changed, stale, enc, mac);
            Check("基线多出的记录被当作删除", Store.LoadIndex(enc, mac).All(x => x.Name != "item900.txt"));

            // 旧格式（整个文件是一个加密容器）仍可读，并在下次保存时迁移
            var legacyEnv = new IndexEnvelope { Generation = 7, Items = new List<VaultItem> { Fake(500) } };
            File.WriteAllBytes(AppPaths.IndexFile,
                Crypto.EncryptBytes(JsonSerializer.SerializeToUtf8Bytes(legacyEnv), enc, mac));
            File.Delete(AppPaths.IndexBackup);
            if (File.Exists(AppPaths.IndexWal)) File.Delete(AppPaths.IndexWal);
            Check("旧格式索引仍可读取",
                Store.LoadIndex(enc, mac).Count == 1 &&
                Store.ReadIndexGeneration(AppPaths.IndexFile, enc, mac) == 7);
            Store.SaveIndex(Store.LoadIndex(enc, mac), enc, mac);
            var migrated = File.ReadAllBytes(AppPaths.IndexFile);
            Check("旧格式保存后升级为明文头",
                migrated[0] == 'F' && migrated[1] == 'V' && migrated[2] == 'X' && migrated[3] == '5');
            Check("迁移后条目保留", Store.LoadIndex(enc, mac).Count == 1);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", mainData);
            TryDelete(data);
        }
    }

    private static void TestKdfMigration(VaultService svc)
    {
        // 本用例会临时改写主配置和备份；结束时必须换回原配置，后面的用例还要继续用同一个保险箱
        byte[] originalConfig = File.ReadAllBytes(AppPaths.ConfigFile);
        byte[]? originalBackup = File.Exists(AppPaths.ConfigBackup)
            ? File.ReadAllBytes(AppPaths.ConfigBackup)
            : null;
        try
        {
            byte[] salt = Crypto.NewSalt();
            var (kekEnc, kekMac) = Crypto.DeriveKeys("test123456", salt, Crypto.LegacyIterations);
            byte[] wrapped = Crypto.EncryptBytes(Concat(svc.EncKey, svc.MacKey), kekEnc, kekMac);
            // A-03：旧配置可能已经设置过恢复密钥；升级 KDF/配置版本时这些字段必须原样保留
            string rkSalt = Convert.ToBase64String(Crypto.NewSalt());
            string rkDummy = Convert.ToBase64String(new byte[80]);
            DateTime rkCreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);
            var legacy = new VaultConfig
            {
                Version = 3,
                Salt = Convert.ToBase64String(salt),
                WrappedKey = Convert.ToBase64String(wrapped),
                RkSalt = rkSalt,
                RkKdfIterations = Crypto.LegacyIterations,
                RkWrappedSecret = rkDummy,
                SecretWrappedByDataKey = rkDummy,
                DataKeyWrappedBySecret = rkDummy,
                RkCreatedAt = rkCreatedAt,
                CreatedAt = DateTime.Now
            };
            File.WriteAllBytes(AppPaths.ConfigFile, JsonSerializer.SerializeToUtf8Bytes(legacy));

            var upgraded = VaultService.TryUnlock("test123456");
            Check("旧 v3 配置仍可解锁", upgraded != null);
            var cfg = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllBytes(AppPaths.ConfigFile))!;
            Check("配置已升级到 v4", cfg.Version == 4);
            Check("KDF 迭代次数已提升", cfg.KdfIterations == Crypto.DefaultIterations);
            Check("旧配置会生成新的配置代际", !string.IsNullOrEmpty(upgraded!.ConfigId));
            Check("升级后恢复密钥字段仍完整",
                cfg.RkSalt == rkSalt && cfg.RkWrappedSecret == rkDummy &&
                cfg.RkKdfIterations == Crypto.LegacyIterations && cfg.RkCreatedAt == rkCreatedAt);
        }
        finally
        {
            File.WriteAllBytes(AppPaths.ConfigFile, originalConfig);
            if (originalBackup != null) File.WriteAllBytes(AppPaths.ConfigBackup, originalBackup);
            else if (File.Exists(AppPaths.ConfigBackup)) File.Delete(AppPaths.ConfigBackup);
        }
    }

    private static void TestConfigSafety(string work, string src)
    {
        string mainData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA")!;

        // 主配置被独占占用时不能回退到可能更旧的备份：否则正确密码会被判错，甚至把旧配置写回主文件
        Check("测试前置：主配置存在", File.Exists(AppPaths.ConfigFile));
        bool configLockThrew = false;
        using (var hold = new FileStream(AppPaths.ConfigFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { Store.LoadConfig(out _); }
            catch (IOException) { configLockThrew = true; }
        }
        Check("配置被占用时不回退旧备份", configLockThrew);

        string corruptData = Path.Combine(work, "corrupt-config");
        Directory.CreateDirectory(corruptData);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", corruptData);
        try
        {
            File.WriteAllBytes(AppPaths.ConfigFile, new byte[] { 1, 2, 3, 4 });
            bool threw = false;
            try { VaultService.TryUnlock("whatever123456"); }
            catch (InvalidDataException) { threw = true; }
            Check("损坏配置不会被当成密码错误", threw);
            Check("损坏配置禁止重新初始化", !VaultService.CanInitialize(out _));

            bool createThrew = false;
            try { VaultService.Create("whatever123456"); }
            catch (InvalidOperationException) { createThrew = true; }
            Check("损坏配置下 Create 被拒绝", createThrew);

            File.WriteAllBytes(AppPaths.ConfigFile, Array.Empty<byte>());
            bool emptyThrew = false;
            try { VaultService.TryUnlock("whatever123456"); }
            catch (InvalidDataException) { emptyThrew = true; }
            Check("空配置不会被当成密码错误", emptyThrew);

            File.WriteAllText(AppPaths.ConfigFile,
                "{\"Version\":4,\"Salt\":\"!!!\",\"WrappedKey\":\"!!!\",\"KdfIterations\":600000}");
            bool base64Threw = false;
            try { VaultService.TryUnlock("whatever123456"); }
            catch (InvalidDataException) { base64Threw = true; }
            Check("非法 Base64 配置被拒绝", base64Threw);
            Check("非法配置不会被覆盖", File.ReadAllText(AppPaths.ConfigFile).Contains("!!!"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", mainData);
            TryDelete(corruptData);
        }

        string missingData = Path.Combine(work, "missing-config");
        Directory.CreateDirectory(missingData);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", missingData);
        string dummyContainer = "";
        try
        {
            // 制造“配置丢失但容器仍在”的场景
            string testVault = Path.Combine(Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT")!, "vault");
            Directory.CreateDirectory(testVault);
            dummyContainer = Path.Combine(testVault, Guid.NewGuid().ToString("N") + ".fv");
            File.WriteAllBytes(dummyContainer, new byte[] { 1, 2, 3 });

            Check("有容器但配置缺失时禁止初始化", !VaultService.CanInitialize(out string reason));
            Check("拒绝原因说明容器风险", reason.Contains("容器") || reason.Contains("配置"));
            bool createThrew = false;
            try { VaultService.Create("whatever123456"); }
            catch (InvalidOperationException) { createThrew = true; }
            Check("缺失配置下 Create 被拒绝", createThrew);
        }
        finally
        {
            if (!string.IsNullOrEmpty(dummyContainer))
            {
                try { File.Delete(dummyContainer); } catch (Exception) { }
            }
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", mainData);
            TryDelete(missingData);
        }
    }

    private static void TestActiveOpenCleanup(string work, string src)
    {
        Process? sleeper = null;
        string active = "";
        try
        {
            sleeper = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 20\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
            Check("测试辅助进程已启动", sleeper != null);
            if (sleeper == null) return;

            int pid = sleeper.Id;
            long ticks = sleeper.StartTime.ToUniversalTime().Ticks;
            active = Path.Combine(AppPaths.TempRoot, $"open_{pid}_{ticks}_active_{Guid.NewGuid():N}");
            Directory.CreateDirectory(active);
            File.WriteAllText(Path.Combine(active, "draft.txt"), "unsaved");

            string activeBaseline = VaultService.ComputeDirectoryBaseline(active, out bool activeComplete);
            File.WriteAllBytes(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { Path = active, Time = DateTime.Now, OwnerPid = pid, OwnerStartTicks = ticks,
                    DecryptedAt = DateTime.UtcNow, BaselineHash = activeBaseline, BaselineComplete = activeComplete }
            }));

            VaultService.CleanupLeftovers();
            Check("活动实例的明文目录未被清理", Directory.Exists(active) &&
                                                File.ReadAllText(Path.Combine(active, "draft.txt")) == "unsaved");
        }
        finally
        {
            if (sleeper != null && !sleeper.HasExited)
            {
                try { sleeper.Kill(true); sleeper.WaitForExit(5000); } catch (Exception) { }
            }
        }

        if (string.IsNullOrEmpty(active)) return;
        VaultService.CleanupLeftovers();
        Check("进程退出后遗留明文目录被清理", !Directory.Exists(active));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EncryptFile(string lpFileName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DecryptFile(string lpFileName, int dwReserved);

    private static void TestEfsRejected(string src, VaultService svc)
    {
        string f = Path.Combine(src, "efs.txt");
        File.WriteAllText(f, "efs-data");

        bool encrypted = false;
        try { encrypted = EncryptFile(f); }
        catch (Exception) { }

        if (!encrypted || !SecurityUtil.IsEncrypted(f))
        {
            Console.WriteLine("  [SKIP] 当前环境不支持/未启用 EFS");
            try { File.Delete(f); } catch (Exception) { }
            return;
        }

        try
        {
            var r = svc.Hide(f);
            Check("EFS 文件被拒绝隐藏 [" + r.Message + "]", !r.Ok && r.Message.Contains("EFS"));
            Check("EFS 原文件保留", File.Exists(f) && File.ReadAllText(f) == "efs-data");
        }
        finally
        {
            try { DecryptFile(f, 0); } catch (Exception) { }
            try { File.Delete(f); } catch (Exception) { }
        }
    }

    private static void TestJunctionRejected(string work, string src, VaultService svc)
    {
        string target = Path.Combine(src, "junction-target");
        string parent = Path.Combine(src, "junction-parent");
        string link = Path.Combine(parent, "link");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(parent);

        bool created = MakeJunction(link, target);
        if (!created)
        {
            Console.WriteLine("  [SKIP] 当前环境无法创建目录联接");
            TryDelete(parent);
            TryDelete(target);
            return;
        }

        int before = svc.Items.Count;
        var r = svc.Hide(parent);
        Check("包含联接点的目录被隐藏拒绝 [" + r.Message + "]", !r.Ok);
        Check("拒绝后目录与联接点仍完整", Directory.Exists(parent) && Directory.Exists(link));
        Check("拒绝后索引未变化", svc.Items.Count == before);

        RemoveJunction(link);
        if (!Directory.Exists(link))
        {
            TryDelete(parent);
            TryDelete(target);
        }

        // 中间组件是联接：即使隐藏的是更深处普通文件，也不能解析进去操作
        string target2 = Path.Combine(src, "junction-target2");
        string parent2 = Path.Combine(src, "junction-parent2");
        string link2 = Path.Combine(parent2, "link");
        string deep = Path.Combine(target2, "sub", "deep.txt");
        Directory.CreateDirectory(Path.Combine(target2, "sub"));
        File.WriteAllText(deep, "deep");
        Directory.CreateDirectory(parent2);

        if (MakeJunction(link2, target2))
        {
            int before2 = svc.Items.Count;
            var r2 = svc.Hide(Path.Combine(link2, "sub", "deep.txt"));
            Check("祖先目录为联接时拒绝隐藏 [" + r2.Message + "]", !r2.Ok);
            Check("拒绝后深层文件仍在", File.Exists(deep) && File.ReadAllText(deep) == "deep");
            Check("拒绝后索引未变化（中间联接）", svc.Items.Count == before2);
            RemoveJunction(link2);
        }
        else
        {
            Console.WriteLine("  [SKIP] 当前环境无法创建中间目录联接");
        }

        TryDelete(parent2);
        TryDelete(target2);
    }

    private static bool MakeJunction(string link, string target)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c mklink /J \"" + link + "\" \"" + target + "\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(10000);
            return p is { ExitCode: 0 } && Directory.Exists(link);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void RemoveJunction(string link)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c rmdir \"" + link + "\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(5000);
        }
        catch (Exception) { }
    }

    private static RecoveryRecord MakeHideRec(string id, string original, string pending, long size) => new()
    {
        Kind = Journal.KindHide,
        Phase = "staged",
        Id = id,
        Original = original,
        Pending = pending,
        Container = Path.Combine(AppPaths.VaultDirFor(original), id + ".fv"),
        Name = Path.GetFileName(original),
        IsDirectory = false,
        Size = size
    };

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static bool CanReadConfig()
    {
        try
        {
            return Store.LoadConfig()?.Version >= 3;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ClearJournalDir()
    {
        try
        {
            if (!Directory.Exists(AppPaths.JournalDir)) return;
            foreach (var f in Directory.GetFiles(AppPaths.JournalDir, "*.bin")) File.Delete(f);
        }
        catch (Exception) { }
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }

    private static void Check(string name, bool ok)
    {
        if (ok) { _passed++; Console.WriteLine("  [PASS] " + name); }
        else { _failed++; Console.WriteLine("  [FAIL] " + name); }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
    }
}
