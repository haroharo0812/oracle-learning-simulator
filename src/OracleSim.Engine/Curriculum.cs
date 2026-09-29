using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>
/// 学習コースの定義(教材本文・課題・模範解答・採点)。
/// 模範解答の書式: 行頭なし=セッション A、「B>」=セッション B、「RMAN>」=RMAN、「!」=画面操作(障害の注入など)。
/// </summary>
public static partial class Curriculum
{
    static CheckResult Ok(bool ok, string failMessage) => ok ? CheckResult.Pass() : CheckResult.Fail(failMessage);

    static LessonStep Step(string instruction, string answer, Func<LabContext, CheckResult> check, string explanation, string hint = null, string panel = "SQL") =>
        new() { Instruction = instruction, Answer = answer, Check = check, Explanation = explanation, Hint = hint, Panel = panel };

    static bool UserIs(SqlPlusSession s, string user, string con = null) =>
        s.Session.Connected && s.Session.UserName == user && (con == null || s.Session.ConName == con);

    public static List<Course> All { get; } = Build();

    static List<Course> Build() => new()
    {
        new Course
        {
            Id = "C1", Title = "1. はじめての Oracle(基礎編)",
            Summary = "SQL*Plus での接続、インスタンスの起動と停止、マルチテナント(CDB/PDB)、ユーザーと権限。",
            Lessons = { L01(), L02(), L03(), L04() }
        },
        new Course
        {
            Id = "C2", Title = "2. SQL とデータ操作",
            Summary = "表の作成(23ai の新構文)、問い合わせ、結合と集計、トランザクション、PL/SQL、実行計画。",
            Lessons = { L05(), L06(), L07(), L08(), L09(), L10() }
        },
        new Course
        {
            Id = "C3", Title = "3. しくみを理解する(アーキテクチャ)",
            Summary = "読み取り一貫性とロック、REDO と UNDO、チェックポイント、インスタンス障害からの自動回復。",
            Lessons = { L11(), L12(), L13() }
        },
        new Course
        {
            Id = "C4", Title = "4. バックアップとリカバリ",
            Summary = "ARCHIVELOG モード、RMAN によるバックアップ、データファイル障害の復旧、フラッシュバック。",
            Lessons = { L14(), L15(), L16(), L17() }
        },
        new Course
        {
            Id = "C5", Title = "5. Oracle AI Database 26ai の新機能",
            Summary = "AI Vector Search、JSON リレーショナル・デュアリティ・ビュー、SQL ドメインとアノテーション。",
            Lessons = { L18(), L19(), L20() }
        },
    };

    public static IEnumerable<Lesson> AllLessons => All.SelectMany(c => c.Lessons);

    // =====================================================================
    // コース 1
    // =====================================================================
    static Lesson L01() => new()
    {
        Id = "L01", Title = "SQL*Plus で接続してみよう",
        Intro = """
            Oracle AI Database 26ai は、Oracle Database 23ai の後継です(2025 年 10 月に改称)。
            中身は 23ai と同じコードの延長で、内部の版数は 23.26.x です(23=基底リリース、26=2026 年、x=四半期ごとのリリース・アップデート)。
            このシミュレーターは無償版「Oracle AI Database 26ai Free(23.26.3)」の既定構成を再現しています。
            Free 版の制限は CPU 2 コア・メモリ 2GB・ユーザー・データ 12GB です。

            Oracle では 1 つのインスタンス(メモリとプロセス)に「コンテナ・データベース(CDB)」が 1 つあり、
            その中に「プラガブル・データベース(PDB)」を複数入れます。21c 以降は非 CDB 構成がなくなりました。
              ・CDB$ROOT … 全体の管理用(ここに業務データを置かない)
              ・PDB$SEED … 新しい PDB を作るときのひな型(読取り専用)
              ・FREEPDB1 … Free 版に最初からある業務用 PDB

            SQL*Plus は Oracle 付属のコマンドライン・ツールです。「CONNECT / AS SYSDBA」は OS 認証で、
            データベースの管理者特権(SYSDBA)を持つ SYS ユーザーとして接続します。
            """,
        SqlServerNote = """
            ・SQL Server の「インスタンス＋複数のデータベース」に近いのが「CDB＋複数の PDB」です。
            ・sqlcmd に当たるのが SQL*Plus、sa(sysadmin)に当たるのが SYS(SYSDBA)です。
            ・SQL Server の USE db に当たる操作は ALTER SESSION SET CONTAINER = PDB名 です。
            ・SQL Server と違い、Oracle の文字列は '' が NULL と同じ扱いになります(後のレッスンで体験します)。
            """,
        Prepare = "!ENSUREOPEN",
        Steps =
        {
            Step("SYSDBA として接続してください(すでに接続済みでも、もう一度実行して構いません)。",
                "conn / as sysdba",
                c => Ok(c.A.Session.Connected && c.A.Session.IsSysdba, "SYSDBA で接続されていません。CONNECT / AS SYSDBA を実行してください。"),
                "「Connected.」と表示されれば成功です。OS 認証なのでパスワードは要りません。接続先は CDB$ROOT です。",
                "SQL*Plus のコマンドは末尾の ; が不要です(付けても構いません)。"),
            Step("データベースのバージョンを確認してください(V$VERSION ビューの BANNER_FULL 列)。",
                "select banner_full from v$version;",
                c => Ok(c.Ran("A", @"FROM V\$VERSION"), "V$VERSION を問い合わせてください。"),
                "「Oracle AI Database 26ai Free Release 23.26.3.0.0」と表示されます。V$ で始まるビューは「動的パフォーマンス・ビュー」で、インスタンスの今の状態を見る窓です。",
                "SQL 文は最後に ; を付けると実行されます。"),
            Step("今つながっているコンテナ名を表示してください(SQL*Plus の SHOW コマンド)。",
                "show con_name",
                c => Ok(c.RanPlus("A", @"^SHOW? CON_NAME"), "SHOW CON_NAME を実行してください。"),
                "CDB$ROOT と表示されます。SYSDBA の OS 認証接続は、まずルートにつながります。"),
            Step("CDB の中にある PDB の一覧を表示してください。",
                "show pdbs",
                c => Ok(c.RanPlus("A", @"^SHOW? PDBS"), "SHOW PDBS を実行してください。"),
                "PDB$SEED(READ ONLY)と FREEPDB1(READ WRITE)が見えます。OPEN MODE が MOUNTED の PDB は閉じていて使えません。"),
            Step("業務用の PDB「FREEPDB1」にセッションを切り替えてください。",
                "alter session set container = freepdb1;",
                c => Ok(c.A.Session.ConName == "FREEPDB1", "ALTER SESSION SET CONTAINER = FREEPDB1; を実行してください。"),
                "接続を張り直さずに、同じセッションのまま PDB へ移動できます(共通ユーザーの SYS だからできる操作です)。"),
            Step("ユーザー名とコンテナ名を SQL で確認してください(SYS_CONTEXT 関数)。",
                "select user, sys_context('USERENV', 'CON_NAME') con from dual;",
                c => Ok(c.Ran("A", @"SYS_CONTEXT"), "SYS_CONTEXT('USERENV','CON_NAME') を使って問い合わせてください。"),
                "DUAL は 1 行だけの表です。23ai 以降は FROM DUAL を省略して「SELECT USER;」とも書けます。"),
        }
    };

