using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>跑耗时操作时显示的模态进度框，避免主窗口"未响应"。</summary>
internal sealed class BusyForm : Form
{
    private readonly Label _text;
    private readonly Button? _cancel;
    private readonly CancellationTokenSource _cts = new();

    private BusyForm(string text, bool allowCancel)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        Text = "FolderVault";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ControlBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(420, allowCancel ? 124 : 96);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        _text = new Label
        {
            Text = text,
            Left = 16,
            Top = 18,
            Width = 388,
            Height = 40,
            ForeColor = Color.FromArgb(60, 60, 60),
            AutoEllipsis = true,
            UseMnemonic = false
        };
        Controls.Add(_text);

        Controls.Add(new ProgressBar
        {
            Left = 16,
            Top = 64,
            Width = 388,
            Height = 18,
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 30
        });

        if (allowCancel)
        {
            _cancel = new Button
            {
                Text = "取消",
                Left = 324,
                Top = 90,
                Width = 80,
                Height = 26,
                FlatStyle = FlatStyle.System
            };
            _cancel.Click += (_, _) =>
            {
                _cancel.Enabled = false;
                _text.Text = "正在安全停止，请稍候…";
                _cts.Cancel();
            };
            Controls.Add(_cancel);
        }
    }

    private void UpdateText(string text)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { _text.Text = text; }
        catch (Exception) { }
    }

    /// <summary>在后台线程执行 work，期间显示进度框；异常在返回时重新抛出。</summary>
    public static void Run(IWin32Window? owner, string text, Action work)
    {
        RunCore(owner, text, (_, _) => work(), false);
    }

    /// <summary>
    /// 可取消的后台操作。取消是协作式的：只在调用方检查 token 的安全点生效。
    /// 返回 false 表示用户取消。
    /// </summary>
    public static bool RunCancellable(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>> work)
    {
        return RunCore(owner, text, work, true);
    }

    private static bool RunCore(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>> work, bool allowCancel)
    {
        using var dlg = new BusyForm(text, allowCancel);
        Task? task = null;

        var progress = new Progress<string>(msg => dlg.UpdateText(msg));

        dlg.Shown += (_, _) =>
        {
            task = Task.Run(() => work(dlg._cts.Token, progress));
            task.ContinueWith(_ =>
            {
                if (dlg.IsDisposed || !dlg.IsHandleCreated) return;
                try
                {
                    dlg.BeginInvoke(new Action(() => { if (!dlg.IsDisposed) dlg.Close(); }));
                }
                catch (Exception)
                {
                    // 窗口已关闭，忽略
                }
            }, TaskScheduler.Default);
        };

        dlg.FormClosing += (_, e) =>
        {
            if (task != null && !task.IsCompleted) e.Cancel = true; // 不允许中途关掉
        };

        dlg.ShowDialog(owner);

        if (task == null) return true;
        try
        {
            task.GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cts.Dispose();
        base.Dispose(disposing);
    }
}
