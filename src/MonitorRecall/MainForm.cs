namespace MonitorRecall;

internal sealed partial class MainForm : Form
{
    readonly string _path;
    readonly AppSettings _settings;
    readonly LayoutWatcher _watcher;
    readonly bool _startHidden;
    bool _loading;
    bool _exiting;

    /// <summary>デザイナー用</summary>
    public MainForm() : this(LayoutManager.DefaultPath, new AppSettings(), false) { }

    public MainForm(string path, AppSettings settings, bool startHidden)
    {
        InitializeComponent();

        _path = path;
        _settings = settings;
        _startHidden = startHidden;
        _watcher = new LayoutWatcher(path, settings.IntervalSeconds, settings.RestoreDelaySeconds);

        Icon = LoadAppIcon(Size.Empty);
        trayIcon.Icon = LoadAppIcon(SystemInformation.SmallIconSize);

        // 設定値を画面へ反映（反映中の変更イベントは無視）
        _loading = true;
        numInterval.Value = Math.Clamp(settings.IntervalSeconds, (int)numInterval.Minimum, (int)numInterval.Maximum);
        numDelay.Value = Math.Clamp(settings.RestoreDelaySeconds, (int)numDelay.Minimum, (int)numDelay.Maximum);
        chkWatch.Checked = settings.AutoWatch;
        chkStartup.Checked = Startup.IsEnabled;
        _loading = false;

        _watcher.Log += AppendLog;
        _watcher.StateChanged += RefreshView;

        if (settings.AutoWatch) _watcher.Start();
        RefreshView();
    }

    // ---- イベントハンドラ ----

    void btnSave_Click(object? sender, EventArgs e) => _watcher.Save();
    void btnRestore_Click(object? sender, EventArgs e) => _watcher.Restore();
    void btnBaseline_Click(object? sender, EventArgs e) => _watcher.ResetBaseline();

