using OracleSim.Engine;

namespace OracleSim.App;

/// <summary>セッション・トランザクション・ロックの一覧(V$SESSION / V$TRANSACTION / V$LOCK 相当)と待機グラフ。</summary>
sealed class SessionsPanel : UserControl
{
    readonly DataGridView _sessions = Grid();
    readonly DataGridView _txns = Grid();
    readonly DataGridView _locks = Grid();
    readonly Label _graph = new();
    readonly Button _cancelB = new() { Text = "セッション B の待機を取り消す(Ctrl+C 相当)", AutoSize = true };
    readonly Button _cancelA = new() { Text = "セッション A の待機を取り消す", AutoSize = true };
    LabContext _lab;

    static DataGridView Grid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells, BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, Font = Theme.Ui(9f)
        };
        g.ColumnHeadersDefaultCellStyle.Font = Theme.Ui(9f, FontStyle.Bold);
        g.EnableHeadersVisualStyles = false;
        g.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(236, 239, 244);
        return g;
    }

    static Control Section(string title, Control body, string note)
    {
        var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        var head = new Label { Text = title, Dock = DockStyle.Top, Height = 22, Font = Theme.Ui(10f, FontStyle.Bold), ForeColor = Theme.AccentDark };
        var n = new Label { Text = note, Dock = DockStyle.Top, Height = 32, Font = Theme.Ui(8.5f), ForeColor = Theme.Muted };
        p.Controls.Add(body);
        p.Controls.Add(n);
        p.Controls.Add(head);
        return p;
    }

    public SessionsPanel()
    {
        BackColor = Color.White;
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 4, ColumnCount = 1 };
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 25));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 37));
        var top = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        _graph.Dock = DockStyle.Fill;
        _graph.Font = Theme.Ui(10f, FontStyle.Bold);
        _graph.ForeColor = Theme.Good;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34 };
        buttons.Controls.Add(_cancelB);
        buttons.Controls.Add(_cancelA);
        top.Controls.Add(_graph);
        top.Controls.Add(buttons);
        _cancelB.Click += (_, _) => { if (_lab?.B.IsWaiting == true) _lab.Server.CancelWait(_lab.B.Session); };
        _cancelA.Click += (_, _) => { if (_lab?.A.IsWaiting == true) _lab.Server.CancelWait(_lab.A.Session); };
        table.Controls.Add(top, 0, 0);
        table.Controls.Add(Section("セッション(V$SESSION)", _sessions, "STATUS=ACTIVE で EVENT が enq: TX - row lock contention なら、行ロックの解放待ちです。BLOCKING_SESSION がロックを持つ相手の SID です。"), 0, 1);
        table.Controls.Add(Section("トランザクション(V$TRANSACTION)", _txns, "最初の DML で始まり COMMIT / ROLLBACK で消えます。USED_UREC は UNDO レコード数(取り消し用に記録した変更の数)です。"), 0, 2);
        table.Controls.Add(Section("ロック(V$LOCK)", _locks, "TX=行ロック(トランザクション単位・LMODE 6)、TM=表ロック(DML 中は LMODE 3=行排他。DDL を防ぐ)。REQUEST>0 は要求中(待機中)、BLOCK=1 は誰かを待たせている"), 0, 3);
        Controls.Add(table);
    }

    public void Attach(LabContext lab) { _lab = lab; RefreshView(); }

    public void RefreshView()
    {
        if (_lab == null || !Visible) return;
        var srv = _lab.Server;
        var users = srv.Sessions.Where(s => s.Connected && !s.IsBackground).OrderBy(s => s.Label).ToList();

        _sessions.DataSource = users.Select(s => new
        {
            画面 = s.Label ?? "",
            SID = s.Sid,
            SERIAL = s.Serial,
            USERNAME = s.UserName,
            CON_NAME = s.ConName,
            STATUS = s.Wait != null ? "ACTIVE" : "INACTIVE",
            EVENT = s.Wait?.Event ?? "SQL*Net message from client",
            BLOCKING_SESSION = s.Wait?.Holder?.Session?.Sid.ToString() ?? "",
            待機秒 = s.Wait != null ? ((int)(srv.Now() - s.Wait.Since).TotalSeconds).ToString() : "",
            トランザクション = s.Txn != null ? s.Txn.Xid : ""
        }).ToList();

        _txns.DataSource = users.Where(s => s.Txn != null).Select(s => new
        {
            画面 = s.Label ?? "",
            SID = s.Sid,
            XID = s.Txn.Xid,
            UNDOセグメント = $"_SYSSMU{s.Txn.Usn}$",
            START_SCN = s.Txn.StartScn,
            START_TIME = s.Txn.StartTime.ToString("HH:mm:ss"),
            USED_UREC = s.Txn.UsedUrec,
            USED_UBLK = s.Txn.UsedUblk,
            REDO_BYTES = s.Txn.RedoBytes,
            ロック中の行 = s.Txn.TouchedRows.Count(r => r.PendingTxn == s.Txn)
        }).ToList();

        var locks = new List<object>();
        foreach (var s in users)
        {
            var t = s.Txn;
            bool blocking = t != null && srv.Sessions.Any(o => o.Wait?.Holder == t);
            if (t != null)
            {
                foreach (var (tbl, mode) in t.TableLocks)
                    locks.Add(new { 画面 = s.Label ?? "", SID = s.Sid, TYPE = "TM", 対象 = $"{tbl.Owner}.{tbl.Name}", ID1 = tbl.ObjectId, ID2 = 0, LMODE = mode, REQUEST = 0, BLOCK = 0 });
                if (t.Undo.Count > 0)
                    locks.Add(new { 画面 = s.Label ?? "", SID = s.Sid, TYPE = "TX", 対象 = $"トランザクション {t.Xid}", ID1 = t.Usn * 65536 + t.Slot, ID2 = t.Sqn, LMODE = 6, REQUEST = 0, BLOCK = blocking ? 1 : 0 });
            }
            if (s.Wait?.Holder != null)
            {
                var h = s.Wait.Holder;
                locks.Add(new { 画面 = s.Label ?? "", SID = s.Sid, TYPE = s.Wait.Event.Contains("TM") ? "TM" : "TX", 対象 = $"{h.Session?.Label ?? h.Session?.Sid.ToString()} のトランザクション {h.Xid} を待機", ID1 = h.Usn * 65536 + h.Slot, ID2 = h.Sqn, LMODE = 0, REQUEST = 6, BLOCK = 0 });
            }
        }
        _locks.DataSource = locks;

        var waiting = users.Where(s => s.Wait != null).ToList();
        if (waiting.Count == 0)
        {
            _graph.ForeColor = Theme.Good;
            _graph.Text = users.Any(s => s.Txn != null)
                ? "待機しているセッションはありません。未コミットのトランザクションがあります(ほかのセッションが同じ行を更新すると待たされます)。"
                : "待機しているセッションはありません。";
        }
        else
        {
            _graph.ForeColor = Theme.Bad;
            _graph.Text = string.Join("\n", waiting.Select(w =>
                $"セッション {w.Label ?? w.Sid.ToString()}(SID {w.Sid})は、セッション {w.Wait.Holder?.Session?.Label ?? "?"}(SID {w.Wait.Holder?.Session?.Sid})の COMMIT / ROLLBACK を待っています ― 待機イベント: {w.Wait.Event}"));
        }
        _cancelB.Enabled = _lab.B.IsWaiting;
        _cancelA.Enabled = _lab.A.IsWaiting;
    }
}
