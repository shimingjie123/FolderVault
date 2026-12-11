using FolderVault;
using Xunit;

namespace FolderVault.Tests;

/// <summary>
/// A-07：卸载安装版时只清掉"指向本安装"的注册项，因此必须能可靠判断命令行里的可执行文件是谁。
/// 这里只测纯逻辑，不读写注册表。
/// </summary>
public class ShellMenuCommandTests
{
    private const string Exe = @"C:\Program Files\FolderVault\FolderVault.exe";

    [Fact(DisplayName = "带引号与参数的命令行能识别出同一个 exe")]
    public void CommandTargets_QuotedPathWithArguments()
    {
        Assert.True(ShellMenu.CommandTargets("\"" + Exe + "\" --hide \"%1\"", Exe));
    }

    [Fact(DisplayName = "路径大小写不同仍算同一个 exe")]
    public void CommandTargets_IsCaseInsensitive()
    {
        Assert.True(ShellMenu.CommandTargets(
            "\"c:\\program files\\foldervault\\foldervault.exe\" --hide \"%1\"", Exe));
    }

    [Fact(DisplayName = "指向别的 exe 时不匹配")]
    public void CommandTargets_RejectsOtherExecutable()
    {
        Assert.False(ShellMenu.CommandTargets("\"D:\\Portable\\FolderVault.exe\" --hide \"%1\"", Exe));
    }

    [Fact(DisplayName = "只有参数没有可执行文件时不匹配")]
    public void CommandTargets_RejectsCommandLineWithoutExecutable()
    {
        Assert.False(ShellMenu.CommandTargets("--hide \"%1\"", Exe));
    }

    [Fact(DisplayName = "空命令行不匹配")]
    public void CommandTargets_RejectsEmptyCommandLine()
    {
        Assert.False(ShellMenu.CommandTargets(null, Exe));
        Assert.False(ShellMenu.CommandTargets("", Exe));
        Assert.False(ShellMenu.CommandTargets("   ", Exe));
    }

    [Fact(DisplayName = "无引号的路径同样能识别")]
    public void CommandTargets_UnquotedPath()
    {
        Assert.True(ShellMenu.CommandTargets(@"C:\FolderVault\FolderVault.exe --unregister", @"C:\FolderVault\FolderVault.exe"));
    }
}
