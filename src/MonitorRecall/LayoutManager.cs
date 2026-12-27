using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static MonitorRecall.Native;

namespace MonitorRecall;

public record WindowInfo(long Handle, string Process, string Class, string Title,
    int ShowCmd, int Left, int Top, int Right, int Bottom, int Flags = 0, string ExePath = "", int TaskbarOrder = -1, bool Hidden = false,
    uint Pid = 0);

public record LayoutData(DateTime Saved, string Monitors, List<WindowInfo> Windows);

/// <param name="Data">保存した（または変更がなく保存を見送った）配置。収集中にモニター構成が変わり破棄した場合は null</param>
/// <param name="Changed">配置に変更があり、ファイルへ書き込んだか</param>
public record SaveResult(LayoutData? Data, bool Changed);

public static class LayoutManager
{
    public static readonly string DefaultPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MonitorRecall", "layout.json");

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>モニター構成を表す文字列（各モニター矩形をソートして連結）</summary>
    public static string MonitorSignature()
    {
        var parts = new List<string>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr m, IntPtr dc, ref RECT r, IntPtr l) =>
        {
            parts.Add($"{r.Left},{r.Top},{r.Right},{r.Bottom}");
            return true;
        }, IntPtr.Zero);
        parts.Sort(StringComparer.Ordinal);
        return string.Join("|", parts);
    }

    /// <summary>保存・復元の対象となるトップレベルウインドウか</summary>
    public static bool IsTarget(IntPtr h)
    {
        // 非表示でも「最小化かつタイトルバーあり」はタスクトレイ格納中（Thunderbird など）とみなして対象にする
        if (!IsWindowVisible(h) && !IsInTray(h)) return false;
        if (GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) return false;          // ダイアログ等
        if ((GetWindowLong(h, -20 /*GWL_EXSTYLE*/) & 0x80 /*WS_EX_TOOLWINDOW*/) != 0) return false;
        DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out int cloaked, sizeof(int));
        if (cloaked != 0) return false;                              // 別仮想デスクトップ等
        if (Title(h).Length == 0) return false;
        GetWindowThreadProcessId(h, out uint pid);
        if (pid == Environment.ProcessId) return false;                     // MonitorRecall 自身
        if (ClassName(h) == "OperationStatusWindow") return false;           // エクスプローラーのコピー進捗ダイアログ
        return true;
    }

    /// <summary>ウインドウの現在の配置。取得できなければ null</summary>
    static WindowInfo? Describe(IntPtr h)
    {
        var p = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(h, ref p)) return null;
        GetWindowThreadProcessId(h, out uint pid);
        string proc;
        try { using var pr = Process.GetProcessById((int)pid); proc = pr.ProcessName; }
        catch { proc = ""; }
        return new WindowInfo(h.ToInt64(), proc, ClassName(h), Title(h), p.showCmd,
            p.rcNormal.Left, p.rcNormal.Top, p.rcNormal.Right, p.rcNormal.Bottom, p.flags, ProcessPath(pid),
            Hidden: !IsWindowVisible(h), Pid: pid);
    }

    static IntPtr MonitorOf(WindowInfo w)
    {
        var r = new RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom };
        return MonitorFromRect(ref r, 2 /*MONITOR_DEFAULTTONEAREST*/);
    }

    public static List<WindowInfo> Capture(bool taskbarOrder = true)
    {
        var handles = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (IsTarget(h)) handles.Add(h);
            return true;
        }, IntPtr.Zero);

        var result = new List<WindowInfo>();
        foreach (var h in handles)
        {
            if (Describe(h) is { } w) result.Add(w);
        }

        if (!taskbarOrder) return result;
        var order = Taskbar.Order(result.Select(w => (new IntPtr(w.Handle), w.Title)).ToList());
        return result.Select((w, i) => w with { TaskbarOrder = order[i] }).ToList();
    }

    static readonly object FileLock = new();

    static readonly string OwnProcessName = Process.GetCurrentProcess().ProcessName;

    /// <summary>履歴として残す件数</summary>
    public const int HistoryLimit = 100;

    /// <summary>この時間内に続いた変更は 1 件の履歴にまとめる</summary>
    static readonly TimeSpan HistoryMergeWindow = TimeSpan.FromMinutes(5);

    public static string HistoryDir(string path) => Path.Combine(Path.GetDirectoryName(path)!, "history");

    /// <summary>履歴ファイルの一覧（新しい順）</summary>
    public static List<string> HistoryFiles(string path)
    {
        var dir = HistoryDir(path);
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*.json").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 保存内容を書き換える必要がないかどうか。タイトルはブラウザなどで頻繁に変わるため比較しない。
    /// ハンドルとプロセス ID は、復元時に同じウインドウかを見分けるので最新に保つ
    /// </summary>
    static bool SamePlacement(LayoutData a, LayoutData b)
    {
        static List<string> Keys(LayoutData d) => d.Windows
            .Select(w => $"{w.Handle}	{w.Pid}	{w.Process}	{w.Class}	{w.ShowCmd}	{w.Left},{w.Top},{w.Right},{w.Bottom}	{w.Flags & WPF_RESTORETOMAXIMIZED}	{w.TaskbarOrder}	{w.Hidden}")
            .Order(StringComparer.Ordinal).ToList();
        return a.Monitors == b.Monitors && Keys(a).SequenceEqual(Keys(b));
    }

    /// <summary>
    /// 履歴に残すべき配置の変化があるか。両方に存在するウインドウ（ハンドルで対応付け）について、
    /// 位置・サイズ・最大化の有無が変わったか、タスクバー上の相対的な並び順が変わったかを見る。
    /// ウインドウの開閉や最小化・元に戻すだけ、他のウインドウの開閉による並び番号のずれは変化とみなさない
    /// </summary>
    static bool Rearranged(LayoutData prev, LayoutData cur)
    {
        if (prev.Monitors != cur.Monitors) return true;
        static bool Maximized(WindowInfo w) => w.ShowCmd == SW_SHOWMAXIMIZED || (w.Flags & WPF_RESTORETOMAXIMIZED) != 0;

        var before = prev.Windows.GroupBy(w => w.Handle).ToDictionary(g => g.Key, g => g.First());
        var pairs = cur.Windows.Where(w => before.ContainsKey(w.Handle)).Select(w => (old: before[w.Handle], now: w)).ToList();
        if (pairs.Any(p => p.old.Left != p.now.Left || p.old.Top != p.now.Top || p.old.Right != p.now.Right ||
                           p.old.Bottom != p.now.Bottom || Maximized(p.old) != Maximized(p.now)))
            return true;

        // 並び順が両方で取れているものだけで相対順序を比べる
        var ordered = pairs.Where(p => p.old.TaskbarOrder >= 0 && p.now.TaskbarOrder >= 0).ToList();
        return !ordered.OrderBy(p => p.old.TaskbarOrder).Select(p => p.now.Handle)
            .SequenceEqual(ordered.OrderBy(p => p.now.TaskbarOrder).Select(p => p.now.Handle));
    }

    /// <summary>保存ファイルに対応するタスクバーのスクリーンショット</summary>
    public static string ScreenshotPath(string path) => Path.ChangeExtension(path, ".png");

    static void DeleteWithScreenshot(string path)
    {
        try { File.Delete(path); } catch { }
        try { File.Delete(ScreenshotPath(path)); } catch { }
    }

    static void AddHistory(string path, LayoutData data, Bitmap? screenshot)
    {
        var dir = HistoryDir(path);
        Directory.CreateDirectory(dir);
        // 並べ替えの途中で何度も保存されるため、直前の履歴が新しいうちは置き換えて 1 件にまとめる。
        // その前の履歴（並べ替える前の配置）は残る
        var latest = HistoryFiles(path).FirstOrDefault();
        if (latest != null && DateTime.Now - File.GetLastWriteTime(latest) < HistoryMergeWindow)
            DeleteWithScreenshot(latest);
        var file = Path.Combine(dir, $"{data.Saved:yyyyMMdd-HHmmss-fff}.json");
        WriteCore(file, data);
        WriteScreenshot(file, screenshot);
        foreach (var old in HistoryFiles(path).Skip(HistoryLimit))
            DeleteWithScreenshot(old);
    }

    static void WriteScreenshot(string path, Bitmap? screenshot)
    {
        var png = ScreenshotPath(path);
        try
        {
            if (screenshot == null) { File.Delete(png); return; }
            var tmp = png + ".tmp";
            screenshot.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
            File.Move(tmp, png, overwrite: true);
        }
        catch { }
    }

    /// <param name="canCommit">書き込み直前に評価し、false なら保存を破棄する（収集中にモニター構成が変わった場合など）</param>
    public static SaveResult Save(string path, Func<bool>? canCommit = null)
    {
        // ウインドウ収集（UI Automation など）は数秒かかることがあるためロックの外で行い、
        // ロックは書き込みの判定と書き込みだけに限る。収集中までロックすると UI スレッドの Load が待たされる
        var signature = MonitorSignature();
        var windows = Capture();
        // タスクトレイに格納中（非表示）のウインドウは列挙されないため、前回の保存内容を引き継ぐ。
        // 引き継がないと、トレイから再表示したときに復元対象から消えている
        LayoutData? prev = null;
        try { prev = Load(path); } catch { }
        if (prev != null)
        {
            // ハンドルが残っている非表示ウインドウに加え、トレイ格納時にウインドウを破棄するアプリのため
            // 「プロセスは動いているが表示中のウインドウが 1 つもない」ものも引き継ぐ
            var running = System.Diagnostics.Process.GetProcesses().Select(pr => { using (pr) return pr.ProcessName; }).ToHashSet();
            var visibleProcs = windows.Select(c => c.Process).ToHashSet();
            // 並び番号は今回のタスクバーから振り直したものと重複・矛盾するため引き継がない。
            // 自分自身は常に列挙対象外なので引き継がない（古いデータに残っていても消す）
            windows.AddRange(prev.Windows.Where(w => w.Process != OwnProcessName && !windows.Any(c => c.Handle == w.Handle) &&
                (IsHiddenAlive(w) || (running.Contains(w.Process) && !visibleProcs.Contains(w.Process))))
                .Select(w => w with { TaskbarOrder = -1, Hidden = true }));
        }

        // 収集には時間がかかるため、その間にモニター構成が変わってウインドウが集約されていたら
        // 崩れた配置で上書きしないよう破棄する
        if (MonitorSignature() != signature || (canCommit != null && !canCommit())) return new(null, false);

        var data = new LayoutData(DateTime.Now, signature, windows);
        // 配置に変更がなければ書き込まない（履歴も増やさない）
        if (prev != null && SamePlacement(prev, data)) return new(prev, false);
        // 履歴で見比べられるよう、保存時のタスクバーを撮っておく
        using var screenshot = Taskbar.Screenshot();
        lock (FileLock)
        {
            WriteCore(path, data);
            WriteScreenshot(path, screenshot);
            // 履歴はウインドウの移動などがあったときだけ残す（開閉・最小化・タスクバーの番号ずれでは増やさない）
            if (prev == null || Rearranged(prev, data))
                try { AddHistory(path, data, screenshot); } catch { }
        }
        return new(data, true);
    }

    public static void Write(string path, LayoutData data)
    {
        lock (FileLock)
        {
            WriteCore(path, data);
            WriteScreenshot(path, null);   // 外部から取り込んだ配置にはスクリーンショットがない
        }
    }

    static void WriteCore(string path, LayoutData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    public static LayoutData? Load(string path)
    {
        string json;
        lock (FileLock)
        {
            if (!File.Exists(path)) return null;
            json = File.ReadAllText(path);
        }
        return JsonSerializer.Deserialize<LayoutData>(json);
    }

    /// <summary>タスクトレイに格納中のウインドウか（非表示・最小化・タイトルバーあり）</summary>
    static bool IsInTray(IntPtr h) =>
        !IsWindowVisible(h) && IsIconic(h) && (GetWindowLong(h, -16 /*GWL_STYLE*/) & 0xC00000 /*WS_CAPTION*/) == 0xC00000;

    /// <summary>保存時のウインドウが今も存在し、非表示（タスクトレイ格納中など）か</summary>
    static bool IsHiddenAlive(WindowInfo w) => IsAlive(w) && !IsWindowVisible(new IntPtr(w.Handle));

    /// <summary>保存時のウインドウが今も存在するか</summary>
    static bool IsAlive(WindowInfo w)
    {
        var h = new IntPtr(w.Handle);
        if (!IsWindow(h) || ClassName(h) != w.Class) return false;
        GetWindowThreadProcessId(h, out uint pid);
        // ハンドルが別プロセスに再利用されていないか確認
        if (w.ExePath.Length > 0) return string.Equals(ProcessPath(pid), w.ExePath, StringComparison.OrdinalIgnoreCase);
        try { using var pr = Process.GetProcessById((int)pid); return pr.ProcessName == w.Process; }
        catch { return false; }
    }

    /// <summary>
    /// 保存データと現在のウインドウを対応付ける（対応するものがなければ target は null）。
    /// 確実なものから順に全体を割り当て、他の保存エントリの本来のウインドウを横取りしないようにする
    /// </summary>
    static List<(WindowInfo saved, WindowInfo? target)> Match(LayoutData data, List<WindowInfo> current)
    {
        var used = new HashSet<long>();
        var targets = new WindowInfo?[data.Windows.Count];
        void Assign(Func<WindowInfo, bool> eligible, Func<WindowInfo, WindowInfo, bool> same)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                var w = data.Windows[i];
                if (targets[i] != null || !eligible(w)) continue;
                targets[i] = current.FirstOrDefault(c => !used.Contains(c.Handle) && c.Process == w.Process && c.Class == w.Class && same(w, c));
                if (targets[i] is { } t) used.Add(t.Handle);
            }
        }

        // 1) 同じウインドウ
        Assign(_ => true, (w, c) => c.Handle == w.Handle);
        // 本来のウインドウが今もある（トレイ格納中・別の仮想デスクトップなど）なら、別のウインドウには割り当てない
        var gone = data.Windows.Where(w => !IsAlive(w)).ToHashSet();
        // 2) 開き直されたウインドウ（タイトルが同じ）
        Assign(gone.Contains, (w, c) => c.Title == w.Title);
        // 3) アプリごと起動し直されたウインドウ（タイトルが変わっていてもよい）。保存時と同じプロセスの
        //    ものは、サブ画面など別のウインドウなので対象にしない
        Assign(gone.Contains, (w, c) => c.Pid != w.Pid);
        return data.Windows.Select((w, i) => (w, targets[i])).ToList();
    }

    /// <summary>
    /// タスクトレイなどから再表示されたウインドウが、保存時と別のモニターに出ていたら保存位置へ戻す。
    /// 新しく開かれたウインドウと取り違えないよう、保存時と同じウインドウ（ハンドル）だけを対象にする
    /// </summary>
    public static bool RestoreOne(string path, IntPtr hwnd)
    {
        LayoutData? data;
        try { data = Load(path); } catch { return false; }

        // 保存時に非表示（タスクトレイ格納中など）だったものだけを戻す。保存時に表示中だったウインドウが
        // 一時的に隠れて再表示されただけの場合に、ユーザーが変えたばかりのサイズを古い保存内容で戻さない
        var w = data?.Windows.FirstOrDefault(x => x.Handle == hwnd.ToInt64() && x.Hidden);
        if (w == null || Describe(hwnd) is not { } cur || cur.Process != w.Process || cur.Class != w.Class) return false;
        // 同じモニターに出ているなら、アプリやユーザーが決めた位置・サイズを尊重する
        if (MonitorOf(cur) == MonitorOf(w)) return false;

        if (cur.ShowCmd == SW_SHOWMAXIMIZED) ShowWindow(hwnd, SW_RESTORE);
        var p = new WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<WINDOWPLACEMENT>(),
            // ユーザーが開いたところなので最小化はせず、最大化だけ再現する
            showCmd = w.ShowCmd == SW_SHOWMAXIMIZED || (w.Flags & WPF_RESTORETOMAXIMIZED) != 0 ? SW_SHOWMAXIMIZED : SW_SHOWNOACTIVATE,
            rcNormal = new RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom },
        };
        if (p.showCmd == SW_SHOWMAXIMIZED)
        {
            // 通常表示で目的のモニターへ移してから最大化する
            var n = p; n.showCmd = SW_SHOWNOACTIVATE;
            SetWindowPlacement(hwnd, ref n);
        }
        return SetWindowPlacement(hwnd, ref p);
    }

    /// <returns>(復元数, 保存数)</returns>
    public static (int restored, int total) Restore(string path)
    {
        var data = Load(path);
        return data == null ? (0, 0) : Restore(data);
    }

    /// <param name="reorderTaskbar">タスクバーボタンの並び順も戻すか（時間がかかるのでプレビューでは省く）</param>
    public static (int restored, int total) Restore(LayoutData data, bool reorderTaskbar = true)
    {
        // 自分自身は対象外（古い保存データに含まれていても動かさない）
        data = data with { Windows = data.Windows.Where(w => w.Process != OwnProcessName).ToList() };
        var current = Capture(taskbarOrder: reorderTaskbar);
        var placed = new List<(IntPtr h, int order, int index)>();
        int count = 0;

        foreach (var (w, target) in Match(data, current))
        {
            if (target == null)
            {
                // トレイに格納中のウインドウは非表示のまま位置だけ戻し、再表示時に正しい位置へ出す
                if (IsHiddenAlive(w))
                {
                    var hp = new WINDOWPLACEMENT
                    {
                        length = Marshal.SizeOf<WINDOWPLACEMENT>(),
                        showCmd = SW_HIDE,
                        flags = w.Flags & WPF_RESTORETOMAXIMIZED,
                        rcNormal = new RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom },
                    };
                    if (SetWindowPlacement(new IntPtr(w.Handle), ref hp)) count++;
                }
                continue;
            }

            var h = new IntPtr(target.Handle);
            if (!IsWindowVisible(h))
            {
                // トレイ格納中は非表示のまま位置だけ戻す（表示するとトレイから出てしまう）
                var tp = new WINDOWPLACEMENT
                {
                    length = Marshal.SizeOf<WINDOWPLACEMENT>(),
                    showCmd = SW_HIDE,
                    flags = w.Flags & WPF_RESTORETOMAXIMIZED,
                    rcNormal = new RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom },
                };
                if (SetWindowPlacement(h, ref tp)) count++;
                continue;
            }
            placed.Add((h, w.TaskbarOrder, placed.Count));
            var p = new WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<WINDOWPLACEMENT>(),
                rcNormal = new RECT { Left = w.Left, Top = w.Top, Right = w.Right, Bottom = w.Bottom },
            };

            // 最大化中のウインドウは一度元に戻さないと別モニターへ移らない
            if (target.ShowCmd == SW_SHOWMAXIMIZED) ShowWindow(h, SW_RESTORE);

            // いったん通常表示で目的のモニターへ移す。最小化のまま位置だけ変えると
            // タスクバーボタンが移動せず、アクティブにした時点で初めて移るため。
            p.showCmd = SW_SHOWNOACTIVATE;
            SetWindowPlacement(h, ref p);

            // 保存時の表示状態に戻す（フォーカスは奪わない）
            p.showCmd = w.ShowCmd switch
            {
                SW_SHOWMAXIMIZED => SW_SHOWMAXIMIZED,
                SW_SHOWMINIMIZED or SW_MINIMIZE or SW_SHOWMINNOACTIVE => SW_SHOWMINNOACTIVE,
                _ => SW_SHOWNOACTIVATE,
            };
            p.flags = w.Flags & WPF_RESTORETOMAXIMIZED;   // 最大化から最小化したものは最大化で戻す
            if (SetWindowPlacement(h, ref p)) count++;
        }

        // タスクバーボタンを保存時の並び順で登録し直す（順序不明のものは後ろへ）
        if (reorderTaskbar && placed.Any(x => x.order >= 0))
        {
            var wanted = placed.OrderBy(x => x.order < 0).ThenBy(x => x.order).ThenBy(x => x.index).Select(x => x.h).ToList();
            // Explorer は非同期に処理するため順序が入れ替わることがある。結果を確かめ、ずれていればやり直す
            for (int attempt = 0; attempt < 3; attempt++)
            {
                Taskbar.Reorder(wanted);
                Thread.Sleep(300);
                if (TaskbarOrderMatches(wanted)) break;
            }
        }

        return (count, data.Windows.Count);
    }

    /// <summary>指定ウインドウのタスクバー上の相対順序が指定どおりか（並びを読めないものは無視）</summary>
    static bool TaskbarOrderMatches(IList<IntPtr> wanted)
    {
        var order = Taskbar.Order(wanted.Select(h => (h, Title(h))).ToList());
        var known = Enumerable.Range(0, wanted.Count).Where(i => order[i] >= 0).ToList();
        if (known.Count == 0) return true;   // 読めなければ確かめようがない
        return known.SequenceEqual(known.OrderBy(i => order[i]));
    }
}
