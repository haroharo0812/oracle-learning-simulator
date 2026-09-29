using OracleSim.Engine;

namespace OracleSim.App;

/// <summary>データベース・ブラウザ: コンテナ → ユーザー → オブジェクトの木と、表の列・データ・DDL。</summary>
sealed class BrowserPanel : UserControl
{
    readonly TreeView _tree = new() { Dock = DockStyle.Fill, Font = Theme.Ui(9.5f), HideSelection = false };
    readonly CheckBox _showSys = new() { Text = "Oracle 管理ユーザーも表示", Dock = DockStyle.Bottom, Height = 26 };
    readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    readonly DataGridView _cols = Grid();
    readonly DataGridView _data = Grid();
    readonly TextBox _ddl = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Theme.Mono(10f), BackColor = Color.White };
    readonly Label _info = new() { Dock = DockStyle.Top, Height = 40, Font = Theme.Ui(9.5f), ForeColor = Theme.Muted, Padding = new Padding(4) };
    LabContext _lab;

    static DataGridView Grid()
    {
        var g = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.AllCells, BackgroundColor = Color.White, BorderStyle = BorderStyle.None, Font = Theme.Ui(9f)
        };
        g.EnableHeadersVisualStyles = false;
        g.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(236, 239, 244);
        g.ColumnHeadersDefaultCellStyle.Font = Theme.Ui(9f, FontStyle.Bold);
        return g;
    }

    public BrowserPanel()
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1 };
        split.Panel1.Controls.Add(_tree);
        split.Panel1.Controls.Add(_showSys);
        var refresh = new Button { Text = "最新の状態に更新", Dock = DockStyle.Top, Height = 28 };
        split.Panel1.Controls.Add(refresh);
        _tabs.TabPages.Add(new TabPage("列") { Controls = { _cols } });
        _tabs.TabPages.Add(new TabPage("データ(確定済み、先頭 200 行)") { Controls = { _data } });
        _tabs.TabPages.Add(new TabPage("DDL(DBMS_METADATA.GET_DDL)") { Controls = { _ddl } });
        split.Panel2.Controls.Add(_tabs);
        split.Panel2.Controls.Add(_info);
        Controls.Add(split);
        split.HandleCreated += (_, _) => { try { split.SplitterDistance = 300; } catch { } };
        refresh.Click += (_, _) => Reload();
        _showSys.CheckedChanged += (_, _) => Reload();
        _tree.AfterSelect += (_, e) => ShowNode(e.Node);
    }

    public void Attach(LabContext lab) { _lab = lab; Reload(); }

    public void Reload()
    {
        if (_lab == null) return;
        var srv = _lab.Server;
        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        foreach (var c in srv.Containers)
        {
            var cn = _tree.Nodes.Add($"{c.Name}  [{c.OpenMode}]");
            cn.Tag = c;
            if (srv.State != InstanceState.Open || !c.IsOpen) { cn.Nodes.Add("(オープンしていないため参照できません)"); continue; }
            foreach (var u in c.Users.Values.Where(u => _showSys.Checked || !u.OracleMaintained || u.Objects.Count > 0 && u.Name == "SYS" && false).OrderBy(u => u.OracleMaintained).ThenBy(u => u.Name))
            {
                var un = cn.Nodes.Add($"{u.Name}{(u.AccountStatus != "OPEN" ? $"({u.AccountStatus})" : "")}");
                un.Tag = (c, u);
                foreach (var grp in u.Objects.Values.GroupBy(o => o.ObjectType).OrderBy(gr => gr.Key))
                {
                    var gn = un.Nodes.Add($"{grp.Key} ({grp.Count()})");
                    foreach (var o in grp.OrderBy(o => o.Name)) gn.Nodes.Add(o.Name).Tag = (c, o);
                }
                if (u.Indexes.Count > 0)
                {
                    var ino = un.Nodes.Add($"INDEX ({u.Indexes.Count})");
                    foreach (var i in u.Indexes.Values.OrderBy(i => i.Name)) ino.Nodes.Add($"{i.Name}  ON {i.TableName}({string.Join(",", i.Columns)})").Tag = (c, (DbObject)i);
                }
            }
            if (c.RecycleBin.Count > 0)
            {
                var rb = cn.Nodes.Add($"ごみ箱 ({c.RecycleBin.Count})");
                foreach (var e in c.RecycleBin) rb.Nodes.Add($"{e.Owner}.{e.OriginalName} → {e.ObjectName}");
            }
            cn.Expand();
        }
        _tree.EndUpdate();
    }

    /// <summary>指定のオブジェクトを木から選ぶ(画面確認ツアー用)。</summary>
    public void SelectObject(string con, string owner, string name)
    {
        Reload();
        foreach (TreeNode cn in _tree.Nodes)
        {
            if (cn.Tag is not Container c || c.Name != con) continue;
            foreach (TreeNode un in cn.Nodes)
            {
                if (un.Tag is not ValueTuple<Container, User> cu || cu.Item2.Name != owner) continue;
                foreach (TreeNode gn in un.Nodes)
                    foreach (TreeNode on in gn.Nodes)
                        if (on.Tag is ValueTuple<Container, DbObject> co && co.Item2.Name == name)
                        {
                            un.Expand(); gn.Expand();
                            _tree.SelectedNode = on;
                            _tabs.SelectedIndex = 1;
                            return;
                        }
            }
        }
    }

    void ShowNode(TreeNode node)
    {
        _cols.DataSource = null; _data.DataSource = null; _ddl.Text = "";
        if (node?.Tag is Container con)
        {
            _info.Text = $"{con.Name}(CON_ID {con.ConId}) OPEN_MODE={con.OpenMode}  ユーザー {con.Users.Count} 人 / 表領域 {string.Join(", ", con.Tablespaces.Keys)}";
            return;
        }
        if (node?.Tag is ValueTuple<Container, User> cu)
        {
            var u = cu.Item2;
            _info.Text = $"ユーザー {u.Name}  状態 {u.AccountStatus} / 既定表領域 {u.DefaultTablespace} / 割当て {string.Join(", ", u.Quotas.Select(q => $"{q.Key}={(q.Value < 0 ? "UNLIMITED" : q.Value / 1048576 + "MB")}"))}";
            return;
        }
        if (node?.Tag is not ValueTuple<Container, DbObject> co) return;
        var (c, obj) = co;
        _info.Text = $"{obj.ObjectType} {obj.Owner}.{obj.Name}  (OBJECT_ID {obj.ObjectId}, 作成 {obj.Created:yyyy-MM-dd HH:mm:ss})";
        if (obj is Table t)
        {
            _cols.DataSource = t.Columns.Select(x => new { 列名 = x.Name, 型 = x.Type.Display(), NULL許可 = x.Nullable ? "Y" : "N", 既定値 = x.DefaultText ?? "", ドメイン = x.Domain ?? "", 非表示 = x.Invisible ? "YES" : "", 説明 = x.Comment ?? "" }).ToList();
            var dt = new System.Data.DataTable();
            foreach (var col in t.Columns) dt.Columns.Add(col.Name);
            foreach (var r in t.Rows.Take(2000))
            {
                var v = r.Latest?.Values;
                if (v == null) continue;
                dt.Rows.Add(v.Select(x => (object)(Val.ToStr(x) ?? "(null)")).ToArray());
                if (dt.Rows.Count >= 200) break;
            }
            _data.DataSource = dt;
            _info.Text += $"  表領域 {t.Tablespace} / 確定済み {t.Rows.Count(r => r.Latest?.Values != null)} 行 / 未コミット変更あり {t.Rows.Count(r => r.PendingTxn != null)} 行";
        }
        try
        {
            var s = _lab.Server.NewSession("ブラウザ");
            s.UserName = "SYS"; s.CurrentSchema = "SYS"; s.IsSysdba = true; s.Connected = true; s.Container = c;
            var ex = new Executor(s);
            var r = ex.Execute(Parser.ParseOne($"select dbms_metadata.get_ddl('{obj.ObjectType}', '{obj.Name}', '{obj.Owner}') from dual"));
            _ddl.Text = (Val.ToStr(r.Rows.Rows[0][0]) ?? "").Replace("\n", "\r\n").TrimStart();
            s.Connected = false;
            _lab.Server.Sessions.Remove(s);
        }
        catch (OracleException e) { _ddl.Text = e.Message; }
    }
}
