using System.Globalization;
using OracleSim.Engine;

namespace OracleSim.App;

/// <summary>メイン画面。左に学習コース、右にコンソールと各種ビュー。</summary>
sealed class MainForm : Form
{
    readonly LabContext _lab = new();
    readonly ProgressStore _store;

    readonly LessonPanel _lesson = new() { Dock = DockStyle.Fill };
    readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Font = Theme.Ui(10f) };
    readonly ConsoleControl _conA = new() { Dock = DockStyle.Fill, Title = "セッション A(SQL*Plus)" };
    readonly ConsoleControl _conB = new() { Dock = DockStyle.Fill, Title = "セッション B(SQL*Plus)" };
    readonly ConsoleControl _conRman = new() { Dock = DockStyle.Fill, Title = "RMAN(Recovery Manager)" };
    readonly ArchitecturePanel _arch = new() { Dock = DockStyle.Fill };
    readonly ListView _events = new() { Dock = DockStyle.Fill, View = System.Windows.Forms.View.Details, FullRowSelect = true, Font = Theme.Ui(9f), HeaderStyle = ColumnHeaderStyle.Nonclickable };
    readonly SessionsPanel _sessions = new() { Dock = DockStyle.Fill };
    readonly BrowserPanel _browser = new() { Dock = DockStyle.Fill };
    readonly TextBox _alert = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Theme.Mono(9.5f), BackColor = Color.White };
    readonly DataGridView _grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells, BackgroundColor = Color.White, Font = Theme.Ui(9.5f) };
    readonly Label _gridInfo = new() { Dock = DockStyle.Top, Height = 26, Font = Theme.Ui(9.5f), ForeColor = Theme.Muted, Padding = new Padding(6, 5, 0, 0) };
    readonly RichTextBox _reference = new() { Dock = DockStyle.Fill, ReadOnly = true, Font = Theme.Mono(10f), BorderStyle = BorderStyle.None, BackColor = Color.White, WordWrap = false };
    readonly StatusStrip _status = new() { Font = Theme.Ui(9.5f) };
    readonly ToolStripStatusLabel _stState = new() { Font = Theme.Ui(9.5f, FontStyle.Bold) };
    readonly ToolStripStatusLabel _stScn = new();
    readonly ToolStripStatusLabel _stMode = new();
    readonly ToolStripStatusLabel _stA = new();
    readonly ToolStripStatusLabel _stB = new();
    readonly ToolStripMenuItem _faultDatafile = new("データファイルの消失");
    readonly ToolStripMenuItem _faultControl = new("制御ファイルの消失");
    readonly System.Windows.Forms.Timer _refresh = new() { Interval = 400 };
    bool _dirty = true;

    public MainForm(string progressPath = null)
    {
        _store = new ProgressStore(progressPath);
        Text = "Oracle AI Database 26ai 学習シミュレーター";
        Width = 1600; Height = 980;
        StartPosition = FormStartPosition.CenterScreen;
        Font = Theme.Ui(9.5f);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? Theme.AppIcon();
        BuildMenu();
        BuildLayout();
        WireLab();
        _lesson.RunChunk = RunChunk;
        _lesson.ShowPanel = ShowPanel;
        _lesson.Attach(_lab, _store);
        _refresh.Tick += (_, _) => { if (_dirty) { _dirty = false; RefreshViews(); } };
        _refresh.Start();
        Shown += (_, _) => _conA.FocusInput();
    }

    // ===================== 画面の組立て =====================
    void BuildMenu()
    {
        var menu = new MenuStrip { Font = Theme.Ui(9.5f) };
        var file = new ToolStripMenuItem("ファイル(&F)");
        file.DropDownItems.Add("学習の進み具合をリセット", null, (_, _) =>
        {
            if (MessageBox.Show(this, "合格した手順の記録をすべて消します。よろしいですか?", "確認", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                _lesson.ProgressReset();
        });
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("終了(&X)", null, (_, _) => Close());

        var env = new ToolStripMenuItem("環境(&E)");
        env.DropDownItems.Add("データベースを初期状態に戻す", null, (_, _) =>
        {
            if (MessageBox.Show(this, "作った表やユーザー、バックアップなどをすべて消して、インストール直後の状態に戻します。\n(学習の進み具合は残ります)", "初期状態に戻す", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _lab.Reset();
            WireLab();
            _lesson.Rebind(_lab);
            _conA.ClearOutput(); _conB.ClearOutput(); _conRman.ClearOutput();
            WriteBanners();
            _events.Items.Clear();
            _dirty = true;
        });
        env.DropDownItems.Add("SQL*Plus を見やすい表示にする(LINESIZE 200 / PAGESIZE 100)", null, (_, _) =>
        {
            _conA.Submit("set linesize 200 pagesize 100");
            _conB.Submit("set linesize 200 pagesize 100");
        });
        env.DropDownItems.Add("SQL*Plus の既定の表示に戻す(LINESIZE 80 / PAGESIZE 14)", null, (_, _) =>
        {
            _conA.Submit("set linesize 80 pagesize 14");
            _conB.Submit("set linesize 80 pagesize 14");
        });

        var fault = new ToolStripMenuItem("障害を発生させる(&D)");
        fault.DropDownItems.Add(_faultDatafile);
        fault.DropDownItems.Add(_faultControl);
        fault.DropDownItems.Add("インスタンス障害(停電・強制終了)", null, (_, _) => RunChunk("!CRASH"));
        fault.DropDownOpening += (_, _) => BuildFaultMenus();

        var view = new ToolStripMenuItem("表示(&V)");
        foreach (var (name, key) in new[] { ("SQL*Plus", "SQL"), ("RMAN", "RMAN"), ("アーキテクチャ", "ARCH"), ("セッションとロック", "SESSIONS"), ("データベース・ブラウザ", "BROWSER"), ("アラートログ", "ALERT"), ("結果グリッド", "GRID"), ("リファレンス", "REF") })
            view.DropDownItems.Add(name, null, (_, _) => ShowPanel(key));

        var help = new ToolStripMenuItem("ヘルプ(&H)");
        help.DropDownItems.Add("使い方とリファレンス", null, (_, _) => ShowPanel("REF"));
        help.DropDownItems.Add("このアプリについて", null, (_, _) => MessageBox.Show(this,
            $"Oracle AI Database 26ai 学習シミュレーター\n\n再現しているもの: {DbServer.Banner}\n\nOracle 本体を使わずに、SQL・トランザクション・ロック・起動停止・REDO/UNDO・RMAN・障害復旧を学べます。\n出力の書式とエラー・メッセージは実機(23.26.3)で採取したものに合わせています。",
            "このアプリについて", MessageBoxButtons.OK, MessageBoxIcon.Information));

        menu.Items.AddRange(new ToolStripItem[] { file, env, fault, view, help });
        MainMenuStrip = menu;
        Controls.Add(menu);
    }

    void BuildFaultMenus()
    {
        _faultDatafile.DropDownItems.Clear();
        foreach (var d in _lab.Server.Datafiles.Where(d => !d.Temp).OrderBy(d => d.FileNo))
        {
            var con = _lab.Server.FindContainer(d.ConId)?.Name;
            var item = new ToolStripMenuItem($"ファイル {d.FileNo}: {con} {d.Tablespace}  ({Path.GetFileName(d.Name)}){(d.Exists ? "" : "  ※消失中")}") { Enabled = d.Exists };
            int no = d.FileNo;
            item.Click += (_, _) => RunChunk($"!DATAFILE {no}");
            _faultDatafile.DropDownItems.Add(item);
        }
        _faultControl.DropDownItems.Clear();
        for (int i = 0; i < _lab.Server.ControlFiles.Count; i++)
        {
            var cf = _lab.Server.ControlFiles[i];
            int no = i + 1;
            var item = new ToolStripMenuItem($"{cf.Name}{(cf.Exists ? "" : "  ※消失中")}") { Enabled = cf.Exists };
            item.Click += (_, _) => RunChunk($"!CONTROLFILE {no}");
            _faultControl.DropDownItems.Add(item);
        }
    }

    void BuildLayout()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(_lesson);
        split.Panel2.Controls.Add(_tabs);

        // SQL*Plus(A と B を左右に)
        var sqlSplit = new SplitContainer { Dock = DockStyle.Fill };
        sqlSplit.Panel1.Controls.Add(_conA);
        sqlSplit.Panel2.Controls.Add(_conB);
        AddTab("SQL*Plus", sqlSplit, "SQL");
        _conRman.SetRmanMode();
        AddTab("RMAN", _conRman, "RMAN");

        var archSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        archSplit.Panel1.Controls.Add(_arch);
        var evHead = new Label { Text = "いま起きたこと(新しい順)― 操作するたびに、どのプロセスが何をしたかを表示します", Dock = DockStyle.Top, Height = 22, Font = Theme.Ui(9.5f, FontStyle.Bold), ForeColor = Theme.AccentDark, Padding = new Padding(4, 3, 0, 0) };
        archSplit.Panel2.Controls.Add(_events);
        archSplit.Panel2.Controls.Add(evHead);
        _events.Columns.Add("時刻", 90);
        _events.Columns.Add("プロセス", 80);
        _events.Columns.Add("内容", 1100);
        AddTab("アーキテクチャ", archSplit, "ARCH");
        AddTab("セッションとロック", _sessions, "SESSIONS");
        AddTab("データベース・ブラウザ", _browser, "BROWSER");
        AddTab("アラートログ", _alert, "ALERT");
        var gridPanel = new Panel { Dock = DockStyle.Fill };
        gridPanel.Controls.Add(_grid);
        gridPanel.Controls.Add(_gridInfo);
        AddTab("結果グリッド", gridPanel, "GRID");
        _reference.Text = ReferenceText.Body.Replace("\r", "");
        AddTab("リファレンス", _reference, "REF");

        _status.Items.AddRange(new ToolStripItem[] { _stState, new ToolStripSeparator(), _stScn, new ToolStripSeparator(), _stMode, new ToolStripSeparator(), _stA, new ToolStripSeparator(), _stB });
        Controls.Add(split);
        Controls.Add(_status);
        split.BringToFront();
        Load += (_, _) =>
        {
            try { split.SplitterDistance = 470; } catch { }
            try { sqlSplit.SplitterDistance = sqlSplit.Width * 55 / 100; } catch { }
            try { archSplit.SplitterDistance = archSplit.Height * 70 / 100; } catch { }
        };
        _tabs.SelectedIndexChanged += (_, _) => { _dirty = true; if (_tabs.SelectedTab?.Tag as string == "BROWSER") _browser.Reload(); };

        _conA.Executor = text => _lab.A.Submit(text);
        _conB.Executor = text => _lab.B.Submit(text);
        _conRman.Executor = text => _lab.Rman.Execute(text);
        foreach (var c in new[] { _conA, _conB, _conRman }) c.Executed += AfterCommand;
        WriteBanners();
    }

    void AddTab(string title, Control body, string key)
    {
        var page = new TabPage(title) { Tag = key };
        page.Controls.Add(body);
        _tabs.TabPages.Add(page);
    }

    void WriteBanners()
    {
        var now = _lab.Server.Now().ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture);
        var head = $"SQL*Plus: Release {DbServer.Version} - Production on {now}\nVersion {DbServer.Version}\n\nCopyright (c) 1982, 2026, Oracle.  All rights reserved.\n\n";
        _conA.AppendOutput(head + $"Connected to:\n{DbServer.Banner}\nVersion {DbServer.Version}\n\n");
        _conA.AppendNote("(sqlplus / as sysdba で起動した状態です。SYS として CDB$ROOT に接続しています)\n");
        _conB.AppendOutput(head);
        _conB.AppendNote("(sqlplus /nolog で起動した状態です。CONNECT で接続してください。例: conn scott/tiger@localhost/freepdb1)\n");
        _conRman.AppendOutput(_lab.Rman.Banner());
        _conRman.AppendNote("(rman target / で起動した状態です。コマンドの最後に ; を付けて Enter)\n");
    }

    // ===================== 実行とイベント =====================
    void WireLab()
    {
        _lab.Server.Activity += OnActivity;
        _lab.Server.Changed += () => _dirty = true;
        _lab.A.AsyncOutput += o => { _conA.AppendOutput(o); AfterCommand(); };
        _lab.B.AsyncOutput += o => { _conB.AppendOutput(o); AfterCommand(); };
        _arch.Attach(_lab);
        _sessions.Attach(_lab);
        _browser.Attach(_lab);
    }

    void OnActivity(ArchEvent e)
    {
        _arch.OnEvent(e);
        if (e.Kind is "REDO_GEN") return; // 細かすぎるものは一覧に出さない
        var item = new ListViewItem(e.Time.ToString("HH:mm:ss.fff"));
        item.SubItems.Add(e.Process ?? "");
        item.SubItems.Add(e.Message ?? "");
        item.ForeColor = e.Kind switch
        {
            "ERROR" or "FAULT" or "DEADLOCK" => Theme.Bad,
            "LOCK_WAIT" => Theme.Warn,
            "LGWR" or "COMMIT" => Color.FromArgb(180, 90, 0),
            "DBWR" or "CKPT" => Color.FromArgb(30, 90, 170),
            "SMON" or "RMAN" or "ARCH" => Color.DarkGreen,
            _ => Color.Black
        };
        _events.BeginUpdate();
        _events.Items.Insert(0, item);
        while (_events.Items.Count > 400) _events.Items.RemoveAt(_events.Items.Count - 1);
        _events.EndUpdate();
        _dirty = true;
    }

    void AfterCommand()
    {
        _dirty = true;
        RefreshViews();
        _lesson.AutoCheck();
    }

    /// <summary>模範解答の 1 コマンドを該当するコンソールで実行する。</summary>
    void RunChunk(string chunk)
    {
        var (target, cmd) = LabContext.ParseTarget(chunk);
        switch (target)
        {
            case "B": ShowPanel("SQL"); _conB.Submit(cmd); break;
            case "RMAN": ShowPanel("RMAN"); _conRman.Submit(cmd); break;
            case "!":
            {
                var o = _lab.RunLine("!" + cmd).Output;
                if (cmd.StartsWith("ENSURE", StringComparison.OrdinalIgnoreCase)) { AfterCommand(); break; }
                _conA.AppendNote(o);
                if (cmd.Equals("CRASH", StringComparison.OrdinalIgnoreCase))
                {
                    _conA.AppendNote("(インスタンスが停止しました。接続し直してください: CONN / AS SYSDBA → STARTUP)");
                    _conB.AppendNote("(インスタンスが異常終了しました。次の操作で ORA-03113 になります)");
                }
                ShowPanel("ARCH");
                AfterCommand();
                break;
            }
            default:
                if (_tabs.SelectedTab?.Tag as string is not ("SQL" or "ARCH" or "SESSIONS")) ShowPanel("SQL");
                _conA.Submit(cmd);
                break;
        }
    }

    void ShowPanel(string key)
    {
        foreach (TabPage p in _tabs.TabPages)
            if (p.Tag as string == key) { _tabs.SelectedTab = p; break; }
        if (key == "SQL") _conA.FocusInput();
        if (key == "RMAN") _conRman.FocusInput();
    }

    void RefreshViews()
    {
        var srv = _lab.Server;
        _stState.Text = srv.State switch
        {
            InstanceState.Open => "● インスタンス OPEN",
            InstanceState.Mount => "● MOUNTED",
            InstanceState.NoMount => "● STARTED(NOMOUNT)",
            _ => "● 停止中"
        };
        _stState.ForeColor = srv.State == InstanceState.Open ? Theme.Good : srv.State == InstanceState.Shutdown ? Theme.Bad : Theme.Warn;
        _stScn.Text = $"SCN {srv.Scn:N0}";
        _stMode.Text = srv.ArchiveLogMode ? "ARCHIVELOG" : "NOARCHIVELOG";
        _stA.Text = "A: " + Describe(_lab.A);
        _stB.Text = "B: " + Describe(_lab.B);
        UpdatePrompt(_conA, _lab.A);
        UpdatePrompt(_conB, _lab.B);
        _arch.Invalidate();
        var key = _tabs.SelectedTab?.Tag as string;
        if (key == "SESSIONS") _sessions.RefreshView();
        if (key == "ALERT") RefreshAlert();
        if (key == "GRID") RefreshGrid();
    }

    static string Describe(SqlPlusSession s)
    {
        if (!s.Session.Connected) return "未接続";
        var w = s.IsWaiting ? "  [待機中]" : "";
        var t = s.Session.Txn != null ? "  [トランザクション中]" : "";
        return $"{s.Session.UserName}@{s.Session.ConName}{t}{w}";
    }

    static void UpdatePrompt(ConsoleControl c, SqlPlusSession s)
    {
        if (s.IsWaiting) c.SetPromptState("待機中", Theme.Warn);
        else c.SetPromptState("SQL>", Theme.TermPrompt);
    }

    void RefreshAlert()
    {
        var lines = _lab.Server.AlertLog.TakeLast(600).Select(a => $"{a.Time:yyyy-MM-ddTHH:mm:ss.ffffff}+09:00\r\n{a.Text.Replace("\n", "\r\n")}");
        var text = string.Join("\r\n", lines);
        if (_alert.Text.Length != text.Length)
        {
            _alert.Text = text;
            _alert.SelectionStart = _alert.TextLength;
            _alert.ScrollToCaret();
        }
    }

    ResultSet _shownRs;
    void RefreshGrid()
    {
        var rs = _lab.A.LastResult;
        if (rs == _shownRs) return;
        _shownRs = rs;
        if (rs == null) { _gridInfo.Text = "セッション A で問い合わせを実行すると、結果がここに表形式で表示されます。"; _grid.DataSource = null; return; }
        var dt = new System.Data.DataTable();
        for (int i = 0; i < rs.Names.Count; i++)
        {
            var name = rs.Names[i];
            while (dt.Columns.Contains(name)) name += "_";
            dt.Columns.Add(name);
        }
        foreach (var r in rs.Rows.Take(5000)) dt.Rows.Add(r.Select(v => (object)(v == null ? "(null)" : Val.ToStr(v, _lab.A.Session))).ToArray());
        _grid.DataSource = dt;
        _gridInfo.Text = $"セッション A の直前の問い合わせ結果: {rs.Rows.Count} 行 × {rs.Names.Count} 列(列の型: {string.Join(", ", rs.Types.Take(8).Select(t => t.Display()))}{(rs.Types.Count > 8 ? " …" : "")})";
    }

    // ===================== 画面確認ツアー用(--tour) =====================
    public void TourA(string cmd) => _conA.Submit(cmd);
    public void TourB(string cmd) => _conB.Submit(cmd);
    public void TourRman(string cmd) => _conRman.Submit(cmd);
    public void TourFault(string spec) => RunChunk("!" + spec);
    public void TourShow(string key) => ShowPanel(key);
    public void TourSelectLesson(string id) => _lesson.TourSelect(id);
    public void TourRunLessonAnswers(int from, int count) => _lesson.TourRunAnswers(from, count);
    public void TourRunLessonPrepare() => _lesson.TourPrepare();
    public void TourShowSqlServerNote() => _lesson.TourShowNote();
    public void TourBrowse(string con, string owner, string name) { ShowPanel("BROWSER"); _browser.SelectObject(con, owner, name); }
}
