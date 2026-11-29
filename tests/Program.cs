using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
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
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);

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
        TestParallelInitialization(work);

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
            repairedBackupSvc != null && Store.ConfigBackupMatches(currentCfg));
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
        Check("已退出进程的 open_* 目录被清理", !Directory.Exists(deadOwner));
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
        Check("日志不含完整路径", !logText.Contains(@"E:\FolderVault", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine("== P3 配置不泄露口令校验字段 ==");
        string cfgText = File.ReadAllText(AppPaths.ConfigFile);
        Check("config 无 Check 字段", !cfgText.Contains("\"Check\""));
        Check("config 有 WrappedKey", cfgText.Contains("\"WrappedKey\""));
        Check("config 有版本化 KDF 参数", cfgText.Contains("\"KdfIterations\""));
        Check("错误密码仍被拒绝", VaultService.TryUnlock("definitely-not-the-password") == null);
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
        File.WriteAllText(Path.Combine(kept, VaultService.KeepMarker), "keep");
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

    private static long ReadIndexGeneration(VaultService svc)
    {
        var raw = Crypto.DecryptBytes(File.ReadAllBytes(AppPaths.IndexFile), svc.EncKey, svc.MacKey);
        return JsonSerializer.Deserialize<IndexEnvelope>(raw)!.Generation;
    }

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

    private static void TestKdfMigration(VaultService svc)
    {
        byte[] salt = Crypto.NewSalt();
        var (kekEnc, kekMac) = Crypto.DeriveKeys("test123456", salt, Crypto.LegacyIterations);
        byte[] wrapped = Crypto.EncryptBytes(Concat(svc.EncKey, svc.MacKey), kekEnc, kekMac);
        var legacy = new VaultConfig
        {
            Version = 3,
            Salt = Convert.ToBase64String(salt),
            WrappedKey = Convert.ToBase64String(wrapped),
            CreatedAt = DateTime.Now
        };
        File.WriteAllBytes(AppPaths.ConfigFile, JsonSerializer.SerializeToUtf8Bytes(legacy));

        var upgraded = VaultService.TryUnlock("test123456");
        Check("旧 v3 配置仍可解锁", upgraded != null);
        var cfg = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllBytes(AppPaths.ConfigFile))!;
        Check("配置已升级到 v4", cfg.Version == 4);
        Check("KDF 迭代次数已提升", cfg.KdfIterations == Crypto.DefaultIterations);
        Check("旧配置会生成新的配置代际", !string.IsNullOrEmpty(upgraded!.ConfigId));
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

            File.WriteAllBytes(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(new[]
            {
                new { Path = active, Time = DateTime.Now, OwnerPid = pid, OwnerStartTicks = ticks }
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
