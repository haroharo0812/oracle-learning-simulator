using System.Drawing.Text;

namespace OracleSim.App;

/// <summary>画面の色とフォント。</summary>
static class Theme
{
    public static readonly Color TermBack = Color.FromArgb(24, 26, 30);
    public static readonly Color TermText = Color.FromArgb(220, 223, 228);
    public static readonly Color TermPrompt = Color.FromArgb(120, 200, 255);
    public static readonly Color TermEcho = Color.FromArgb(255, 214, 102);
    public static readonly Color TermError = Color.FromArgb(255, 120, 110);
    public static readonly Color TermNote = Color.FromArgb(140, 150, 165);
    public static readonly Color TermOk = Color.FromArgb(120, 220, 140);
    public static readonly Color Accent = Color.FromArgb(199, 70, 52);      // Oracle の赤
    public static readonly Color AccentDark = Color.FromArgb(150, 45, 35);
    public static readonly Color PanelBack = Color.FromArgb(247, 247, 249);
    public static readonly Color Good = Color.FromArgb(46, 140, 70);
    public static readonly Color Warn = Color.FromArgb(214, 137, 16);
    public static readonly Color Bad = Color.FromArgb(200, 50, 50);
    public static readonly Color Muted = Color.FromArgb(110, 116, 125);

    static readonly HashSet<string> Installed = new InstalledFontCollection().Families.Select(f => f.Name).ToHashSet();

    static string Pick(params string[] names) => names.FirstOrDefault(Installed.Contains) ?? names[^1];

    public static readonly string MonoName = Pick("BIZ UDゴシック", "ＭＳ ゴシック", "Consolas");
    public static readonly string UiName = Pick("Yu Gothic UI", "Meiryo UI", "Segoe UI");

    /// <summary>アプリのアイコン(赤いデータベースの円柱)をその場で描く。</summary>
    public static Icon AppIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(Accent);
            using var top = new SolidBrush(Color.FromArgb(235, 120, 100));
            using var pen = new Pen(Color.White, 3);
            g.FillRectangle(body, 10, 14, 44, 38);
            g.FillEllipse(body, 10, 42, 44, 18);
            g.FillEllipse(top, 10, 6, 44, 18);
            g.DrawArc(pen, 12, 26, 40, 14, 0, 180);
            g.DrawArc(pen, 12, 38, 40, 14, 0, 180);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public static Font Mono(float size = 10.5f, FontStyle st = FontStyle.Regular) => new(MonoName, size, st);
    public static Font Ui(float size = 9.5f, FontStyle st = FontStyle.Regular) => new(UiName, size, st);
}