    static Lesson L02() => new()
    {
        Id = "L02", Title = "インスタンスの起動と停止",
        Intro = """
            「インスタンス」はメモリ(SGA)とバックグラウンド・プロセスの集まり、「データベース」はディスク上のファイル群です。
            起動は 3 段階で進みます。
              ① NOMOUNT … パラメータ・ファイル(SPFILE)を読み、SGA を確保し、PMON・DBW0・LGWR・CKPT・SMON などのプロセスを起動
              ② MOUNT   … 制御ファイルを開き、データファイルと REDO ログの場所を把握
              ③ OPEN    … データファイルとオンライン REDO ログを開いて、利用者が使えるようにする

            停止(SHUTDOWN)には 4 つの方法があります。
              NORMAL        … 全員のログオフを待つ(待ち続けることがある)
              TRANSACTIONAL … 実行中のトランザクションの終了を待つ
              IMMEDIATE     … 未コミットをロールバックして切断し、チェックポイントを取って整合的に停止(通常はこれ)
              ABORT         … 何もせず即停止(停電と同じ。次回起動時に自動のインスタンス・リカバリが走る)

            右の「アーキテクチャ」タブで、起動・停止に合わせてプロセスやファイルの状態が変わる様子を確認してください。
            """,
        SqlServerNote = """
            ・SQL Server はサービスの起動＝全データベースのオンラインですが、Oracle は NOMOUNT/MOUNT/OPEN を段階的に進められます。
            ・MOUNT 状態は、データファイルを閉じたまま管理作業(ARCHIVELOG への切替、リストアなど)をするための状態です。
            ・SHUTDOWN IMMEDIATE は SQL Server の SHUTDOWN(チェックポイントあり)、SHUTDOWN ABORT は SHUTDOWN WITH NOWAIT に近い動きです。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba",
        Steps =
        {
            Step("PDB に入っている場合に備えて、ルート(CDB$ROOT)に戻ってください。",
                "alter session set container = cdb$root;",
                c => Ok(c.A.Session.IsSysdba && c.A.Session.ConName == "CDB$ROOT", "SYSDBA で CDB$ROOT にいる必要があります(CONN / AS SYSDBA でも可)。"),
                "PDB に接続したまま SHUTDOWN すると、インスタンスではなくその PDB だけが閉じます。インスタンス全体の操作はルートで行います。"),
            Step("インスタンスを正常に停止してください(未コミットはロールバックして停止する方法)。",
                "shutdown immediate",
                c => Ok(c.Server.State == InstanceState.Shutdown, "SHUTDOWN IMMEDIATE を実行してください。"),
                "Database closed. → Database dismounted. → ORACLE instance shut down. の順に表示されます。停止前にチェックポイントが取られるので、次回はリカバリなしで起動できます。",
                panel: "ARCH"),
            Step("まずインスタンスだけを起動してください(NOMOUNT)。",
                "startup nomount",
                c => Ok(c.Server.State == InstanceState.NoMount || c.Ran("A", @"V\$INSTANCE") && c.Server.State != InstanceState.Shutdown, "STARTUP NOMOUNT を実行してください。"),
                "SGA(Total System Global Area …)が確保され、バックグラウンド・プロセスが起動しました。まだ制御ファイルもデータファイルも開いていません。",
                panel: "ARCH"),
            Step("インスタンスの状態を V$INSTANCE で確認してください。",
                "select instance_name, status from v$instance;",
                c => Ok(c.Ran("A", @"V\$INSTANCE"), "SELECT STATUS FROM V$INSTANCE; を実行してください。"),
                "STATUS は STARTED です。この段階では V$DATABASE を見ると ORA-01507(database not mounted)になります。試してみても構いません。"),
            Step("データベースをマウントしてください。",
                "alter database mount;",
                c => Ok(c.Server.State is InstanceState.Mount or InstanceState.Open, "ALTER DATABASE MOUNT; を実行してください。"),
                "制御ファイル(control01.ctl と control02.ctl の 2 重化)が開かれました。V$DATABASE や V$DATAFILE が見られるようになります。",
                panel: "ARCH"),
            Step("データベースをオープンしてください。",
                "alter database open;",
                c => Ok(c.Server.State == InstanceState.Open, "ALTER DATABASE OPEN; を実行してください。"),
                "データファイルとオンライン REDO ログが開かれ、利用可能になりました。FREEPDB1 は状態を保存(SAVE STATE)してあるので自動で OPEN します。いきなり STARTUP だけを実行すると、この 3 段階が一度に行われます。",
                panel: "ARCH"),
        }
    };

    static Lesson L03() => new()
    {
        Id = "L03", Title = "マルチテナント: PDB を作る",
        Intro = """
            新しい PDB は、ひな型の PDB$SEED をコピーして数秒で作れます。既存の PDB を複製(クローン)することもできます。
            作った直後の PDB は MOUNTED(閉じた状態)なので、OPEN してから使います。
            インスタンスを再起動したときに自動で開くようにするには SAVE STATE で状態を保存します。

            PDB へは「サービス名」で接続します。サービス名は PDB 名と同じです。
              CONNECT ユーザー/パスワード@ホスト:ポート/サービス名   例: devadmin/Dev#2026@localhost/devpdb
            """,
        SqlServerNote = """
            ・PDB の作成は SQL Server の CREATE DATABASE に近いですが、ひな型(PDB$SEED)のコピーなので辞書やシステム表が最初から入っています。
            ・PDB ごとにユーザーを持てます(SQL Server のデータベース・ユーザーに近い「ローカル・ユーザー」)。
            ・PDB を別の CDB へ付け替える(アンプラグ／プラグ)こともでき、データベースの移動が容易です。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba",
        Steps =
        {
            Step("PDB$SEED から新しい PDB「DEVPDB」を作ってください。管理ユーザーは devadmin、パスワードは Dev#2026 とします。",
                "create pluggable database devpdb admin user devadmin identified by Dev#2026;",
                c => Ok(c.Server.FindContainer("DEVPDB") != null, "CREATE PLUGGABLE DATABASE devpdb ADMIN USER devadmin IDENTIFIED BY Dev#2026; を実行してください(CDB$ROOT で)。"),
                "PDB$SEED のファイルがコピーされ、DEVPDB 用のデータファイル(system01.dbf など)が作られました。ADMIN USER には PDB_DBA ロールが付きます。",
                "PDB はルート(CDB$ROOT)でしか作れません。"),
            Step("PDB の一覧を表示して、DEVPDB の状態を確認してください。",
                "show pdbs",
                c => Ok(c.RanPlus("A", @"^SHOW? PDBS"), "SHOW PDBS を実行してください。"),
                "DEVPDB は MOUNTED(閉じている)です。このままでは接続できません。"),
            Step("DEVPDB をオープンしてください。",
                "alter pluggable database devpdb open;",
                c => Ok(c.Server.FindContainer("DEVPDB")?.IsOpen == true, "ALTER PLUGGABLE DATABASE devpdb OPEN; を実行してください。"),
                "READ WRITE で開きました。ALTER PLUGGABLE DATABASE ALL OPEN で全 PDB をまとめて開くこともできます。"),
            Step("再起動後も DEVPDB が自動で開くように、状態を保存してください。",
                "alter pluggable database devpdb save state;",
                c => Ok(c.Server.FindContainer("DEVPDB")?.SavedState == true, "ALTER PLUGGABLE DATABASE devpdb SAVE STATE; を実行してください。"),
                "SAVE STATE をしないと、インスタンス再起動後の PDB は MOUNTED のままになります(よくある“つながらない”原因です)。"),
            Step("devadmin で DEVPDB に接続してください。",
                "conn devadmin/Dev#2026@localhost/devpdb",
                c => Ok(UserIs(c.A, "DEVADMIN", "DEVPDB"), "CONNECT devadmin/Dev#2026@localhost/devpdb を実行してください。"),
                "「@localhost/devpdb」はホスト名とサービス名です。パスワードは大文字・小文字を区別します。"),
            Step("SYSDBA に戻ってください。",
                "conn / as sysdba",
                c => Ok(c.A.Session.IsSysdba, "CONN / AS SYSDBA を実行してください。"),
                "以降のレッスンのために SYSDBA に戻りました。"),
        }
    };

