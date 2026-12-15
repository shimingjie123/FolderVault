namespace FolderVault;

/// <summary>
/// A-10：主界面添加项目的三种方式。原先是 MainForm 的私有嵌套枚举，
/// 抽出来供一站式选择对话框共用；顺序即界面顺序，0=隐藏 1=原地加密 2=只锁定。
/// </summary>
internal enum AddMode
{
    Hide,
    ProtectInPlace,
    LockOnly
}
