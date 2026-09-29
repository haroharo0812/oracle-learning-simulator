using System.ComponentModel;
using System.Text.RegularExpressions;

namespace OracleSim.App;

/// <summary>
/// SQL*Plus / RMAN 風の端末。上が出力、下が入力。Enter で実行(文が完結していなければ改行)、
/// Ctrl+Enter で強制実行、↑↓で履歴。
/// </summary>
sealed class ConsoleControl : UserControl
{
    readonly RichTextBox _out = new();
    readonly TextBox _in = new();
    readonly Label _prompt = new();
    readonly Label _title = new();
    readonly Panel _inputPanel = new();
    readonly List<string> _history = new();
    int _histPos = -1;
    bool _rman;

    /// <summary>入力が確定したときに呼ばれる。戻り値の文字列を出力欄に表示する。</summary>
    public Func<string, string> Executor;
    /// <summary>コマンドを実行した後(採点のきっかけ)。</summary>
    public event Action Executed;

    public ConsoleControl()
    {
        BackColor = Theme.TermBack;
        _title.Dock = DockStyle.Top;
        _title.Height = 26;
        _title.Font = Theme.Ui(9.5f, FontStyle.Bold);
        _title.ForeColor = Color.White;
        _title.BackColor = Color.FromArgb(52, 56, 64);
        _title.TextAlign = ContentAlignment.MiddleLeft;
        _title.Padding = new Padding(8, 0, 0, 0);

        _out.Dock = DockStyle.Fill;
        _out.ReadOnly = true;
        _out.BackColor = Theme.TermBack;
        _out.ForeColor = Theme.TermText;
        _out.BorderStyle = BorderStyle.None;
        _out.Font = Theme.Mono(10.5f);
        _out.WordWrap = false;
        _out.DetectUrls = false;
        _out.ScrollBars = RichTextBoxScrollBars.Both;
        _out.HideSelection = false;

        _inputPanel.Dock = DockStyle.Bottom;
        _inputPanel.Height = 72;
        _inputPanel.BackColor = Color.FromArgb(34, 37, 43);
        _inputPanel.Padding = new Padding(4);

        _prompt.Dock = DockStyle.Left;
        _prompt.Width = 64;
        _prompt.Font = Theme.Mono(10.5f, FontStyle.Bold);
        _prompt.ForeColor = Theme.TermPrompt;
        _prompt.Text = "SQL>";
        _prompt.TextAlign = ContentAlignment.TopRight;
        _prompt.Padding = new Padding(0, 3, 4, 0);

        _in.Dock = DockStyle.Fill;
        _in.Multiline = true;
        _in.AcceptsReturn = true;
        _in.AcceptsTab = false;
        _in.ScrollBars = ScrollBars.Vertical;
        _in.BackColor = Color.FromArgb(40, 44, 52);
        _in.ForeColor = Color.White;
        _in.BorderStyle = BorderStyle.None;
        _in.Font = Theme.Mono(10.5f);
        _in.KeyDown += OnKeyDown;
        _in.TextChanged += (_, _) => AdjustInputHeight();

        _inputPanel.Controls.Add(_in);
        _inputPanel.Controls.Add(_prompt);
        Controls.Add(_out);
        Controls.Add(_inputPanel);
        Controls.Add(_title);
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title { get => _title.Text; set => _title.Text = value; }

    public void SetRmanMode() { _rman = true; _prompt.Text = "RMAN>"; _prompt.Width = 70; }

    public void SetPromptState(string text, Color color)
    {
        _prompt.Text = text;
        _prompt.ForeColor = color;
    }

    public void FocusInput() => _in.Focus();

    public string InputText { get => _in.Text; }

    public void SetInput(string text)
    {
        _in.Text = text;
        _in.SelectionStart = _in.TextLength;
        _in.Focus();
    }

    void AdjustInputHeight()
    {
        int lines = Math.Clamp(_in.Lines.Length, 2, 10);
        _inputPanel.Height = lines * (_in.Font.Height + 1) + 14;
    }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter && !e.Shift)
        {
            bool force = e.Control;
            var text = _in.Text;
            if (force || IsComplete(text))
            {
                e.SuppressKeyPress = true;
                Submit(text);
            }
            return;
        }
        if (e.KeyCode == Keys.Up && (e.Control || _in.GetLineFromCharIndex(_in.SelectionStart) == 0) && _history.Count > 0)
        {
            e.SuppressKeyPress = true;
            _histPos = _histPos < 0 ? _history.Count - 1 : Math.Max(0, _histPos - 1);
            SetInput(_history[_histPos]);
            return;
        }
        if (e.KeyCode == Keys.Down && (e.Control || _in.GetLineFromCharIndex(_in.SelectionStart) == _in.Lines.Length - 1) && _histPos >= 0)
        {
            e.SuppressKeyPress = true;
            _histPos++;
            if (_histPos >= _history.Count) { _histPos = -1; SetInput(""); }
            else SetInput(_history[_histPos]);
            return;
        }
        if (e.KeyCode == Keys.L && e.Control) { e.SuppressKeyPress = true; _out.Clear(); }
    }

    /// <summary>SQL*Plus で Enter を押したら実行される状態か。</summary>
    bool IsComplete(string text)
    {
        var t = text.TrimEnd();
        if (t.Length == 0) return true;
        if (_rman)
        {
            int open = t.Count(c => c == '{'), close = t.Count(c => c == '}');
            return open == close && t.EndsWith(";");
        }
        var lines = t.Replace("\r", "").Split('\n');
        var first = lines[0].Trim();
        if (lines[^1].Trim() == "/") return true;
        if (Regex.IsMatch(first, @"^\s*(declare|begin|create\s+(or\s+replace\s+)?(procedure|function|trigger))\b", RegexOptions.IgnoreCase))
            return false;
        // SQL*Plus コマンドは 1 行で完結
        if (Regex.IsMatch(first, @"^(set|show|sho|desc|describe|conn|connect|disc|disconnect|startup|shutdown|exit|quit|prompt|col|column|clear|var|variable|print|exec|execute|archive\s+log\s+list|l|list|r|run|rem|help|@|!)(\s|$)", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(first, @"^set\s+(transaction|role)\b", RegexOptions.IgnoreCase) && lines.Length == 1)
            return true;
        return t.EndsWith(";");
    }

    public void Submit(string text)
    {
        if (Executor == null) return;
        if (!string.IsNullOrWhiteSpace(text))
        {
            _history.Add(text.TrimEnd());
            _histPos = -1;
        }
        _in.Clear();
        Echo(text);
        string output;
        try { output = Executor(text); }
        catch (Exception ex) { output = "(シミュレーター内部エラー) " + ex.Message + "\n"; }
        AppendOutput(output);
        Executed?.Invoke();
    }

    /// <summary>コマンドの入力を出力欄に表示する(プロンプト＋行番号付き)。</summary>
    public void Echo(string text)
    {
        var lines = text.Replace("\r", "").TrimEnd('\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string head = i == 0 ? (_rman ? "RMAN> " : "SQL> ") : $"{i + 1,3}  ";
            if (_rman && i > 0) head = $"{i + 1}> ";
            Append(head, Theme.TermPrompt);
            Append(lines[i] + "\n", Theme.TermEcho);
        }
    }

    public void AppendOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (text.Contains('\u000C')) { _out.Clear(); text = text.Replace("\u000C", ""); }
        foreach (var line in Regex.Split(text, "(?<=\n)"))
        {
            if (line.Length == 0) continue;
            var color = Theme.TermText;
            if (Regex.IsMatch(line, @"^(ORA|PLS|SP2|RMAN|TNS)-\d+") || line.StartsWith("ERROR") || line.StartsWith("Warning:")) color = Theme.TermError;
            else if (line.StartsWith("Help: ")) color = Theme.TermNote;
            else if (line.StartsWith("(学習用") || line.StartsWith("(障害") || line.StartsWith("(環境") || line.StartsWith("(待機") || line.StartsWith("(学習シミュレーター")) color = Theme.TermNote;
            else if (Regex.IsMatch(line, @"^(Connected|Database (opened|mounted|altered|closed)|ORACLE instance started|Pluggable|Table created|Commit complete|PL/SQL procedure successfully|Flashback complete|media recovery complete|Finished)")) color = Theme.TermOk;
            Append(line, color);
        }
    }

    public void AppendNote(string text) => Append(text.EndsWith("\n") ? text : text + "\n", Theme.TermNote);

    void Append(string text, Color color)
    {
        _out.SelectionStart = _out.TextLength;
        _out.SelectionLength = 0;
        _out.SelectionColor = color;
        _out.AppendText(text);
        _out.SelectionColor = _out.ForeColor;
        _out.ScrollToCaret();
    }

    public void ClearOutput() => _out.Clear();
}