    void mnuExport_Click(object? sender, EventArgs e)
    {
        if (dlgExport.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            SettingsTransfer.Export(dlgExport.FileName, _settings, LayoutManager.Load(_path));
            AppendLog($"設定をエクスポートしました: {dlgExport.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "エクスポートに失敗しました", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void mnuImport_Click(object? sender, EventArgs e)
    {
        if (dlgImport.ShowDialog(this) != DialogResult.OK) return;
        ExportData data;
        try { data = SettingsTransfer.Import(dlgImport.FileName); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "インポートに失敗しました", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 設定を反映（画面 → 変更イベントで監視と settings.json に反映される）
        _settings.IntervalSeconds = data.Settings.IntervalSeconds;
        _settings.RestoreDelaySeconds = data.Settings.RestoreDelaySeconds;
        _settings.AutoWatch = data.Settings.AutoWatch;
        _loading = true;
        numInterval.Value = Math.Clamp(_settings.IntervalSeconds, (int)numInterval.Minimum, (int)numInterval.Maximum);
        numDelay.Value = Math.Clamp(_settings.RestoreDelaySeconds, (int)numDelay.Minimum, (int)numDelay.Maximum);
        chkWatch.Checked = _settings.AutoWatch;
        _loading = false;
        _settings.IntervalSeconds = (int)numInterval.Value;
        _settings.RestoreDelaySeconds = (int)numDelay.Value;
        _watcher.SetInterval(_settings.IntervalSeconds);
        _watcher.SetRestoreDelay(_settings.RestoreDelaySeconds);
        _settings.Save();
        AppendLog($"設定をインポートしました: {dlgImport.FileName}");

        // 配置は自動保存で上書きされるため、取り込む場合はその場で復元する
        if (data.Layout is { Windows.Count: > 0 } layout &&
            MessageBox.Show(this,
                $"ファイルには {layout.Windows.Count} 個のウインドウ配置（{layout.Saved:yyyy/MM/dd HH:mm} 保存）が含まれています。\n今すぐこの配置に復元しますか？",
                "配置の復元", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            LayoutManager.Write(_path, layout);
            _watcher.Restore();
        }

        if (_settings.AutoWatch) _watcher.Start(); else _watcher.Stop();
        RefreshView();
    }

    // ---- 履歴 ----
    // 先頭は最新の保存内容、以降は履歴（新しい順）。選択した配置を保存したときのタスクバーを下に表示する。

    sealed record HistoryEntry(string File, LayoutData Data, bool Latest)
    {
        public override string ToString() =>
            (Latest ? "最新  " : "") + $"{Data.Saved:yyyy/MM/dd HH:mm:ss}（{Data.Windows.Count} 個 / {LayoutWatcher.MonitorCount(Data.Monitors)} 台）";
    }

    /// <summary>履歴一覧を読み直す。選択中の項目はファイル名で引き継ぐ</summary>
    void RefreshHistory()
    {
        var selected = (lstHistory.SelectedItem as HistoryEntry)?.File;
        var entries = new List<HistoryEntry>();
        try { if (LayoutManager.Load(_path) is { } latest) entries.Add(new(_path, latest, true)); } catch { }
        foreach (var file in LayoutManager.HistoryFiles(_path))
        {
            try { if (LayoutManager.Load(file) is { } d) entries.Add(new(file, d, false)); } catch { }
        }

        lstHistory.BeginUpdate();
        lstHistory.Items.Clear();
        foreach (var e in entries) lstHistory.Items.Add(e);
        int idx = entries.FindIndex(e => e.File == selected);
        lstHistory.SelectedIndex = idx >= 0 ? idx : (entries.Count > 0 ? 0 : -1);
        lstHistory.EndUpdate();
        lstHistory_SelectedIndexChanged(lstHistory, EventArgs.Empty);
    }

    void lstHistory_SelectedIndexChanged(object? sender, EventArgs e)
    {
        btnRestoreHistory.Enabled = lstHistory.SelectedItem != null;
        ShowTaskbar((lstHistory.SelectedItem as HistoryEntry)?.File);
    }

    // ---- タスクバーのスクリーンショット ----

    string? _shownShot;          // 表示中の画像ファイル
    DateTime _shownShotTime;     // その更新日時（最新の配置は同じファイル名のまま書き換わる）

    /// <summary>保存ファイルに対応するタスクバーのスクリーンショットを表示する</summary>
    void ShowTaskbar(string? file)
    {
        var png = file == null ? null : LayoutManager.ScreenshotPath(file);
        var time = png != null && File.Exists(png) ? File.GetLastWriteTime(png) : DateTime.MinValue;
        if (png == _shownShot && time == _shownShotTime) return;
        _shownShot = png;
        _shownShotTime = time;

        Image? image = null;
        if (time != DateTime.MinValue)
        {
            // FromFile はファイルをロックし続けるため、メモリーへ読み込んで複製する
            try
            {
                using var ms = new MemoryStream(File.ReadAllBytes(png!));
                using var loaded = Image.FromStream(ms);
                image = new Bitmap(loaded);
            }
            catch { }
        }
        var old = picTaskbar.Image;
        picTaskbar.Image = image;
        old?.Dispose();
        tipMain.SetToolTip(picTaskbar, image != null ? "保存時のタスクバー（ダブルクリックで原寸表示）" : "この配置にはタスクバーの画像がありません");
        FitTaskbarHeight();
    }

    /// <summary>画像の縦横比に合わせてプレビュー欄の高さを決める（幅いっぱいに表示）</summary>
    void FitTaskbarHeight()
    {
        int h = picTaskbar.Image is { } img && img.Width > 0
            ? picTaskbar.Width * img.Height / img.Width
            : LogicalToDeviceUnits(24);
        h = Math.Clamp(h, LogicalToDeviceUnits(24), LogicalToDeviceUnits(200));
        int frame = grpPreview.Height - picTaskbar.Height;   // グループボックスの枠と見出しの分
        if (picTaskbar.Height != h) grpPreview.Height = h + frame;
    }

    void picTaskbar_SizeChanged(object? sender, EventArgs e) => FitTaskbarHeight();

    void picTaskbar_DoubleClick(object? sender, EventArgs e)
    {
        if (_shownShot == null || picTaskbar.Image == null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_shownShot) { UseShellExecute = true }); }
        catch (Exception ex) { AppendLog("画像を開けませんでした: " + ex.Message); }
    }

    void btnRestoreHistory_Click(object? sender, EventArgs e)
    {
        if (lstHistory.SelectedItem is not HistoryEntry entry) return;
        if (!entry.Latest) AppendLog($"履歴から復元します: {entry.Data.Saved:yyyy/MM/dd HH:mm:ss}");
        _watcher.Restore(entry.File);
    }

    void chkWatch_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        if (chkWatch.Checked) _watcher.Start(); else _watcher.Stop();
        _settings.AutoWatch = chkWatch.Checked;
        _settings.Save();
    }

    void numInterval_ValueChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        _settings.IntervalSeconds = (int)numInterval.Value;
        _watcher.SetInterval(_settings.IntervalSeconds);
        _settings.Save();
    }

    void numDelay_ValueChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        _settings.RestoreDelaySeconds = (int)numDelay.Value;
        _watcher.SetRestoreDelay(_settings.RestoreDelaySeconds);
        _settings.Save();
    }

