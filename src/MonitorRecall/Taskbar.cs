using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace MonitorRecall;

/// <summary>タスクバーボタンの並び順の取得と並べ替え</summary>
internal static class Taskbar
{
    /// <summary>全タスクバー（メイン＋セカンダリ）のボタンの名前と矩形を左から順に返す。取得できなければ空</summary>
    static List<(string Name, Rectangle Rect)> Buttons()
    {
        var result = new List<(string Name, Rectangle Rect)>();
        try
        {
            var trays = AutomationElement.RootElement.FindAll(TreeScope.Children, new OrCondition(
                new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_SecondaryTrayWnd")));
            foreach (AutomationElement tray in trays)
            {
                // Windows 10: MSTaskListWClass の子ボタン
                var list = tray.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "MSTaskListWClass"));
                var buttons = list != null
                    ? list.FindAll(TreeScope.Children, Condition.TrueCondition)
                    // Windows 11: XAML のタスクバーボタン
                    : tray.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer"));
                foreach (AutomationElement b in buttons)
                {
                    var r = b.Current.BoundingRectangle;
                    result.Add((b.Current.Name, r.IsEmpty ? Rectangle.Empty
                        : new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height)));
                }
            }
        }
        catch { result.Clear(); }
        return result;
    }

    /// <summary>ボタンとウインドウを突き合わせ、ウインドウごとの並び順（不明は -1）を返す</summary>
    public static int[] Order(IReadOnlyList<(IntPtr Handle, string Title)> windows)
    {
        var order = Enumerable.Repeat(-1, windows.Count).ToArray();
        var buttons = Buttons();
        var used = new bool[buttons.Count];
        bool NameMatches(int button, string title) => buttons[button].Name == title ||
            buttons[button].Name.StartsWith(title + " - ", StringComparison.Ordinal);

        // 同じ名前のフォルダなどはボタン名では区別できないため、まずボタンの位置で対応させる。
        // ボタンのないウインドウには無関係な矩形が返るので、名前も合うものに限る
        for (int i = 0; i < windows.Count; i++)
        {
            if (!Native.GetWindowMinimizeRect(windows[i].Handle, out var r)) continue;
            var center = new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            int j = buttons.FindIndex(b => b.Rect.Contains(center));
            if (j < 0 || used[j] || !NameMatches(j, windows[i].Title)) continue;
            used[j] = true;
            order[i] = j;
        }

        // 位置で決まらなかったものは名前で対応させる。
        // ボタン名は「タイトル - 1 個の実行中ウィンドウ」のように後ろに付くことがある。
        // 「MonitorRecall」が「MonitorRecall - MainForm.cs …」を横取りしないよう、
        // 長いタイトルから順に、候補のうち最も短いボタン名と対応させる
        foreach (int i in Enumerable.Range(0, windows.Count).Where(i => order[i] < 0).OrderByDescending(i => windows[i].Title.Length))
        {
            int best = -1;
            for (int j = 0; j < buttons.Count; j++)
            {
                if (used[j] || !NameMatches(j, windows[i].Title)) continue;
                if (best < 0 || buttons[j].Name.Length < buttons[best].Name.Length) best = j;
            }
            if (best >= 0) { used[best] = true; order[i] = best; }
        }
        return order;
    }

    /// <summary>
    /// 全タスクバー（メイン＋セカンダリ）を撮影し、モニターの左上から順に縦へ並べた 1 枚の画像にする。
    /// 1 本も撮れなければ null
    /// </summary>
    public static Bitmap? Screenshot()
    {
        var bars = new List<(IntPtr Handle, Rectangle Rect)>();
        Native.EnumWindows((h, _) =>
        {
            var cls = Native.ClassName(h);
            if ((cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") && Native.IsWindowVisible(h) &&
                Native.GetWindowRect(h, out var r) && r.Right > r.Left && r.Bottom > r.Top)
                bars.Add((h, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)));
            return true;
        }, IntPtr.Zero);
        if (bars.Count == 0) return null;

        const int gap = 4;
        bars = bars.OrderBy(b => b.Rect.Left).ThenBy(b => b.Rect.Top).ToList();
        var bmp = new Bitmap(bars.Max(b => b.Rect.Width), bars.Sum(b => b.Rect.Height) + gap * (bars.Count - 1));
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            int y = 0;
            foreach (var (h, r) in bars)
            {
                // 画面をそのまま写すと、全画面のアプリや手前のウインドウに覆われたタスクバー
                // （セカンドモニターで起きやすい）や、自動的に隠す設定で画面外に出ているタスクバーが写らない。
                // ウインドウ自身に描かせ、できなかったときだけ画面から写す
                if (!PrintTo(g, h, new Rectangle(0, y, r.Width, r.Height)))
                    g.CopyFromScreen(r.Location, new Point(0, y), r.Size);
                y += r.Height + gap;
            }
            return bmp;
        }
        catch
        {
            bmp.Dispose();   // ロック画面中などで画面を取得できない
            return null;
        }
    }

    /// <summary>ウインドウの内容を PrintWindow で描かせて dest に貼る。できなければ false</summary>
    static bool PrintTo(Graphics g, IntPtr h, Rectangle dest)
    {
        try
        {
            using var shot = new Bitmap(dest.Width, dest.Height);
            using (var sg = Graphics.FromImage(shot))
            {
                var hdc = sg.GetHdc();
                bool ok;
                try { ok = Native.PrintWindow(h, hdc, 2 /*PW_RENDERFULLCONTENT*/); }
                finally { sg.ReleaseHdc(hdc); }
                if (!ok) return false;
            }
            g.DrawImageUnscaled(shot, dest.Location);
            return true;
        }
        catch { return false; }
    }

    /// <summary>指定順にタスクバーへ登録し直す（登録し直したボタンは末尾に並ぶ）</summary>
    public static void Reorder(IList<IntPtr> handles)
    {
        try
        {
            var tb = (ITaskbarList)new CTaskbarList();
            tb.HrInit();
            // 先に全部外してから順に追加する。Explorer は非同期に処理するため、間隔を空ける
            foreach (var h in handles) tb.DeleteTab(h);
            Thread.Sleep(300);
            foreach (var h in handles)
            {
                tb.AddTab(h);
                Thread.Sleep(100);
            }
            Marshal.ReleaseComObject(tb);
        }
        catch { }
    }

    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    class CTaskbarList { }

    [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }
}
