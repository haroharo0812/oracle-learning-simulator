namespace OracleSim.App;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // --tour 出力フォルダ: 代表的な操作を自動で行い、各場面を撮影して終了する(画面確認用)
        int t = Array.IndexOf(args, "--tour");
        if (t >= 0)
        {
            var dir = t + 1 < args.Length ? args[t + 1] : Path.Combine(AppContext.BaseDirectory, "tour");
            var form = new MainForm(Path.Combine(Path.GetTempPath(), "oraclesim_tour_progress.json"));
            form.Shown += async (_, _) => await Tour.Run(form, dir);
            Application.Run(form);
            return;
        }
        Application.Run(new MainForm());
    }
}