    static Lesson L04() => new()
    {
        Id = "L04", Title = "ユーザーと権限(23ai の新しい権限)",
        Intro = """
            PDB の中で作るユーザーは「ローカル・ユーザー」です。ルートで作る共通ユーザーは名前が C## で始まる必要があります。
            ユーザーを作っただけでは接続もできません。必要な権限を付与します。

              ・CREATE SESSION … 接続する権限
              ・QUOTA … 表領域に表を作ってデータを入れるための割当て(ないと INSERT 時に ORA-01950)
              ・DB_DEVELOPER_ROLE(23ai 以降)… 開発者向けに必要十分な権限をまとめたロール。
                 以前の CONNECT/RESOURCE の組合せより、今はこちらが推奨です。
              ・スキーマ権限(23ai 以降)… 「GRANT SELECT ANY TABLE ON SCHEMA scott TO app」のように、
                 特定スキーマの全表(今後作る表も含む)をまとめて許可できます。

            SCOTT スキーマ(EMP/DEPT 表)は、このシミュレーターに学習用サンプルとして入っています(パスワード tiger)。
            """,
        SqlServerNote = """
            ・SQL Server はログイン(サーバー)とユーザー(データベース)が別ですが、Oracle はユーザー＝スキーマ(オブジェクトの持ち主)です。
            ・スキーマ権限は SQL Server の「GRANT SELECT ON SCHEMA::dbo TO user」に相当し、23ai で Oracle にも入りました。
            ・Oracle のパスワードは大文字・小文字を区別します(IDENTIFIED BY App#2026 と app#2026 は別)。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba",
        Steps =
        {
            Step("FREEPDB1 に切り替えてください。",
                "alter session set container = freepdb1;",
                c => Ok(c.A.Session.ConName == "FREEPDB1", "ALTER SESSION SET CONTAINER = FREEPDB1; を実行してください。"),
                "業務用のユーザーはルートではなく PDB の中に作ります。"),
            Step("ユーザー app(パスワード App#2026)を作り、USERS 表領域に 100MB の割当てを与えてください。",
                "create user app identified by App#2026 quota 100m on users;",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Quotas.ContainsKey("USERS") == true, "CREATE USER app IDENTIFIED BY App#2026 QUOTA 100M ON users; を FREEPDB1 で実行してください。"),
                "ユーザーができました。まだ権限が何もないので接続できません。"),
            Step("試しに app で接続してみてください(失敗するのが正解です)。",
                "conn app/App#2026@localhost/freepdb1",
                c => Ok(c.RanPlus("A", @"^CONN(ECT)? APP/"), "CONN app/App#2026@localhost/freepdb1 を実行してください。"),
                "ORA-01045(CREATE SESSION 権限がない)で拒否されました。接続が切れたので次の手順で SYSDBA に戻ります。"),
            Step("SYSDBA で FREEPDB1 に入り直し、app に DB_DEVELOPER_ROLE を付与してください。",
                """
                conn / as sysdba
                alter session set container = freepdb1;
                grant db_developer_role to app;
                """,
                c => Ok(c.Server.FindContainer("FREEPDB1")?.Grants.Any(g => g.Grantee == "APP" && g.Privilege == "DB_DEVELOPER_ROLE") == true, "GRANT DB_DEVELOPER_ROLE TO app; を FREEPDB1 で実行してください。"),
                "DB_DEVELOPER_ROLE には CREATE SESSION・CREATE TABLE・CREATE VIEW・CREATE PROCEDURE・CREATE DOMAIN などが含まれます(UNLIMITED TABLESPACE は含まないので、QUOTA が必要です)。"),
            Step("23ai のスキーマ権限で、SCOTT スキーマの全表を読めるようにしてください。",
                "grant select any table on schema scott to app;",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.Grants.Any(g => g.Grantee == "APP" && g.Schema == "SCOTT") == true, "GRANT SELECT ANY TABLE ON SCHEMA scott TO app; を実行してください。"),
                "表ごとに GRANT SELECT ON scott.emp … と書かなくても、スキーマ単位で許可できます。後から SCOTT に作られる表にも自動で効きます。"),
            Step("app で接続し、SCOTT.EMP の件数を数えてください。",
                """
                conn app/App#2026@localhost/freepdb1
                select count(*) from scott.emp;
                """,
                c => Ok(UserIs(c.A, "APP") && c.Ran("A", @"FROM SCOTT\.EMP"), "app で接続して SELECT COUNT(*) FROM scott.emp; を実行してください。"),
                "14 件と表示されれば成功です。この後のレッスンでは主に app ユーザーを使います。"),
        }
    };

    // =====================================================================
    // コース 2
    // =====================================================================
    const string ConnApp = "!ENSUREAPP\nconn app/App#2026@localhost/freepdb1";

    static Lesson L05() => new()
    {
        Id = "L05", Title = "表を作る(23ai の新しい書き方)",
        Intro = """
            23ai / 26ai では、表の作成が書きやすくなりました。
              ・CREATE TABLE IF NOT EXISTS … すでにあってもエラーにしない
              ・BOOLEAN 型 … TRUE / FALSE を SQL で直接扱える
              ・複数行の INSERT … VALUES (…), (…), (…) とまとめて書ける
            連番には IDENTITY 列(GENERATED ALWAYS AS IDENTITY)を使います。

            主な型: NUMBER(p,s) 数値 / VARCHAR2(n) 可変長文字列(n はバイト数)/ DATE 日付と時刻(秒まで)/
                    TIMESTAMP 小数秒つき / BOOLEAN / JSON / VECTOR(ベクトル)
            """,
        SqlServerNote = """
            ・SQL Server の IDENTITY(1,1) に当たるのが GENERATED ALWAYS AS IDENTITY です。
            ・SQL Server の BIT に当たるのが BOOLEAN(23ai から)。
            ・VARCHAR2(50) の 50 は既定で「バイト数」です。UTF-8 の日本語は 1 文字 3 バイトなので、全角 16 文字で一杯になります。
            ・Oracle では空文字 '' を入れると NULL になります(NOT NULL 列に '' は入りません)。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("商品表 products を作ってください(ID は自動採番、価格は 0 以上、在庫ありは BOOLEAN で既定値 TRUE)。",
                "create table if not exists products (id number generated always as identity primary key, name varchar2(50) not null, price number(8) check (price >= 0), in_stock boolean default true);",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Objects.GetValueOrDefault("PRODUCTS") is Table t && t.Columns.Any(x => x.Type.Kind == TypeKind.Boolean), "app で CREATE TABLE products …(BOOLEAN 列を含む)を実行してください。"),
                "主キー(PRIMARY KEY)には自動で一意索引が作られ、CHECK 制約と NOT NULL 制約も登録されました。IF NOT EXISTS なので、もう一度実行してもエラーになりません。",
                "既に app で接続しているか確認してください(SHOW USER)。"),
            Step("表の構造を DESC で確認してください。",
                "desc products",
                c => Ok(c.RanPlus("A", @"^DESC(RIBE)? PRODUCTS"), "DESC products を実行してください。"),
                "ID 列は主キーなので NOT NULL が付いています。NUMBER(8) は整数 8 桁です。"),
            Step("3 件の商品を 1 つの INSERT 文でまとめて登録してください。",
                "insert into products (name, price) values ('ノート', 200), ('ペン', 120), ('消しゴム', 80);",
                c => Ok(c.Ran("A", @"^INSERT INTO PRODUCTS"), "INSERT INTO products (name, price) VALUES (…), (…), (…); を実行してください。"),
                "「3 rows created.」と表示されます。複数行の VALUES は 23ai からの書き方です。ID は自動で 1,2,3 と振られます。"),
            Step("変更を確定してください。",
                "commit;",
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from app.products") ?? 0m) >= 3, "COMMIT; を実行してください(3 件以上がコミットされている必要があります)。"),
                "COMMIT するまで、ほかのセッションからはこの 3 件が見えません。"),
            Step("在庫ありの商品だけを表示してください(BOOLEAN 列をそのまま条件に書けます)。",
                "select * from products where in_stock;",
                c => Ok(c.Ran("A", @"WHERE IN_STOCK"), "SELECT * FROM products WHERE in_stock; を実行してください。"),
                "BOOLEAN 列は「WHERE in_stock」だけで条件になります。IS TRUE / IS FALSE と書くこともできます。"),
            Step("CHECK 制約の違反を体験してください(価格にマイナスを入れる)。",
                "insert into products (name, price) values ('不良品', -1);",
                c => Ok(c.Failed("A", 2290), "価格が負の INSERT を実行して ORA-02290 を出してください。"),
                "ORA-02290: check constraint (APP.SYS_C…) violated になりました。制約に名前を付けておくと(CONSTRAINT price_chk CHECK …)エラーが読みやすくなります。"),
        }
    };

    static Lesson L06() => new()
    {
        Id = "L06", Title = "問い合わせの基本",
        Intro = """
            SELECT 文の基本は「SELECT 列 FROM 表 WHERE 条件 ORDER BY 並び順」です。
            先頭の n 件だけを取るには FETCH FIRST n ROWS ONLY を使います(12c 以降の標準 SQL)。
            NULL は「値がない」ことを表し、= では比較できません。IS NULL / IS NOT NULL を使います。
            NVL(列, 代わりの値) で NULL を別の値に置き換えられます。
            """,
        SqlServerNote = """
            ・SQL Server の TOP 3 に当たるのが FETCH FIRST 3 ROWS ONLY(SQL Server の OFFSET … FETCH と同じ構文)です。
            ・ISNULL(x, 0) に当たるのが NVL(x, 0)(COALESCE はどちらにもあります)。
            ・23ai から FROM 句なしの SELECT(SELECT SYSDATE;)が書けるようになりました。
            ・文字列の連結は + ではなく || です。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("部門 20 の社員の名前と給与を、給与の高い順に表示してください(scott.emp)。",
                "select ename, sal from scott.emp where deptno = 20 order by sal desc;",
                c => Ok(c.Ran("A", @"FROM SCOTT\.EMP .*WHERE .*DEPTNO\s*=\s*20.*ORDER BY"), "WHERE deptno = 20 と ORDER BY sal DESC を使ってください。"),
                "同じ給与(3000)の SCOTT と FORD は順序が保証されません。並び順を確定させたいときは ORDER BY sal DESC, ename のように列を足します。"),
            Step("給与の高い上位 3 人を表示してください。",
                "select ename, sal from scott.emp order by sal desc fetch first 3 rows only;",
                c => Ok(c.Ran("A", @"FETCH FIRST"), "FETCH FIRST 3 ROWS ONLY を使ってください。"),
                "FETCH FIRST 2 ROWS WITH TIES にすると、同順位の行もまとめて返します。古い書き方では ROWNUM を使います。"),
            Step("FROM 句を書かずに現在日時を表示してください(23ai の新機能)。",
                "select sysdate;",
                c => Ok(c.Ran("A", @"^SELECT (?!.*\bFROM\b)"), "FROM を付けずに SELECT SYSDATE; を実行してください。"),
                "以前は SELECT SYSDATE FROM DUAL; と書く必要がありました。表示形式は NLS_DATE_FORMAT(既定 DD-MON-RR)で決まります。"),
            Step("歩合(comm)が NULL の社員を探し、NULL を 0 に置き換えて表示してください。",
                "select ename, nvl(comm, 0) comm from scott.emp where comm is null;",
                c => Ok(c.Ran("A", @"IS NULL") && c.Ran("A", @"NVL\("), "WHERE comm IS NULL と NVL(comm, 0) を使ってください。"),
                "comm = NULL と書くと 1 件も返りません(NULL との比較は常に「不明」になるため)。TURNER の comm は 0 なので NULL ではない点にも注意してください。"),
            Step("部門ごとの人数と平均給与を出してください。",
                "select deptno, count(*) cnt, round(avg(sal)) avg_sal from scott.emp group by deptno order by deptno;",
                c => Ok(c.Ran("A", @"GROUP BY"), "GROUP BY deptno を使ってください。"),
                "SELECT に集計関数以外の列を書くときは、その列を GROUP BY に入れる必要があります(入れないと ORA-00979)。"),
        }
    };

    static Lesson L07() => new()
    {
        Id = "L07", Title = "結合・集計・分析関数",
        Intro = """
            複数の表を列の値で結び付けるのが結合(JOIN)です。
              ・内部結合 JOIN … 両方に一致する行だけ
              ・左外部結合 LEFT JOIN … 左の表の行は必ず残る(一致しない右側は NULL)
            23ai からは GROUP BY に SELECT で付けた別名を書けます。
            分析関数(ウィンドウ関数)は、行をまとめずに順位や累計を付けます。 RANK() OVER (ORDER BY sal DESC) など。
            """,
        SqlServerNote = """
            ・結合と分析関数の書き方は SQL Server とほぼ同じです。
            ・Oracle 独自の外部結合 (+) 記法(WHERE e.deptno(+) = d.deptno)は古いコードでよく見かけますが、新規は ANSI の LEFT JOIN を使います。
            ・GROUP BY の別名指定は SQL Server ではできませんが、23ai の Oracle ではできます。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("社員名と部門名を結合して表示してください。",
                "select e.ename, d.dname from scott.emp e join scott.dept d on e.deptno = d.deptno order by d.dname, e.ename;",
                c => Ok(c.Ran("A", @"\bJOIN\b.*\bON\b"), "JOIN … ON e.deptno = d.deptno を使ってください。"),
                "14 行が返ります。部門 40(OPERATIONS)には社員がいないので、内部結合では出てきません。"),
            Step("社員のいない部門も含めて、部門ごとの人数を出してください(外部結合)。",
                "select d.dname, count(e.empno) cnt from scott.dept d left join scott.emp e on e.deptno = d.deptno group by d.dname order by d.dname;",
                c => Ok(c.Ran("A", @"LEFT (OUTER )?JOIN"), "LEFT JOIN と COUNT(e.empno) を使ってください。"),
                "OPERATIONS が 0 人で出てきます。COUNT(*) ではなく COUNT(e.empno) にするのがポイントです(NULL は数えない)。"),
            Step("入社年ごとの人数を出してください。GROUP BY には SELECT の別名を使ってください(23ai)。",
                "select to_char(hiredate, 'YYYY') as yr, count(*) cnt from scott.emp group by yr order by yr;",
                c => Ok(c.Ran("A", @"GROUP BY YR"), "SELECT で付けた別名 yr を GROUP BY yr に書いてください。"),
                "以前は GROUP BY TO_CHAR(hiredate, 'YYYY') と式を繰り返す必要がありました。"),
            Step("平均給与が 2000 を超える職種だけを表示してください。",
                "select job, round(avg(sal)) avg_sal from scott.emp group by job having avg(sal) > 2000;",
                c => Ok(c.Ran("A", @"HAVING"), "HAVING avg(sal) > 2000 を使ってください。"),
                "WHERE は集計前の行を、HAVING は集計後のグループを絞り込みます。"),
            Step("給与の順位(同額は同順位)を全社員に付けてください。",
                "select ename, sal, rank() over (order by sal desc) rk from scott.emp;",
                c => Ok(c.Ran("A", @"OVER\s*\("), "RANK() OVER (ORDER BY sal DESC) を使ってください。"),
                "SCOTT と FORD はともに 2 位、次は 4 位になります(DENSE_RANK なら 3 位)。PARTITION BY deptno を加えると部門ごとの順位になります。"),
        }
    };

    static Lesson L08() => new()
    {
        Id = "L08", Title = "トランザクション",
        Intro = """
            Oracle のトランザクションは、最初の DML(INSERT/UPDATE/DELETE)で自動的に始まり、COMMIT か ROLLBACK で終わります。
            SAVEPOINT で途中に目印を付けると、そこまでだけを取り消せます(ROLLBACK TO)。

            重要: CREATE・ALTER・DROP などの DDL は、実行の前後に「暗黙のコミット」をします。
            DML の途中で DDL を実行すると、それまでの変更は確定してしまい、ROLLBACK で戻せません。
            SQL*Plus の既定は AUTOCOMMIT OFF(自動コミットしない)です。
            """,
        SqlServerNote = """
            ・SQL Server は既定が自動コミット(BEGIN TRAN を書いたときだけ明示トランザクション)ですが、Oracle は常に明示的な COMMIT が必要です。
            ・SQL Server では DDL もトランザクションの中でロールバックできますが、Oracle の DDL は暗黙コミットされます。
            ・SAVE TRANSACTION に当たるのが SAVEPOINT です。
            """,
        Prepare = "!ENSUREPRODUCTS\nconn app/App#2026@localhost/freepdb1",
        Steps =
        {
            Step("全商品の価格を 10% 値上げしてください(まだコミットしない)。",
                "update products set price = price * 1.1;",
                c => Ok(c.Ran("A", @"^UPDATE PRODUCTS SET"), "UPDATE products SET price = price * 1.1; を実行してください。"),
                "この時点でトランザクションが始まりました。右の「セッションとロック」で、UNDO を使うトランザクションが見えます。",
                panel: "SESSIONS"),
            Step("削除の前にセーブポイントを作ってください。",
                "savepoint before_delete;",
                c => Ok(c.Ran("A", @"^SAVEPOINT"), "SAVEPOINT before_delete; を実行してください。"),
                "ここまでの変更(値上げ)を残したまま、この後の変更だけを取り消せるようになります。"),
            Step("価格が 100 未満の商品を削除してください。",
                "delete from products where price < 100;",
                c => Ok(c.Ran("A", @"^DELETE FROM PRODUCTS"), "DELETE FROM products WHERE price < 100; を実行してください。"),
                "消しゴム(80×1.1=88)が削除されました。"),
            Step("削除だけを取り消してください。",
                "rollback to before_delete;",
                c => Ok(c.Ran("A", @"^ROLLBACK TO"), "ROLLBACK TO before_delete; を実行してください。"),
                "削除は UNDO の情報を使って元に戻されました。値上げは残っています。"),
            Step("値上げを確定してください。",
                "commit;",
                c => Ok(c.Ran("A", @"^COMMIT") && c.A.Session.Txn == null, "COMMIT; を実行してください。"),
                "コミットで REDO がログ・ファイルへ書き出され(LGWR)、変更が確定しました。「アーキテクチャ」タブのイベントで確認できます。",
                panel: "ARCH"),
            Step("DDL の暗黙コミットを体験してください: 商品を 1 件追加 → 表を 1 つ作成 → ROLLBACK → 件数を確認。",
                """
                insert into products (name, price) values ('定規', 150);
                create table tmp_x (id number);
                rollback;
                select count(*) from products where name = '定規';
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from app.products where name = '定規'") ?? 0m) >= 1, "INSERT → CREATE TABLE → ROLLBACK の順に実行し、定規が残ることを確認してください。"),
                "ROLLBACK したのに「定規」は残っています。CREATE TABLE の前に暗黙のコミットが行われたためです。本番で DML と DDL を混ぜるときは要注意です。"),
        }
    };

    static Lesson L09() => new()
    {
        Id = "L09", Title = "PL/SQL 入門",
        Intro = """
            PL/SQL は Oracle の手続き型言語です。「DECLARE(宣言)→ BEGIN(処理)→ EXCEPTION(例外処理)→ END;」で 1 つのブロックです。
            SQL*Plus では、ブロックの最後の行に「/」だけを書くと実行されます。
            DBMS_OUTPUT.PUT_LINE の出力を見るには、先に SET SERVEROUTPUT ON にします。

            よく使う構文:
              ・変数 v_cnt NUMBER;   表の列と同じ型にするなら v_sal emp.sal%TYPE;
              ・SELECT … INTO 変数 … (0 件なら NO_DATA_FOUND、2 件以上なら TOO_MANY_ROWS の例外)
              ・FOR i IN 1..5 LOOP … END LOOP;
              ・CREATE OR REPLACE PROCEDURE / FUNCTION で名前を付けて保存
            """,
        SqlServerNote = """
            ・T-SQL のストアドプロシージャに当たるのが PL/SQL のプロシージャです。
            ・PRINT に当たるのが DBMS_OUTPUT.PUT_LINE(SET SERVEROUTPUT ON が必要)。
            ・TRY … CATCH に当たるのが EXCEPTION WHEN … THEN 節です。
            ・T-SQL の変数は @ 付きですが、PL/SQL は普通の名前(v_ のような接頭辞を付ける習慣)です。
            """,
        Prepare = "!ENSUREPRODUCTS\nconn app/App#2026@localhost/freepdb1",
        Steps =
        {
            Step("DBMS_OUTPUT の出力を表示するように設定してください。",
                "set serveroutput on",
                c => Ok(c.A.Settings.ServerOutput, "SET SERVEROUTPUT ON を実行してください。"),
                "これで PL/SQL からの出力が、ブロックの実行後に画面に表示されます。"),
            Step("1 から 5 までを表示する無名ブロックを実行してください。",
                """
                begin
                  for i in 1..5 loop
                    dbms_output.put_line('回数: ' || i);
                  end loop;
                end;
                /
                """,
                c => Ok(c.Ran("A", @"^BEGIN .*DBMS_OUTPUT\.PUT_LINE"), "BEGIN … FOR i IN 1..5 LOOP … END LOOP; END; と入力し、最後の行に / を書いてください。"),
                "「PL/SQL procedure successfully completed.」の前に出力が表示されます。ループ変数 i は宣言不要です。"),
            Step("商品数を変数に取り出して表示してください(SELECT … INTO)。",
                """
                declare
                  v_cnt number;
                begin
                  select count(*) into v_cnt from products;
                  dbms_output.put_line('商品数=' || v_cnt);
                end;
                /
                """,
                c => Ok(c.Ran("A", @"SELECT COUNT\(\*\) INTO"), "DECLARE で変数を宣言し、SELECT COUNT(*) INTO v_cnt FROM products; を使ってください。"),
                "SELECT … INTO は必ず 1 行を返す問い合わせで使います。"),
            Step("商品を登録するプロシージャ add_product を作ってください。",
                """
                create or replace procedure add_product(p_name varchar2, p_price number) is
                begin
                  insert into products (name, price) values (p_name, p_price);
                end;
                /
                """,
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Objects.GetValueOrDefault("ADD_PRODUCT") is PlsqlUnit, "CREATE OR REPLACE PROCEDURE add_product … を作成してください(最後に /)。"),
                "「Procedure created.」と表示されます。ソースは USER_SOURCE ビューで確認できます。"),
            Step("プロシージャを実行して、ホチキス(500 円)を登録・確定してください。",
                """
                exec add_product('ホチキス', 500)
                commit;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from app.products where name = 'ホチキス'") ?? 0m) >= 1, "EXEC add_product('ホチキス', 500) の後で COMMIT; してください。"),
                "EXEC は SQL*Plus の省略記法で、BEGIN add_product(…); END; と同じです。"),
            Step("税込価格を返すファンクション tax_in を作り、SQL の中から呼び出してください。",
                """
                create or replace function tax_in(p number) return number is
                begin
                  return round(p * 1.1);
                end;
                /
                select name, price, tax_in(price) tax_in from products;
                """,
                c => Ok(c.Ran("A", @"TAX_IN\("), "CREATE FUNCTION tax_in … を作り、SELECT … tax_in(price) FROM products; を実行してください。"),
                "ファンクションは SELECT の中で組み込み関数と同じように使えます。"),
        }
    };

    static Lesson L10() => new()
    {
        Id = "L10", Title = "実行計画と索引",
        Intro = """
            オプティマイザは SQL をどう実行するか(実行計画)を決めます。
            EXPLAIN PLAN FOR 文 で計画を作り、SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY); で見ます。
              ・TABLE ACCESS FULL … 表を全部読む(全表走査)
              ・INDEX UNIQUE SCAN / INDEX RANGE SCAN … 索引で目的の行を探す
              ・TABLE ACCESS BY INDEX ROWID … 索引で見つけた ROWID で表の行を読む
            SET AUTOTRACE ON にすると、実行結果と一緒に計画と統計(consistent gets = 読んだブロック数など)が出ます。

            ※ このシミュレーターのオプティマイザは学習用の簡易版です。計画の形は代表的なパターンを再現しますが、
              コストや行数の見積りは実機と一致しません。
            """,
        SqlServerNote = """
            ・SQL Server の「推定実行プランの表示」や SET SHOWPLAN_TEXT に当たるのが EXPLAIN PLAN と DBMS_XPLAN です。
            ・SET STATISTICS IO に当たるのが AUTOTRACE の統計(consistent gets / physical reads)です。
            ・Table Scan ≒ TABLE ACCESS FULL、Index Seek ≒ INDEX UNIQUE/RANGE SCAN、Key Lookup ≒ TABLE ACCESS BY INDEX ROWID です。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("名前で社員を探す問い合わせの実行計画を作ってください。",
                "explain plan for select * from scott.emp where ename = 'KING';",
                c => Ok(c.Ran("A", @"^EXPLAIN PLAN FOR"), "EXPLAIN PLAN FOR SELECT * FROM scott.emp WHERE ename = 'KING'; を実行してください。"),
                "「Explained.」と表示されます。まだ計画は表示されていません。"),
            Step("作った実行計画を表示してください。",
                "select * from table(dbms_xplan.display);",
                c => Ok(c.Ran("A", @"DBMS_XPLAN\.DISPLAY"), "SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY); を実行してください。"),
                "ENAME には索引がないので TABLE ACCESS FULL(全表走査)になりました。"),
            Step("社員表のコピーを作り、ENAME 列に索引を作ってください。",
                """
                create table emp_copy as select * from scott.emp;
                create index emp_copy_ename_ix on emp_copy(ename);
                """,
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Indexes.ContainsKey("EMP_COPY_ENAME_IX") == true, "CREATE TABLE emp_copy AS SELECT … と CREATE INDEX emp_copy_ename_ix ON emp_copy(ename); を実行してください。"),
                "CREATE TABLE … AS SELECT(CTAS)はデータごと表を複製します。索引は B-tree 構造で、キーの値と ROWID を並べて持ちます。"),
            Step("コピーした表で同じ検索の実行計画を作り、表示してください。",
                """
                explain plan for select * from emp_copy where ename = 'KING';
                select * from table(dbms_xplan.display);
                """,
                c => Ok(c.Ran("A", @"^EXPLAIN PLAN FOR .*EMP_COPY"), "EXPLAIN PLAN FOR SELECT * FROM emp_copy WHERE ename = 'KING'; の後で DBMS_XPLAN.DISPLAY を実行してください。"),
                "INDEX RANGE SCAN で索引を使い、TABLE ACCESS BY INDEX ROWID BATCHED で行を取り出す計画になりました(一意索引なら UNIQUE SCAN)。"),
            Step("AUTOTRACE で実行結果と統計を一緒に見てください。見終わったら OFF に戻します。",
                """
                set autotrace on
                select ename, sal from emp_copy where ename = 'KING';
                set autotrace off
                """,
                c => Ok(c.RanPlus("A", @"^SET AUTOT(RACE)? ON"), "SET AUTOTRACE ON → SELECT … → SET AUTOTRACE OFF の順に実行してください。"),
                "Statistics の consistent gets はバッファキャッシュから読んだブロック数、physical reads はディスクから読んだブロック数です。2 回目は物理読込みが 0 になります(キャッシュ済み)。"),
        }
    };
}
