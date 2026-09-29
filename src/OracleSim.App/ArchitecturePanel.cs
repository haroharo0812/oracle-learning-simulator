using System.Drawing.Drawing2D;
using OracleSim.Engine;

namespace OracleSim.App;

/// <summary>
/// インスタンス(SGA・バックグラウンド・プロセス・サーバー・プロセス)とデータベース(ファイル群)の構成図。
/// エンジンのイベントに合わせて、動いたプロセスとデータの流れを光らせる。
/// </summary>
sealed class ArchitecturePanel : Control
{
    LabContext _lab;
    readonly Dictionary<string, DateTime> _active = new();
    readonly Dictionary<string, DateTime> _flows = new();
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 80 };
    readonly ToolTip _tip = new();
    readonly List<(Rectangle Rect, string Text)> _hits = new();
    string _lastTip;
    const double Glow = 2.6; // 秒

    public ArchitecturePanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        BackColor = Color.White;
        _timer.Tick += (_, _) => { if (_active.Values.Concat(_flows.Values).Any(t => (DateTime.Now - t).TotalSeconds < Glow + 0.2)) Invalidate(); };
        _timer.Start();
        _tip.InitialDelay = 200;
    }

    public void Attach(LabContext lab)
    {
        _lab = lab;
        Invalidate();
    }

    /// <summary>エンジンのイベントを受けて、光らせる部品と流れを決める。</summary>
    public void OnEvent(ArchEvent e)
    {
        var now = DateTime.Now;
        _active[e.Process ?? "SERVER"] = now;
        switch (e.Kind)
        {
            case "SERVER_READ": _flows["DF->BC"] = now; break;
            case "BUFFER_DIRTY": case "DML": _flows["SP->BC"] = now; _flows["SP->RB"] = now; break;
            case "REDO_GEN": _flows["SP->RB"] = now; break;
            case "LGWR": _flows["RB->LOG"] = now; break;
            case "DBWR": _flows["BC->DF"] = now; break;
            case "CKPT": _flows["CKPT->CF"] = now; _flows["CKPT->DF"] = now; break;
            case "LOG_SWITCH": _flows["RB->LOG"] = now; break;
            case "ARCH": _flows["LOG->ARC"] = now; break;
            case "CR_READ": case "FLASHBACK_QUERY": _flows["UNDO->SP"] = now; break;
            case "SMON": _flows["LOG->DF"] = now; break;
            case "RMAN": _flows["RMAN"] = now; break;
            case "COMMIT": _active["LGWR"] = now; _flows["RB->LOG"] = now; break;
        }
        Invalidate();
    }

    double Heat(string key, Dictionary<string, DateTime> map)
    {
        if (!map.TryGetValue(key, out var t)) return 0;
        var s = (DateTime.Now - t).TotalSeconds;
        return s >= Glow ? 0 : 1 - s / Glow;
    }

    static Color Mix(Color a, Color b, double t) =>
        Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = _hits.LastOrDefault(h => h.Rect.Contains(e.Location));
        if (hit.Text != _lastTip)
        {
            _lastTip = hit.Text;
            if (hit.Text == null) _tip.Hide(this);
            else _tip.Show(hit.Text, this, e.X + 14, e.Y + 16, 8000);
        }
    }

    // ===================== 描画 =====================
    protected override void OnPaint(PaintEventArgs pe)
    {
        var g = pe.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.White);
        _hits.Clear();
        if (_lab == null) return;
        var srv = _lab.Server;
        int W = ClientSize.Width, H = ClientSize.Height;
        if (W < 300 || H < 300) return;

        using var fTitle = Theme.Ui(10.5f, FontStyle.Bold);
        using var fText = Theme.Ui(8.5f);
        using var fSmall = Theme.Ui(7.5f);
        using var fMono = Theme.Mono(8f);

        // ---- 見出し ----
        var st = srv.State switch
        {
            InstanceState.Open => ("OPEN", Theme.Good),
            InstanceState.Mount => ("MOUNTED", Theme.Warn),
            InstanceState.NoMount => ("STARTED(NOMOUNT)", Theme.Warn),
            _ => ("停止中(SHUTDOWN)", Theme.Bad)
        };
        g.DrawString("インスタンス FREE", fTitle, Brushes.Black, 10, 8);
        var badge = new Rectangle(160, 6, 170, 22);
        using (var b = new SolidBrush(st.Item2)) g.FillRoundedRectangle(b, badge, 8);
        g.DrawString(st.Item1, fText, Brushes.White, badge, Center());
        g.DrawString($"SCN {srv.Scn:N0}   チェックポイント SCN {srv.CheckpointScn:N0}   {(srv.ArchiveLogMode ? "ARCHIVELOG" : "NOARCHIVELOG")}{(srv.NeedsCrashRecovery ? "   ※次回起動時にインスタンス・リカバリ" : "")}", fText, Brushes.DimGray, 340, 9);

        int top = 36;
        int instH = (int)(H * 0.50);
        var inst = new Rectangle(8, top, W - 16, instH);
        bool up = srv.State != InstanceState.Shutdown;
        using (var pen = new Pen(up ? Color.FromArgb(80, 120, 180) : Color.Silver, 2) { DashStyle = up ? DashStyle.Solid : DashStyle.Dash })
        {
            using var fill = new SolidBrush(up ? Color.FromArgb(244, 248, 253) : Color.FromArgb(248, 248, 248));
            g.FillRoundedRectangle(fill, inst, 10);
            g.DrawRoundedRectangle(pen, inst, 10);
        }
        g.DrawString("インスタンス(メモリとプロセス)", fText, new SolidBrush(Color.FromArgb(60, 90, 140)), inst.X + 8, inst.Y + 4);

        // ---- サーバー・プロセス(セッション) ----
        int spW = Math.Max(150, W / 6);
        var spArea = new Rectangle(inst.X + 10, inst.Y + 26, spW, instH - 36);
        DrawServerProcesses(g, spArea, fText, fSmall);

        // ---- SGA ----
        var sga = new Rectangle(spArea.Right + 18, inst.Y + 26, inst.Right - spArea.Right - 30, (int)(instH * 0.58));
        DrawSga(g, sga, up, fText, fSmall, fMono);

        // ---- バックグラウンド・プロセス ----
        var bg = new Rectangle(sga.X, sga.Bottom + 8, sga.Width, inst.Bottom - sga.Bottom - 14);
        var procPos = DrawBackground(g, bg, up, fText, fSmall);

        // ---- データベース(ファイル) ----
        var db = new Rectangle(8, inst.Bottom + 14, W - 16, H - inst.Bottom - 22);
        bool mounted = srv.State is InstanceState.Mount or InstanceState.Open;
        using (var fill = new SolidBrush(Color.FromArgb(252, 249, 243)))
            g.FillRoundedRectangle(fill, db, 10);
        using (var pen = new Pen(Color.FromArgb(170, 130, 70), 2)) g.DrawRoundedRectangle(pen, db, 10);
        g.DrawString($"データベース(ディスク上のファイル){(mounted ? "" : "  ※ 制御ファイル未オープン")}", fText, new SolidBrush(Color.FromArgb(130, 90, 30)), db.X + 8, db.Y + 4);
        var fileAreas = DrawFiles(g, db, fText, fSmall, fMono);

        // ---- データの流れ(矢印) ----
        DrawFlows(g, procPos, fileAreas, sga);
    }

    Rectangle _bcRect, _rbRect, _spRect, _undoRect;

    void DrawServerProcesses(Graphics g, Rectangle area, Font f, Font fs)
    {
        g.DrawString("サーバー・プロセス(PGA)", fs, Brushes.DimGray, area.X, area.Y - 2);
        var sessions = _lab.Server.Sessions.Where(s => s.Label is "A" or "B" or "RMAN").ToList();
        foreach (var lbl in new[] { "A", "B" })
            if (!sessions.Any(s => s.Label == lbl)) sessions.Add(null);
        int y = area.Y + 16;
        int h = Math.Min(64, (area.Height - 20) / 3);
        double heat = Heat("SERVER", _active);
        var shown = new[] { _lab.A.Session, _lab.B.Session };
        foreach (var s in shown)
        {
            var r = new Rectangle(area.X, y, area.Width, h - 6);
            bool conn = s.Connected;
            var back = !conn ? Color.FromArgb(240, 240, 240) : s.Wait != null ? Color.FromArgb(255, 236, 200) : Mix(Color.FromArgb(232, 244, 255), Color.FromArgb(255, 250, 190), heat);
            using (var b = new SolidBrush(back)) g.FillRoundedRectangle(b, r, 6);
            using (var p = new Pen(s.Wait != null ? Theme.Warn : Color.FromArgb(90, 130, 190), s.Wait != null ? 2 : 1)) g.DrawRoundedRectangle(p, r, 6);
            var title = $"セッション {s.Label}" + (conn ? $"  SID {s.Sid}" : "(未接続)");
            g.DrawString(title, f, Brushes.Black, r.X + 6, r.Y + 3);
            if (conn)
            {
                var sub = $"{s.UserName}@{s.ConName}" + (s.Txn != null ? $"  TX {s.Txn.Xid}" : "");
                g.DrawString(sub, fs, Brushes.DimGray, r.X + 6, r.Y + 20);
                if (s.Wait != null) g.DrawString("待機: " + s.Wait.Event, fs, new SolidBrush(Theme.Bad), r.X + 6, r.Y + 34);
                else if (s.Txn != null) g.DrawString($"UNDO {s.Txn.UsedUrec} レコード / REDO {s.Txn.RedoBytes:N0} B", fs, Brushes.DimGray, r.X + 6, r.Y + 34);
            }
            _hits.Add((r, conn ? $"セッション {s.Label}: SID={s.Sid} SERIAL#={s.Serial}\nユーザー {s.UserName} / コンテナ {s.ConName}\n{(s.Txn != null ? $"トランザクション中 XID={s.Txn.Xid} 開始SCN={s.Txn.StartScn}" : "トランザクションなし")}{(s.Wait != null ? $"\n待機イベント: {s.Wait.Event}" : "")}" : $"セッション {s.Label} は接続していません"));
            y += h;
        }
        var rman = new Rectangle(area.X, y, area.Width, Math.Min(34, h - 10));
        double rh = Heat("RMAN", _flows);
        using (var b = new SolidBrush(Mix(Color.FromArgb(245, 240, 250), Color.FromArgb(255, 230, 160), rh))) g.FillRoundedRectangle(b, rman, 6);
        g.DrawRoundedRectangle(Pens.MediumPurple, rman, 6);
        g.DrawString("RMAN(チャネル ORA_DISK_1)", fs, Brushes.Indigo, rman.X + 6, rman.Y + 9);
        _hits.Add((rman, "RMAN のチャネル(サーバー・プロセス)。バックアップ・リストア時にデータファイルを読み書きします。"));
    }

    void DrawSga(Graphics g, Rectangle sga, bool up, Font f, Font fs, Font fm)
    {
        var srv = _lab.Server;
        using (var b = new SolidBrush(up ? Color.FromArgb(230, 240, 252) : Color.FromArgb(242, 242, 242))) g.FillRoundedRectangle(b, sga, 8);
        g.DrawRoundedRectangle(new Pen(Color.FromArgb(110, 150, 210), 1.5f), sga, 8);
        g.DrawString(up ? $"SGA(システム・グローバル領域) {srv.SgaTotal / 1048576:N0} MB" : "SGA は確保されていません", f, Brushes.MidnightBlue, sga.X + 8, sga.Y + 4);
        _hits.Add((new Rectangle(sga.X, sga.Y, sga.Width, 20), "SGA: すべてのサーバー・プロセスとバックグラウンド・プロセスが共有するメモリ。STARTUP NOMOUNT の段階で確保されます。"));
        if (!up) return;

        int pad = 8;
        int x = sga.X + pad, y = sga.Y + 24;
        int w = sga.Width - pad * 2, h = sga.Height - 32;
        int colW = (w - pad * 2) / 3;
        // 共有プール
        _spRect = new Rectangle(x, y, colW, h);
        double sh = Heat("SP->BC", _flows);
        using (var b = new SolidBrush(Mix(Color.White, Color.FromArgb(255, 250, 200), sh))) g.FillRectangle(b, _spRect);
        g.DrawRectangle(Pens.SteelBlue, _spRect);
        g.DrawString("共有プール 256MB", f, Brushes.Black, x + 4, y + 3);
        g.DrawString("・ライブラリ・キャッシュ\n  (解析済み SQL・実行計画)\n・ディクショナリ・キャッシュ\n  (表や列の定義)", fs, Brushes.DimGray, x + 4, y + 22);
        _hits.Add((_spRect, "共有プール: SQL の解析結果(カーソル)や実行計画、データ・ディクショナリの情報をキャッシュします。同じ SQL を再利用すると解析が省けます(ソフト・パース)。"));
        // UNDO(バッファキャッシュ内の UNDO ブロック)
        _undoRect = new Rectangle(x + 4, _spRect.Bottom - 30, colW - 8, 24);

        // バッファキャッシュ
        _bcRect = new Rectangle(x + colW + pad, y, colW, h);
        g.FillRectangle(Brushes.White, _bcRect);
        g.DrawRectangle(Pens.SteelBlue, _bcRect);
        int cached = srv.CachedBlocks.Count, dirty = srv.DirtyBlocks.Count;
        g.DrawString($"データベース・バッファ・キャッシュ {srv.SgaBuffers / 1048576:N0}MB", f, Brushes.Black, _bcRect.X + 4, y + 3);
        g.DrawString($"読込み済み {cached} ブロック / ダーティ {dirty}", fs, Brushes.DimGray, _bcRect.X + 4, y + 20);
        int cols = 12, rows = Math.Max(3, (h - 44) / 14);
        int cell = Math.Max(6, Math.Min((colW - 12) / cols, (h - 44) / rows));
        var dirtySet = srv.DirtyBlocks.ToHashSet();
        var list = srv.CachedBlocks.OrderBy(k => k).ToList();
        for (int i = 0; i < cols * rows; i++)
        {
            var cr = new Rectangle(_bcRect.X + 6 + (i % cols) * cell, y + 38 + (i / cols) * cell, cell - 2, cell - 2);
            Color c = Color.FromArgb(236, 238, 242);
            if (i < list.Count) c = dirtySet.Contains(list[i]) ? Color.FromArgb(230, 90, 80) : Color.FromArgb(120, 170, 230);
            using var b = new SolidBrush(c);
            g.FillRectangle(b, cr);
        }
        _hits.Add((_bcRect, "バッファ・キャッシュ: データファイルのブロック(8KB)のコピーを置くメモリ。\n青=読み込み済み、赤=変更されてまだファイルに書かれていない『ダーティ・バッファ』。\nダーティ・バッファは DBWn がチェックポイントなどのタイミングでまとめて書き出します(コミット時ではない)。"));

        // REDO ログ・バッファ・その他のプール
        var right = new Rectangle(x + (colW + pad) * 2, y, w - (colW + pad) * 2, h);
        _rbRect = new Rectangle(right.X, right.Y, right.Width, Math.Max(44, h / 3));
        double rbh = Heat("SP->RB", _flows);
        using (var b = new SolidBrush(Mix(Color.White, Color.FromArgb(255, 245, 200), rbh))) g.FillRectangle(b, _rbRect);
        g.DrawRectangle(Pens.SteelBlue, _rbRect);
        g.DrawString("REDO ログ・バッファ 4.3MB", f, Brushes.Black, _rbRect.X + 4, _rbRect.Y + 3);
        double fill = Math.Min(1.0, srv.RedoBufferBytes / (4530176.0 / 3));
        var bar = new Rectangle(_rbRect.X + 6, _rbRect.Bottom - 16, _rbRect.Width - 12, 10);
        g.FillRectangle(Brushes.Gainsboro, bar);
        g.FillRectangle(new SolidBrush(Color.FromArgb(240, 150, 60)), new Rectangle(bar.X, bar.Y, (int)(bar.Width * fill), bar.Height));
        g.DrawString($"{srv.RedoBufferBytes:N0} バイト未書出し", fs, Brushes.DimGray, _rbRect.X + 4, _rbRect.Y + 19);
        _hits.Add((_rbRect, "REDO ログ・バッファ: 変更内容(REDO エントリ)を一時的にためるメモリ。\nCOMMIT 時・1/3 が埋まったとき・3 秒ごとなどに LGWR がオンライン REDO ログへ書き出します。\nコミット済みのデータが障害で失われないのは、この書き出しがコミットの完了条件だからです。"));
        int py = _rbRect.Bottom + 6;
        var pools = new[] { ("ラージ・プール 16MB", "RMAN の入出力バッファや共有サーバーのセッション情報など"), ("Java プール 128MB", "データベース内の Java 実行用"), ($"ベクトル・プール {srv.ParamBytes("vector_memory_size") / 1048576}MB", "HNSW ベクトル索引を置く領域(VECTOR_MEMORY_SIZE)。26ai では未設定でも SGA から自動で確保されます"), ("共有 I/O プール 80MB", "SecureFiles LOB の入出力など") };
        int ph = Math.Max(16, (right.Bottom - py) / pools.Length - 3);
        foreach (var (name, tip) in pools)
        {
            var r = new Rectangle(right.X, py, right.Width, ph);
            g.FillRectangle(Brushes.White, r);
            g.DrawRectangle(Pens.LightSteelBlue, r);
            g.DrawString(name, fs, Brushes.DimGray, r.X + 4, r.Y + Math.Max(0, (ph - 13) / 2));
            _hits.Add((r, tip));
            py += ph + 3;
        }
    }

    static readonly (string Name, string Desc)[] BgShown =
    {
        ("PMON", "プロセス監視: 異常終了したセッションの後始末(ロック解放・ロールバックの依頼)"),
        ("SMON", "システム監視: 起動時のインスタンス・リカバリ、一時領域の片付け"),
        ("DBW0", "データベース・ライター: ダーティ・バッファをデータファイルへ書き出す"),
        ("LGWR", "ログ・ライター: REDO ログ・バッファをオンライン REDO ログへ書き出す(コミットの要)"),
        ("CKPT", "チェックポイント: 制御ファイルとデータファイル・ヘッダーにチェックポイント SCN を記録"),
        ("ARC0", "アーカイバ: 使い終わったオンライン REDO ログをアーカイブ・ログとして保存(ARCHIVELOG モードのみ)"),
        ("MMON", "管理モニター: AWR のスナップショットなど統計の収集"),
        ("RECO", "分散トランザクションのリカバリ"),
        ("LREG", "リスナーへのサービス登録"),
    };

    Dictionary<string, Rectangle> DrawBackground(Graphics g, Rectangle area, bool up, Font f, Font fs)
    {
        var pos = new Dictionary<string, Rectangle>();
        g.DrawString("バックグラウンド・プロセス", fs, Brushes.DimGray, area.X, area.Y);
        int n = BgShown.Length;
        int w = Math.Min(92, (area.Width - 10) / n - 6);
        int h = Math.Max(30, Math.Min(46, area.Height - 22));
        for (int i = 0; i < n; i++)
        {
            var (name, desc) = BgShown[i];
            var r = new Rectangle(area.X + i * (w + 6), area.Y + 16, w, h);
            bool exists = up && (name != "ARC0" || _lab.Server.ArchiveLogMode);
            double heat = exists ? Heat(name, _active) : 0;
            var back = !exists ? Color.FromArgb(240, 240, 240) : Mix(Color.FromArgb(225, 236, 250), Color.FromArgb(255, 210, 90), heat);
            using (var b = new SolidBrush(back)) g.FillEllipse(b, r);
            using (var p = new Pen(exists ? Color.FromArgb(70, 110, 170) : Color.Silver, heat > 0 ? 2.5f : 1.2f)) g.DrawEllipse(p, r);
            g.DrawString(name, f, exists ? Brushes.Black : Brushes.Silver, r, Center());
            _hits.Add((r, $"{name}: {desc}{(exists ? "" : "\n(現在は動いていません)")}"));
            pos[name] = r;
        }
        return pos;
    }

    Dictionary<string, Rectangle> DrawFiles(Graphics g, Rectangle db, Font f, Font fs, Font fm)
    {
        var srv = _lab.Server;
        var areas = new Dictionary<string, Rectangle>();
        int x = db.X + 10, y = db.Y + 24, h = db.Height - 32;
        int w = db.Width - 20;
        int cfW = (int)(w * 0.15), dfW = (int)(w * 0.47), logW = (int)(w * 0.22), arcW = w - cfW - dfW - logW - 18;

        // 制御ファイル・SPFILE
        var cfArea = new Rectangle(x, y, cfW, h);
        areas["CF"] = cfArea;
        g.DrawString("制御ファイル(多重化)", fs, Brushes.DimGray, x, y);
        double ch = Heat("CKPT->CF", _flows);
        int cy = y + 16;
        foreach (var cf in srv.ControlFiles)
        {
            var r = new Rectangle(x, cy, cfW - 4, 26);
            var back = !cf.Exists ? Color.FromArgb(255, 220, 220) : Mix(Color.White, Color.FromArgb(255, 240, 180), ch);
            using (var b = new SolidBrush(back)) g.FillRectangle(b, r);
            g.DrawRectangle(cf.Exists ? Pens.Peru : Pens.Red, r);
            g.DrawString(Path.GetFileName(cf.Name) + (cf.Exists ? "" : " ✕消失"), fs, cf.Exists ? Brushes.Black : Brushes.Red, r.X + 4, r.Y + 6);
            _hits.Add((r, $"{cf.Name}\n制御ファイル: データファイルと REDO ログの場所、チェックポイント SCN、RMAN のバックアップ記録などを持つ。\n同じ内容を複数(ここでは 2 つ)に多重化して書き、1 つが壊れても残りからコピーして復旧できます。"));
            cy += 30;
        }
        var sp = new Rectangle(x, cy + 4, cfW - 4, 26);
        g.FillRectangle(Brushes.White, sp); g.DrawRectangle(Pens.Peru, sp);
        g.DrawString("spfileFREE.ora", fs, Brushes.Black, sp.X + 4, sp.Y + 6);
        _hits.Add((sp, $"{DbServer.OraHome}/dbs/spfileFREE.ora\nサーバー・パラメータ・ファイル: 初期化パラメータ(SGA_TARGET など)。STARTUP NOMOUNT で最初に読まれます。ALTER SYSTEM SET … SCOPE=SPFILE で書き換えます。"));

        // データファイル
        var dfArea = new Rectangle(cfArea.Right + 6, y, dfW, h);
        areas["DF"] = dfArea;
        g.DrawString("データファイル(コンテナ別)", fs, Brushes.DimGray, dfArea.X, y);
        double dh = Math.Max(Heat("BC->DF", _flows), Heat("CKPT->DF", _flows));
        int dy = y + 16;
        var groups = srv.Datafiles.Where(d => !d.Temp).GroupBy(d => d.ConId).OrderBy(gr => gr.Key == 2 ? 99 : gr.Key).ToList();
        int rowH = Math.Max(22, Math.Min(34, (h - 20) / Math.Max(1, groups.Count)));
        foreach (var gr in groups)
        {
            var con = srv.FindContainer(gr.Key);
            var label = con?.Name ?? gr.Key.ToString();
            g.DrawString(label, fs, Brushes.SaddleBrown, dfArea.X, dy + 4);
            int fx = dfArea.X + 70;
            var files = gr.OrderBy(d => d.FileNo).ToList();
            int fw = Math.Max(40, (dfArea.Right - fx - 4) / Math.Max(1, files.Count) - 4);
            foreach (var d in files)
            {
                var r = new Rectangle(fx, dy, fw, rowH - 4);
                Color back; string mark = "";
                if (!d.Exists) { back = Color.FromArgb(255, 205, 205); mark = "✕"; }
                else if (d.NeedsRecovery) { back = Color.FromArgb(255, 226, 170); mark = "要RECOVER"; }
                else if (d.Status == "OFFLINE") { back = Color.FromArgb(225, 225, 225); mark = "OFFLINE"; }
                else back = Mix(Color.White, Color.FromArgb(255, 240, 180), dh);
                using (var b = new SolidBrush(back)) g.FillRectangle(b, r);
                g.DrawRectangle(!d.Exists ? Pens.Red : Pens.Peru, r);
                var name = Path.GetFileNameWithoutExtension(d.Name).Replace("01", "");
                g.DrawString($"{d.FileNo}:{name}{(mark.Length > 0 ? " " + mark : "")}", fs, !d.Exists ? Brushes.Red : Brushes.Black, new RectangleF(r.X + 2, r.Y + 2, r.Width - 4, r.Height - 2));
                _hits.Add((r, $"ファイル {d.FileNo}: {d.Name}\n表領域 {d.Tablespace}({label})  {d.Bytes / 1048576.0:N0} MB\n状態 {(d.Exists ? d.Status : "消失")}{(d.NeedsRecovery ? "(リストア済み・REDO 未適用)" : "")}\nチェックポイント SCN {d.CheckpointScn:N0}"));
                fx += fw + 4;
            }
            dy += rowH;
        }

        // オンライン REDO ログ
        var logArea = new Rectangle(dfArea.Right + 6, y, logW, h);
        areas["LOG"] = logArea;
        g.DrawString("オンライン REDO ログ(循環)", fs, Brushes.DimGray, logArea.X, y);
        double lh = Heat("RB->LOG", _flows);
        int ly = y + 16;
        int gh = Math.Max(26, Math.Min(40, (h - 20) / Math.Max(1, srv.RedoGroups.Count) - 4));
        foreach (var grp in srv.RedoGroups)
        {
            var r = new Rectangle(logArea.X, ly, logArea.Width - 4, gh);
            var col = grp.Status switch { "CURRENT" => Color.FromArgb(215, 245, 215), "ACTIVE" => Color.FromArgb(255, 236, 200), _ => Color.White };
            if (grp.Status == "CURRENT") col = Mix(col, Color.FromArgb(255, 235, 150), lh);
            using (var b = new SolidBrush(col)) g.FillRectangle(b, r);
            g.DrawRectangle(grp.Status == "CURRENT" ? new Pen(Theme.Good, 2) : Pens.Peru, r);
            g.DrawString($"G{grp.Group} 順序#{grp.Sequence} {grp.Status}{(grp.Archived ? " (アーカイブ済)" : "")}", fs, Brushes.Black, r.X + 4, r.Y + 2);
            var bar = new Rectangle(r.X + 4, r.Bottom - 9, r.Width - 8, 5);
            g.FillRectangle(Brushes.Gainsboro, bar);
            double used = grp.Bytes == 0 ? 0 : Math.Min(1.0, grp.Used / (double)grp.Bytes);
            g.FillRectangle(new SolidBrush(Color.FromArgb(90, 160, 90)), new Rectangle(bar.X, bar.Y, (int)(bar.Width * used), bar.Height));
            _hits.Add((r, $"{grp.Member}\nグループ {grp.Group} / 順序番号 {grp.Sequence} / {grp.Bytes / 1048576} MB\n状態 {grp.Status}: {grp.Status switch { "CURRENT" => "LGWR が今書き込んでいるログ", "ACTIVE" => "書込みは終わったが、クラッシュ時にまだ必要(チェックポイント未完了)", "INACTIVE" => "再利用できる(チェックポイント完了)", _ => "未使用" }}\n使用 {grp.Used / 1048576.0:N1} MB"));
            ly += gh + 4;
        }

        // アーカイブ・ログ
        var arcArea = new Rectangle(logArea.Right + 6, y, arcW, h);
        areas["ARC"] = arcArea;
        g.DrawString(srv.ArchiveLogMode ? "アーカイブ・ログ" : "アーカイブ・ログ(NOARCHIVELOG)", fs, Brushes.DimGray, arcArea.X, y);
        var logs = srv.ArchivedLogs.Where(a => !a.Deleted).OrderBy(a => a.Sequence).TakeLast(Math.Max(1, (h - 40) / 16)).ToList();
        int ay = y + 16;
        if (!srv.ArchiveLogMode && logs.Count == 0)
            g.DrawString("REDO ログは上書きされ\n保存されません", fs, Brushes.Gray, arcArea.X, ay);
        foreach (var a in logs)
        {
            g.DrawString($"#{a.Sequence} {Path.GetFileName(a.Name)}", fs, Brushes.Black, new RectangleF(arcArea.X, ay, arcArea.Width, 15));
            ay += 16;
        }
        var bk = srv.Rman.Backups.Count;
        g.DrawString($"RMAN バックアップ: {bk} ピース", fs, new SolidBrush(Color.Indigo), arcArea.X, arcArea.Bottom - 18);
        _hits.Add((arcArea, "アーカイブ・ログ: ログ・スイッチのたびに ARCn がオンライン REDO ログをコピーしたもの。\nバックアップ以降の変更を再現する(完全リカバリ)のに必要です。"));
        return areas;
    }

    void DrawFlows(Graphics g, Dictionary<string, Rectangle> procs, Dictionary<string, Rectangle> files, Rectangle sga)
    {
        void Arrow(Point a, Point b, double heat, Color color, string label = null)
        {
            if (heat <= 0) return;
            using var pen = new Pen(Color.FromArgb((int)(255 * heat), color), 3f) { CustomEndCap = new AdjustableArrowCap(5, 6) };
            g.DrawLine(pen, a, b);
            if (label != null)
            {
                using var f = Theme.Ui(8f, FontStyle.Bold);
                using var br = new SolidBrush(Color.FromArgb((int)(255 * heat), color));
                g.DrawString(label, f, br, (a.X + b.X) / 2 + 4, (a.Y + b.Y) / 2 - 8);
            }
        }
        Point Top(Rectangle r) => new(r.X + r.Width / 2, r.Y);
        Point Bottom(Rectangle r) => new(r.X + r.Width / 2, r.Bottom);
        var orange = Color.FromArgb(230, 120, 20);
        var blue = Color.FromArgb(40, 110, 200);
        if (procs.TryGetValue("LGWR", out var lgwr) && files.TryGetValue("LOG", out var log))
        {
            Arrow(Bottom(_rbRect), Top(lgwr), Heat("RB->LOG", _flows), orange);
            Arrow(Bottom(lgwr), Top(log), Heat("RB->LOG", _flows), orange, "REDO 書出し");
        }
        if (procs.TryGetValue("DBW0", out var dbw) && files.TryGetValue("DF", out var df))
        {
            Arrow(Bottom(_bcRect), Top(dbw), Heat("BC->DF", _flows), blue);
            Arrow(Bottom(dbw), new Point(df.X + df.Width / 3, df.Y), Heat("BC->DF", _flows), blue, "ダーティ・ブロック書出し");
            Arrow(new Point(df.X + df.Width / 2, df.Y), new Point(_bcRect.X + _bcRect.Width / 2, _bcRect.Bottom), Heat("DF->BC", _flows), Color.SeaGreen, "ブロック読込み");
        }
        if (procs.TryGetValue("CKPT", out var ckpt) && files.TryGetValue("CF", out var cf))
            Arrow(Bottom(ckpt), new Point(cf.Right - 10, cf.Y + 10), Heat("CKPT->CF", _flows), Color.Purple, "チェックポイント SCN");
        if (procs.TryGetValue("ARC0", out var arc) && files.TryGetValue("ARC", out var arcA) && files.TryGetValue("LOG", out var log2))
        {
            Arrow(new Point(log2.Right - 10, log2.Y + 20), Top(arc), Heat("LOG->ARC", _flows), Color.DarkGreen);
            Arrow(Bottom(arc), Top(arcA), Heat("LOG->ARC", _flows), Color.DarkGreen, "アーカイブ");
        }
        if (procs.TryGetValue("SMON", out var smon) && files.TryGetValue("LOG", out var log3))
            Arrow(Top(log3), Bottom(smon), Heat("LOG->DF", _flows), Color.Crimson, "REDO 適用(リカバリ)");
        Arrow(new Point(_spRect.Right, _spRect.Y + 20), new Point(_bcRect.X, _bcRect.Y + 20), Heat("SP->BC", _flows), Color.OrangeRed);
        Arrow(new Point(_undoRect.Right, _undoRect.Y), new Point(_bcRect.X, _bcRect.Bottom - 20), Heat("UNDO->SP", _flows), Color.Teal, "UNDO で過去イメージ");
    }

    static StringFormat Center() => new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _tip.Dispose(); }
        base.Dispose(disposing);
    }
}

static class GraphicsExt
{
    static GraphicsPath Round(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        if (r.Width < d || r.Height < d) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRoundedRectangle(this Graphics g, Brush b, Rectangle r, int radius)
    {
        using var p = Round(r, radius);
        g.FillPath(b, p);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, Rectangle r, int radius)
    {
        using var p = Round(r, radius);
        g.DrawPath(pen, p);
    }
}
