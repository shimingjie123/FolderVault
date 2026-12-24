using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>跑耗时操作时显示的模态进度框，避免主窗口"未响应"。</summary>
internal sealed class BusyForm : Form
{
    private readonly Label _text;
    private readonly Label? _detail;
    private readonly UiProgressBar? _bar;
    private readonly Button? _cancel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastSampleBytes;
    private long _lastSampleMs;
    private double _speed;
    private bool _allowClose;

    private BusyForm(string text, bool allowCancel, bool showProgress)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        Text = "FolderVault";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ControlBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(460, allowCancel ? (showProgress ? 178 : 138) : (showProgress ? 132 : 100));
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        _text = new Label
        {
            Text = text,
            Left = 20,
            Top = 18,
            Width = 420,
            Height = 40,
            Font = Theme.Ui(10F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            UseMnemonic = false
        };
        Controls.Add(_text);

        _bar = new UiProgressBar
        {
            Left = 20,
            Top = 64,
            Width = 420,
            Height = 10,
            Indeterminate = !showProgress,
            Maximum = 1000
        };
        Controls.Add(_bar);

        if (showProgress)
        {
            _detail = new Label
            {
                Text = "准备中…",
                Left = 20,
                Top = 84,
                Width = 420,
                Height = 22,
                ForeColor = Theme.TextSecondary,
                BackColor = Color.Transparent,
                AutoEllipsis = true
            };
            Controls.Add(_detail);
        }

        if (allowCancel)
        {
            _cancel = Theme.Button("取消", UiButtonKind.Secondary, autoSize: false);
            _cancel.Left = 344;
            _cancel.Top = ClientSize.Height - 16 - 34;
            _cancel.Width = 96;
            _cancel.Height = 34;
            _cancel.Click += (_, _) =>
            {
                _cancel.Enabled = false;
                _text.Text = "正在安全停止，请稍候…";
                _cts.Cancel();
            };
            Controls.Add(_cancel);
        }
        UiScale.Apply(this);
    }

