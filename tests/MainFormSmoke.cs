using System.Reflection;
using System.Windows.Forms;
using FolderVault;

namespace FolderVault.Tests;

internal static class UiSmoke
{
    private static int _fail;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string data = Path.Combine(AppContext.BaseDirectory, "_uidata", Guid.NewGuid().ToString("N")[..6]);
        string vaultRoot = Path.Combine(AppContext.BaseDirectory, "_uidata", "vault_" + Guid.NewGuid().ToString("N")[..6]);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);
        string src = Path.Combine(AppContext.BaseDirectory, "_uidata", "uisrc_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(src);

        try
        {
            var svc = VaultService.Create("smoke123456");

            using var form = new MainForm(svc);
            form.CreateControl();
            form.PerformLayout();
            Check("主窗口构建成功", true);
            Check("标题正确", form.Text.Contains("FolderVault"));
            Check("菜单已挂载", form.MainMenuStrip != null && form.MainMenuStrip.Items.Count == 4);

            var list = (ListView)typeof(MainForm)
                .GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(form)!;
            Check("列表 5 列", list.Columns.Count == 5);
            Check("初始 0 行", list.Items.Count == 0);

            string f = Path.Combine(src, "机密 文件.txt");
            File.WriteAllText(f, "secret-content");
            Check("隐藏成功", svc.Hide(f).Ok);

            typeof(MainForm).GetMethod("RefreshList", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(form, null);
            Check("刷新生效 1 行", list.Items.Count == 1);
            Check("首行名称正确", list.Items[0].Text == "机密 文件.txt");
            Check("首行类型为文件", list.Items[0].SubItems[1].Text == "文件");
            Check("首行原路径正确", list.Items[0].SubItems[3].Text == f);

            form.Close();

            var pwdType = typeof(PasswordForm);
            foreach (var confirm in new[] { true, false })
            {
                var ctor = pwdType.GetConstructor(
                    BindingFlags.NonPublic | BindingFlags.Instance, null,
                    new[] { typeof(string), typeof(string), typeof(bool), typeof(string) }, null)!;
                using var pf = (Form)ctor.Invoke(new object?[] { "标题", "提示", confirm, null })!;
                pf.CreateControl();
                Check($"密码框构建成功 (confirm={confirm})", pf.Controls.Count >= 5);
            }

            var lockCtor = pwdType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(string), typeof(string), typeof(bool), typeof(string), typeof(bool) }, null)!;
            using (var pfRecovery = (Form)lockCtor.Invoke(new object?[] { "标题", "提示", false, null, true })!)
            {
                pfRecovery.CreateControl();
                var buttons = pfRecovery.Controls.OfType<Button>().ToList();
                var recoverButton = buttons.FirstOrDefault(b => b.Text.Contains("密保"));
                var okButton = buttons.FirstOrDefault(b => b.Text == "确定");
                Check("解锁框提供密保找回按钮", recoverButton != null);
                Check("密保按钮与确定不重叠",
                    recoverButton != null && okButton != null &&
                    !recoverButton.Bounds.IntersectsWith(okButton.Bounds));
                Check("按钮都在客户区内",
                    buttons.Count > 0 &&
                    buttons.All(b => pfRecovery.ClientRectangle.Contains(b.Bounds)));
            }

            var sqType = typeof(SecurityQuestionsForm);
            var sqCtor = sqType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(bool), typeof(IReadOnlyList<int>), typeof(string) }, null)!;
            using (var setupForm = (Form)sqCtor.Invoke(new object?[] { false, null, null })!)
            {
                setupForm.CreateControl();
                Check("密保设置表单构建成功", setupForm.Controls.Count >= 10);
            }
            using (var recoverForm = (Form)sqCtor.Invoke(new object?[] { true, new[] { 0, 1, 2 }, null })!)
            {
                recoverForm.CreateControl();
                Check("密保找回表单构建成功", recoverForm.Controls.Count >= 14);
            }

            var isWeak = pwdType.GetMethod("IsWeak", BindingFlags.NonPublic | BindingFlags.Static)!;
            Check("常见口令被判定为弱", (bool)isWeak.Invoke(null, new object[] { "password1234" })!);
            Check("键盘序列被判定为弱", (bool)isWeak.Invoke(null, new object[] { "qwertyuiop12" })!);
            Check("足够长的强口令通过", !(bool)isWeak.Invoke(null, new object[] { "Correct-Horse-9Battery" })!);
            Check("首尾空格的密码被拒绝",
                !PasswordForm.ValidateNewPassword(" Correct-Horse-9 ", null, out _));
            Check("不足 8 位的密码被拒绝",
                !PasswordForm.ValidateNewPassword("Ab1!xyz", null, out _));
            Check("8 位以上普通密码通过",
                PasswordForm.ValidateNewPassword("Zx7-Kite-42", null, out _));
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("!! 异常: " + ex);
        }
        finally
        {
            TryDelete(data);
            TryDelete(src);
        }

        Console.WriteLine(_fail == 0 ? "\nUI SMOKE PASS" : $"\nUI SMOKE FAIL ({_fail})");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  [PASS] " + name);
        else { _fail++; Console.WriteLine("  [FAIL] " + name); }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
    }
}