    void chkStartup_CheckedChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        try
        {
            Startup.IsEnabled = chkStartup.Checked;
            AppendLog(chkStartup.Checked ? "ログオン時の自動起動を有効にしました" : "ログオン時の自動起動を無効にしました");
        }
        catch (Exception ex) { AppendLog("自動起動の設定に失敗しました: " + ex.Message); }
    }

    void mnuShow_Click(object? sender, EventArgs e) => ShowMain();

    void mnuExit_Click(object? sender, EventArgs e)
    {
        _exiting = true;
        Close();
    }

    // ---- フォーム制御 ----

    protected override void SetVisibleCore(bool value)
    {
        // --minimized 起動時は最初の表示を抑止してトレイのみにする
        if (_startHidden && !IsHandleCreated)
        {
            CreateHandle();
            value = false;
        }
        base.SetVisibleCore(value);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // コンストラクターの時点では非表示のため履歴が読み込まれていない
        RefreshHistory();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // × ボタンはトレイへ格納。終了はトレイメニューから
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            trayIcon.ShowBalloonTip(2000, "MonitorRecall", "タスクトレイで動作を続けます", ToolTipIcon.Info);
            return;
        }
        _watcher.Dispose();
        trayIcon.Visible = false;
        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_SHOWME) ShowMain();
        base.WndProc(ref m);
    }

    void ShowMain()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        RefreshView();
    }

    void RefreshView()
    {
        if (InvokeRequired) { BeginInvoke(RefreshView); return; }

        var current = LayoutManager.MonitorSignature();
        bool normal = current == _watcher.BaselineSignature;

        if (!_watcher.Enabled) { lblWatch.Text = "停止中"; lblWatch.ForeColor = SystemColors.GrayText; }
        else if (_watcher.RestorePending) { lblWatch.Text = "復元待ち"; lblWatch.ForeColor = Color.DarkOrange; }
        else if (normal) { lblWatch.Text = "監視中（自動保存しています）"; lblWatch.ForeColor = Color.ForestGreen; }
        else { lblWatch.Text = "保存停止中（モニター構成が基準と異なります）"; lblWatch.ForeColor = Color.Firebrick; }

        lblMonitor.Text = $"現在 {LayoutWatcher.MonitorCount(current)} 台 / 基準 {LayoutWatcher.MonitorCount(_watcher.BaselineSignature)} 台";

        var data = LayoutManager.Load(_path);
        lblSaved.Text = data == null ? "なし" : $"{data.Saved:yyyy/MM/dd HH:mm:ss}（{data.Windows.Count} 個）";
        var tip = $"MonitorRecall - {lblWatch.Text}";
        trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;   // NotifyIcon.Text は 63 文字まで

        // トレイ格納中は一覧を作り直さない（表示したときに ShowMain から更新される）
        if (!Visible) return;

        RefreshHistory();
    }

    /// <summary>埋め込みリソースの app.ico を読み込む（size が空なら全サイズ入り）</summary>
    static Icon LoadAppIcon(Size size)
    {
        using var s = typeof(MainForm).Assembly.GetManifestResourceStream("MonitorRecall.app.ico");
        if (s == null) return SystemIcons.Application;
        return size.IsEmpty ? new Icon(s) : new Icon(s, size);
    }

    void AppendLog(string msg)
    {
        if (InvokeRequired) { BeginInvoke(() => AppendLog(msg)); return; }
        txtLog.AppendText($"{DateTime.Now:HH:mm:ss}  {msg}{Environment.NewLine}");
    }
}