    private void UpdateText(string text)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { _text.Text = text; }
        catch (Exception) { }
    }

    private void UpdateProgress(ProgressInfo info)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            long now = _clock.ElapsedMilliseconds;
            long deltaMs = now - _lastSampleMs;
            if (deltaMs >= 300)
            {
                long delta = info.BytesDone - _lastSampleBytes;
                if (delta > 0)
                {
                    double instant = delta * 1000.0 / deltaMs;
                    _speed = _speed <= 0 ? instant : _speed * 0.6 + instant * 0.4; // 平滑，避免数字乱跳
                }
                else if (deltaMs > 3000)
                {
                    _speed = 0; // 长时间没进展，不再显示过期的速度
                }
                _lastSampleBytes = info.BytesDone;
                _lastSampleMs = now;
            }

            if (_bar != null && info.BytesTotal > 0)
                _bar.Value = Math.Clamp((int)Math.Round(info.Fraction * 1000), 0, 1000);
            if (_detail != null)
                _detail.Text = info.Describe(_speed) +
                               (string.IsNullOrEmpty(info.ItemName) ? "" : "｜" + info.ItemName);
        }
        catch (Exception) { }
    }


    /// <summary>在后台线程执行 work，期间显示进度框；异常在返回时重新抛出。</summary>
    public static void Run(IWin32Window? owner, string text, Action work)
    {
        RunCore(owner, text, (_, _) => work(), false, false);
    }

    /// <summary>
    /// 可取消的后台操作。取消是协作式的：只在调用方检查 token 的安全点生效。
    /// 返回 false 表示用户取消。
    /// </summary>
    public static bool RunCancellable(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>> work)
    {
        return RunCore(owner, text, work, true, false);
    }

    /// <summary>Q-12：带真实字节进度的可取消操作（进度条 + 速度 + 剩余时间）。</summary>
    public static bool RunProgress(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>, IProgress<ProgressInfo>> work)
    {
        using var dlg = new BusyForm(text, true, true);
        Task? task = null;

        var textProgress = new Progress<string>(msg => dlg.UpdateText(msg));
        var byteProgress = new Progress<ProgressInfo>(info => dlg.UpdateProgress(info));

        dlg.Shown += (_, _) =>
        {
            task = Task.Run(() => work(dlg._cts.Token, textProgress, byteProgress));
            task.ContinueWith(_ => CloseWhenDone(dlg), TaskScheduler.Default);
        };

        dlg.FormClosing += (_, e) =>
        {
            if (task != null && !task.IsCompleted) e.Cancel = true;
        };

        dlg.ShowDialog(owner);
        return Finish(task, dlg._cts.Token);
    }

    // ---------- A-06 第二步：异步版本（不再用 ShowDialog 阻塞调用线程） ----------
    //
    // 差异只在"谁来等"：以前调用线程在 ShowDialog 的嵌套消息循环里等，现在用 await 等。
    // 操作仍然在线程池上跑，进度/速度/ETA/取消语义完全不变；主窗口在等待期间照常重绘，
    // 异常在 await 处重新抛出，不会像 GetResult 那样把异常包进 AggregateException。
    //
    // 模态感不变：进度框 Show(owner) 后把 owner 临时禁用，结束后无论成功失败都恢复。
    // Program.cs 的右键/命令行入口没有消息循环，继续用上面的同步版本。

    /// <summary>异步版本：在后台执行 work，完成时返回。</summary>
    public static Task RunAsync(IWin32Window? owner, string text, Action work) =>
        RunCoreAsync(owner, text, (_, _, _) => { work(); return Task.CompletedTask; }, false, false);

    /// <summary>异步可取消版本；返回 false 表示用户取消。</summary>
    public static Task<bool> RunCancellableAsync(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>> work) =>
        RunCoreAsync(owner, text, (ct, status, _) => { work(ct, status); return Task.CompletedTask; },
            true, false);

    /// <summary>异步的真实字节进度版本；返回 false 表示用户取消。</summary>
    public static Task<bool> RunProgressAsync(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>, IProgress<ProgressInfo>> work) =>
        RunCoreAsync(owner, text, (ct, status, bytes) => { work(ct, status, bytes); return Task.CompletedTask; },
            true, true);

    private static async Task<bool> RunCoreAsync(IWin32Window? owner, string text,
        Func<CancellationToken, IProgress<string>, IProgress<ProgressInfo>, Task> work,
        bool allowCancel, bool showProgress)
    {
        using var dlg = new BusyForm(text, allowCancel, showProgress);
        var textProgress = new Progress<string>(msg => dlg.UpdateText(msg));
        var byteProgress = new Progress<ProgressInfo>(info => dlg.UpdateProgress(info));

        // 进度框不是模态窗口，靠临时禁用 owner 保持"只能等它结束"的语义；
        // 结束时必须恢复，否则用户会得到一个再也点不动的窗口。
        Control? ownerControl = owner as Control;
        bool ownerWasEnabled = ownerControl?.Enabled ?? true;
        if (ownerControl != null) ownerControl.Enabled = false;

        bool shown = false;
        try
        {
            dlg.Show(owner);
            shown = true;
            await Task.Run(() => work(dlg._cts.Token, textProgress, byteProgress)).ConfigureAwait(true);
            // 完成后再复查一次取消：即使工作恰好跑完或忘了在末尾检查，用户点了取消也一律按“已取消”返回 false，
            // 由调用方走取消分支，不把半完成结果当成成功。
            if (dlg._cts.IsCancellationRequested) return false;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (shown) dlg.CloseFromHost();
            if (ownerControl != null) ownerControl.Enabled = ownerWasEnabled;
        }
    }

    private static bool RunCore(IWin32Window? owner, string text,
        Action<CancellationToken, IProgress<string>> work, bool allowCancel, bool showProgress)
    {
        using var dlg = new BusyForm(text, allowCancel, showProgress);
        Task? task = null;

        var progress = new Progress<string>(msg => dlg.UpdateText(msg));

        dlg.Shown += (_, _) =>
        {
            task = Task.Run(() => work(dlg._cts.Token, progress));
            task.ContinueWith(_ => CloseWhenDone(dlg), TaskScheduler.Default);
        };

        dlg.FormClosing += (_, e) =>
        {
            if (task != null && !task.IsCompleted) e.Cancel = true; // 不允许中途关掉
        };

        dlg.ShowDialog(owner);
        return Finish(task, dlg._cts.Token);
    }

    private static void CloseWhenDone(BusyForm dlg)
    {
        if (dlg.IsDisposed || !dlg.IsHandleCreated) return;
        try
        {
            dlg.BeginInvoke(new Action(() => dlg.CloseFromHost()));
        }
        catch (Exception)
        {
            // 窗口已关闭，忽略
        }
    }

    /// <summary>由宿主关闭（操作结束或已取消）；用户按 Alt+F4 等不算。</summary>
    private void CloseFromHost()
    {
        _allowClose = true;
        if (!IsDisposed && !Disposing) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 操作还在跑时不允许用户关掉进度框：取消请走「取消」按钮（协作式，安全点收尾）。
        if (!_allowClose) e.Cancel = true;
        base.OnFormClosing(e);
    }

    private static bool Finish(Task? task, CancellationToken token = default)
    {
        if (task == null) return !token.IsCancellationRequested;
        try
        {
            task.GetAwaiter().GetResult();
            // 操作跑完后再复查一次：取消信号已发出时一律按取消处理
            return !token.IsCancellationRequested;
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
