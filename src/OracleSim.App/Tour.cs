using System.Runtime.InteropServices;

namespace OracleSim.App;

/// <summary>
/// 画面確認用の自動ツアー(起動引数 --tour 出力フォルダ)。代表的な操作を順に実行し、各場面を PNG に保存して終了する。
/// </summary>
static class Tour
{
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    public static void Capture(Form f, string path)
    {
        Application.DoEvents();
        using var bmp = new Bitmap(f.Width, f.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            PrintWindow(f.Handle, hdc, 2);
            g.ReleaseHdc(hdc);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>場面の一覧。(ファイル名, 実行する操作)。操作は MainForm の公開メソッドを呼ぶ。</summary>
    public static async Task Run(MainForm f, string dir)
    {
        async Task Shot(string name, int wait = 700)
        {
            await Task.Delay(wait);
            Application.DoEvents();
            Capture(f, Path.Combine(dir, name + ".png"));
        }
        f.WindowState = FormWindowState.Normal;
        f.Bounds = new Rectangle(20, 20, 1600, 980);
        await Shot("01_起動直後");

        // レッスン 1 を模範解答で進める
        f.TourSelectLesson("L01");
        f.TourRunLessonAnswers(0, 3);
        await Shot("02_レッスン1_SQLPlus");

        // SQL の結果とエラー表示
        f.TourShow("SQL");
        f.TourA("alter session set container = freepdb1;");
        f.TourA("select * from scott.dept;");
        f.TourA("select ename, sal, deptno from scott.emp where sal > 2500 order by sal desc;");
        f.TourA("select * from scott.nosuch;");
        await Shot("03_問い合わせとエラー");

        // 2 セッションのロック待ち
        f.TourSelectLesson("L11");
        f.TourA("conn scott/tiger@localhost/freepdb1");
        f.TourB("conn scott/tiger@localhost/freepdb1");
        f.TourA("update emp set sal = sal * 2 where empno = 7369;");
        f.TourB("select empno, sal from emp where empno = 7369;");
        f.TourB("update emp set sal = 1000 where empno = 7369;");
        await Shot("04_ロック待ち_SQLPlus");
        f.TourShow("SESSIONS");
        await Shot("05_セッションとロック");
        f.TourShow("ARCH");
        await Shot("06_アーキテクチャ_ロック待ち", 300);
        f.TourShow("SQL");
        f.TourA("commit;");
        f.TourB("commit;");
        await Shot("07_ロック解放後");

        // ログ・スイッチとチェックポイント
        f.TourA("conn / as sysdba");
        f.TourA("alter system switch logfile;");
        f.TourShow("ARCH");
        await Shot("08_アーキテクチャ_ログスイッチ", 250);

        // ARCHIVELOG → RMAN バックアップ → 障害 → 復旧
        f.TourSelectLesson("L16");
        f.TourShow("SQL");
        f.TourA("shutdown immediate");
        f.TourA("startup mount");
        f.TourA("alter database archivelog;");
        f.TourA("alter database open;");
        f.TourA("archive log list");
        await Shot("09_ARCHIVELOG");
        f.TourShow("RMAN");
        f.TourRman("backup database plus archivelog;");
        await Shot("10_RMAN_バックアップ");
        f.TourFault("DATAFILE 19");
        f.TourShow("SQL");
        f.TourA("conn scott/tiger@localhost/freepdb1");
        f.TourA("select * from dept;");
        await Shot("11_データファイル障害_エラー");
        f.TourShow("ARCH");
        await Shot("12_アーキテクチャ_ファイル消失", 300);
        f.TourShow("SQL");
        f.TourA("conn / as sysdba");
        f.TourA("alter session set container = freepdb1;");
        f.TourA("alter database datafile 19 offline;");
        f.TourShow("RMAN");
        f.TourRman("restore datafile 19;");
        f.TourRman("recover datafile 19;");
        await Shot("13_RMAN_リストアとリカバリ");
        f.TourShow("SQL");
        f.TourA("alter database datafile 19 online;");
        f.TourA("select count(*) from scott.dept;");

        // ベクトル検索
        f.TourSelectLesson("L18");
        f.TourA("conn / as sysdba");
        f.TourRunLessonPrepare();
        f.TourRunLessonAnswers(0, 3);
        await Shot("14_ベクトル検索");
        f.TourRunLessonAnswers(3, 4);
        await Shot("14b_ベクトル索引とメモリ設定");
        f.TourShow("ARCH");
        await Shot("14c_アーキテクチャ_ベクトルプール", 300);

        // その他のタブ
        f.TourShow("GRID");
        await Shot("15_結果グリッド");
        f.TourBrowse("FREEPDB1", "SCOTT", "EMP");
        await Shot("16_データベースブラウザ");
        f.TourShow("ALERT");
        await Shot("17_アラートログ");
        f.TourShow("REF");
        await Shot("18_リファレンス");
        f.TourSelectLesson("L04");
        f.TourShowSqlServerNote();
        f.TourShow("SQL");
        await Shot("19_SQLServerとの違い");
        f.Close();
    }
}
