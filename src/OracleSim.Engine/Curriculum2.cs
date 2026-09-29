namespace OracleSim.Engine;

public static partial class Curriculum
{
    // =====================================================================
    // コース 3: しくみ
    // =====================================================================
    static Lesson L11() => new()
    {
        Id = "L11", Title = "読み取り一貫性とロック(2 セッション)",
        Intro = """
            このレッスンでは画面の「セッション A」と「セッション B」の 2 つを使います(行頭に B> がある手順は B で実行)。

            Oracle の大原則は「読み取りは書き込みを待たせず、書き込みは読み取りを待たせない」です。
              ・ほかの人が更新中(未コミット)の行を読むと、UNDO に残っている変更前の値を使って
                「問い合わせを始めた時点の、確定済みのデータ」を組み立てて返します(読み取り一貫性)。
              ・同じ行を 2 人が同時に更新しようとすると、後の人は先の人の COMMIT/ROLLBACK まで待ちます
                (行ロック。待機イベントは enq: TX - row lock contention)。
              ・行ロックは行そのものに記録され、ロックの数に上限はありません(ロックのエスカレーションもしません)。
            """,
        SqlServerNote = """
            ・SQL Server の既定(READ COMMITTED・ロックベース)では、更新中の行を読むと待たされます。
              Oracle の動きは SQL Server の READ_COMMITTED_SNAPSHOT(RCSI)に近く、UNDO が tempdb のバージョン・ストアの役割です。
            ・SQL Server の sys.dm_exec_requests.blocking_session_id に当たるのが V$SESSION.BLOCKING_SESSION です。
            ・SQL Server のようなロックのエスカレーション(行→ページ→表)は Oracle にはありません。
            """,
        Prepare = "!ENSUREOPEN\nconn scott/tiger@localhost/freepdb1\nB> conn scott/tiger@localhost/freepdb1",
        Steps =
        {
            Step("セッション A とセッション B を、どちらも SCOTT で FREEPDB1 に接続してください。",
                """
                conn scott/tiger@localhost/freepdb1
                B> conn scott/tiger@localhost/freepdb1
                """,
                c => Ok(UserIs(c.A, "SCOTT") && UserIs(c.B, "SCOTT"), "A と B の両方で CONN scott/tiger@localhost/freepdb1 を実行してください(B は画面右側のセッション B の入力欄)。"),
                "同じユーザーの別々のセッションです。V$SESSION には SID が 2 つ見えます。",
                panel: "SESSIONS"),
            Step("A で SMITH(7369)の給与を 2 倍にしてください。コミットはしません。",
                "update emp set sal = sal * 2 where empno = 7369;",
                c => Ok(c.A.Session.Txn != null && c.Ran("A", @"^UPDATE EMP"), "A で UPDATE emp SET sal = sal * 2 WHERE empno = 7369; を実行し、コミットしないでください。"),
                "A は 7369 の行に行ロック(TX)を持ち、表には TM ロック(モード 3)を持っています。変更前の値は UNDO に保存されました。",
                panel: "SESSIONS"),
            Step("B で同じ行の給与を読んでください。",
                "B> select empno, sal from emp where empno = 7369;",
                c => Ok(c.Ran("B", @"FROM EMP"), "B で SELECT sal FROM emp WHERE empno = 7369; を実行してください。"),
                "B には変更前の値(確定済みの値)が見えます。待たされもしません。A の未コミットの変更は、UNDO から変更前イメージを作って読み飛ばしています(アーキテクチャ・タブの「CR ブロック」イベント)。",
                panel: "ARCH"),
            Step("B で同じ行を更新してください。B は待たされます。",
                "B> update emp set sal = 1000 where empno = 7369;",
                c => Ok(c.B.IsWaiting || c.Ran("B", @"^UPDATE EMP SET SAL = 1000"), "B で UPDATE emp SET sal = 1000 WHERE empno = 7369; を実行してください。"),
                "B は応答が返らず待機状態になりました。「セッションとロック」タブで、B の待機イベント enq: TX - row lock contention とブロッカー(A)を確認してください。",
                panel: "SESSIONS"),
            Step("A でコミットしてください。",
                "commit;",
                c => Ok(c.A.Session.Txn == null && !c.B.IsWaiting, "A で COMMIT; を実行してください。"),
                "A のロックが解放され、待っていた B の UPDATE が自動的に再開して「1 row updated.」と表示されました。"),
            Step("B でコミットし、最終的な給与を確認してください。",
                """
                B> commit;
                B> select empno, sal from emp where empno = 7369;
                """,
                c => Ok(c.B.Session.Txn == null && c.Ran("B", @"^COMMIT"), "B で COMMIT; を実行してください。"),
                "給与は 1000 です。A の 2 倍の結果は、後から確定した B の更新で上書きされました(後勝ち)。上書きを防ぎたいときは SELECT … FOR UPDATE で先にロックを取るなどの設計をします。"),
        }
    };

    static Lesson L12() => new()
    {
        Id = "L12", Title = "REDO・UNDO とチェックポイント",
        Intro = """
            変更の記録には 2 種類あります。
              ・REDO … 変更を「やり直す」ための記録。ログ・バッファに書かれ、COMMIT 時に LGWR がオンライン REDO ログへ書き出します。
                        障害時にはこれを使って変更を再現します。
              ・UNDO … 変更を「取り消す」ための変更前の値。ROLLBACK、読み取り一貫性、フラッシュバックに使います。

            オンライン REDO ログは複数のグループを順番に使い回します(このシステムは 200MB × 3 グループ)。
            1 つがいっぱいになるか ALTER SYSTEM SWITCH LOGFILE で「ログ・スイッチ」が起き、次のグループへ移ります。
            ログ・スイッチはチェックポイントを誘発し、DBWn がダーティ・バッファをデータファイルへ書き出します。
            書き出しが終わるまでそのグループは ACTIVE(クラッシュ時に必要)、終わると INACTIVE(再利用可)になります。
            """,
        SqlServerNote = """
            ・SQL Server のトランザクション・ログ 1 本に、REDO と UNDO の両方の役割があります。Oracle は REDO ログと UNDO 表領域に分かれています。
            ・オンライン REDO ログの循環利用は、SQL Server の VLF(仮想ログファイル)の再利用に近い考え方です。
            ・CHECKPOINT 文はどちらにもあり、役割(ダーティ・ページの書き出し)も同じです。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba",
        Steps =
        {
            Step("オンライン REDO ロググループの状態を見てください。",
                "select group#, sequence#, bytes/1024/1024 mb, status, archived from v$log;",
                c => Ok(c.Ran("A", @"FROM V\$LOG\b"), "SELECT group#, sequence#, status FROM v$log; を実行してください。"),
                "STATUS が CURRENT のグループに今の REDO が書かれています。",
                panel: "ARCH"),
            Step("ログ・スイッチを起こしてください(CDB$ROOT で実行)。",
                "alter system switch logfile;",
                c => Ok(c.Ran("A", @"SWITCH LOGFILE"), "CDB$ROOT で ALTER SYSTEM SWITCH LOGFILE; を実行してください(PDB 内だと ORA-65040)。"),
                "次のグループが CURRENT になり、順序番号(SEQUENCE#)が 1 つ増えました。アラートログにも「Thread 1 advanced to log sequence …」と記録されます。",
                panel: "ARCH"),
            Step("もう一度 V$LOG を見て、状態の変化を確認してください。",
                "select group#, sequence#, status from v$log;",
                c => Ok(c.A.History.Count(h => h.Ok && h.Sql.ToUpperInvariant().Contains("V$LOG")) >= 2, "もう一度 V$LOG を問い合わせてください。"),
                "直前まで CURRENT だったグループは、スイッチ時のチェックポイントが済んで INACTIVE になっています(このシミュレーターはチェックポイントを即時に完了させます)。"),
            Step("B で SCOTT として接続し、全社員の給与を更新してください(コミットしない)。",
                """
                B> conn scott/tiger@localhost/freepdb1
                B> update emp set sal = sal + 1;
                """,
                c => Ok(c.B.Session.Txn != null, "B で CONN scott/tiger@localhost/freepdb1 → UPDATE emp SET sal = sal + 1; を実行してください。"),
                "14 行ぶんの変更前の値が UNDO に記録されました。",
                panel: "SESSIONS"),
            Step("A で実行中のトランザクションと UNDO 使用量を見てください。",
                "select xidusn, xidslot, xidsqn, status, used_ublk, used_urec from v$transaction;",
                c => Ok(c.Ran("A", @"V\$TRANSACTION"), "SELECT … FROM v$transaction; を実行してください。"),
                "USED_UREC は UNDO レコードの数(更新した行の数に対応)、USED_UBLK は使った UNDO ブロック数です。XID(XIDUSN.XIDSLOT.XIDSQN)がトランザクション ID です。"),
            Step("B の変更をロールバックしてください。",
                "B> rollback;",
                c => Ok(c.B.Session.Txn == null && c.Ran("B", @"^ROLLBACK"), "B で ROLLBACK; を実行してください。"),
                "UNDO の変更前の値でブロックが元に戻されました。ロールバックも REDO を生成します(“元に戻す”という変更の記録)。"),
        }
    };

    static Lesson L13() => new()
    {
        Id = "L13", Title = "インスタンス障害と自動リカバリ",
        Intro = """
            停電やプロセスの強制終了でインスタンスが落ちると、メモリ上の変更(ダーティ・バッファ)は失われます。
            それでもコミット済みのデータは失われません。COMMIT の時点で REDO がディスクに書かれているからです。

            次に起動すると SMON が自動で「インスタンス・リカバリ」を行います。
              ① ロールフォワード … オンライン REDO ログを読み、最後のチェックポイント以降の変更を再現する
              ② ロールバック     … 落ちた時点で未コミットだったトランザクションを UNDO で取り消す
            管理者が何もしなくても、コミット済みは残り、未コミットは消えた状態で OPEN します。
            """,
        SqlServerNote = """
            ・SQL Server の起動時の「クラッシュ回復(Analysis/Redo/Undo)」と同じ考え方です。
            ・Oracle ではこれを SMON プロセスが行い、アラートログに Beginning crash recovery … と記録されます。
            ・高速化の目安は FAST_START_MTTR_TARGET(SQL Server の recovery interval に相当)です。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba\nB> conn scott/tiger@localhost/freepdb1",
        Steps =
        {
            Step("B で部門 50 を追加してコミットし、続けて部門 40 の所在地を変更してください(こちらはコミットしない)。",
                """
                B> conn scott/tiger@localhost/freepdb1
                B> insert into dept values (50, 'COMMITTED', 'OSAKA');
                B> commit;
                B> update dept set loc = 'SENDAI' where deptno = 40;
                """,
                c => Ok(c.B.Session.Txn != null && Convert.ToDecimal(c.Probe("select count(*) from scott.dept where deptno = 50") ?? 0m) == 1, "B で INSERT → COMMIT → UPDATE(コミットしない)の順に実行してください。"),
                "部門 50 はコミット済み、部門 40 の変更は未コミットです。",
                panel: "SESSIONS"),
            Step("インスタンス障害を発生させてください(画面の「障害を発生させる」→「インスタンス障害」、または模範解答の実行)。",
                "!CRASH",
                c => Ok(c.Server.State == InstanceState.Shutdown || c.Server.AlertLog.Any(a => a.Text.Contains("crash recovery")), "「障害を発生させる」メニューからインスタンス障害を起こしてください。"),
                "インスタンスが突然停止しました。チェックポイントもロールバックもしていません。A も B も切断されています。",
                panel: "ARCH"),
            Step("SYSDBA で接続し直してインスタンスを起動してください。",
                """
                conn / as sysdba
                startup
                """,
                c => Ok(c.Server.State == InstanceState.Open, "CONN / AS SYSDBA → STARTUP を実行してください。"),
                "「Connected to an idle instance.」の後に STARTUP しました。見た目は普通の起動ですが、裏で SMON がインスタンス・リカバリを行いました。",
                panel: "ARCH"),
            Step("アラートログでクラッシュ・リカバリの記録を探してください。",
                "select message_text from v$diag_alert_ext where message_text like '%crash recovery%';",
                c => Ok(c.Ran("A", @"V\$DIAG_ALERT_EXT"), "SELECT message_text FROM v$diag_alert_ext WHERE message_text LIKE '%crash recovery%'; を実行してください。"),
                "「Beginning crash recovery of 1 threads」「Completed crash recovery at …」が見つかります。右の「アラートログ」タブでも全文を読めます。",
                panel: "ALERT"),
            Step("FREEPDB1 に切り替えて、部門 40 と 50 の状態を確認してください。",
                """
                alter session set container = freepdb1;
                select deptno, dname, loc from scott.dept where deptno in (40, 50);
                """,
                c => Ok(c.Ran("A", @"FROM SCOTT\.DEPT"), "SELECT … FROM scott.dept WHERE deptno IN (40, 50); を実行してください。"),
                "コミット済みの部門 50 は残り、未コミットだった部門 40 の変更(SENDAI)は取り消されて BOSTON のままです。これがインスタンス・リカバリの結果です。"),
        }
    };

    // =====================================================================
    // コース 4: バックアップとリカバリ
    // =====================================================================
    static Lesson L14() => new()
    {
        Id = "L14", Title = "ARCHIVELOG モードにする",
        Intro = """
            既定の NOARCHIVELOG モードでは、オンライン REDO ログは上書きされて消えていきます。
            この場合、バックアップはデータベースを止めて(MOUNT 状態で)取るしかなく、
            障害時にはバックアップを取った時点までしか戻せません。

            ARCHIVELOG モードにすると、ログ・スイッチのたびに ARCn プロセスが REDO ログを「アーカイブ・ログ」として保存します。
              ・データベースを止めずにバックアップできる(オンライン・バックアップ)
              ・バックアップ＋アーカイブ・ログ＋オンライン REDO ログで、障害直前まで完全に戻せる
            本番のデータベースでは ARCHIVELOG モードが事実上の必須です。切り替えは MOUNT 状態で行います。
            """,
        SqlServerNote = """
            ・NOARCHIVELOG は SQL Server の「単純(SIMPLE)復旧モデル」、ARCHIVELOG は「完全(FULL)復旧モデル」に相当します。
            ・アーカイブ・ログは、SQL Server のトランザクション・ログ・バックアップの役割を自動で果たします。
            """,
        Prepare = "!ENSUREOPEN\nconn / as sysdba",
        Steps =
        {
            Step("今のログ・モードを確認してください。",
                "archive log list",
                c => Ok(c.RanPlus("A", @"^ARCHIVE LOG LIST"), "ARCHIVE LOG LIST を実行してください。"),
                "Database log mode が No Archive Mode(未設定)です。Archive destination は、切り替えたときの保存先です。"),
            Step("データベースを正常停止してください。",
                "shutdown immediate",
                c => Ok(c.Server.State == InstanceState.Shutdown || c.Server.ArchiveLogMode, "SHUTDOWN IMMEDIATE を実行してください。"),
                "ARCHIVELOG への切り替えはデータファイルを閉じた状態(MOUNT)で行います。",
                panel: "ARCH"),
            Step("MOUNT 状態で起動してください。",
                "startup mount",
                c => Ok(c.Server.State == InstanceState.Mount || c.Server.ArchiveLogMode, "STARTUP MOUNT を実行してください。"),
                "制御ファイルは開いているが、データファイルは閉じている状態です。"),
            Step("ARCHIVELOG モードに切り替えてください。",
                "alter database archivelog;",
                c => Ok(c.Server.ArchiveLogMode, "ALTER DATABASE ARCHIVELOG; を実行してください。"),
                "制御ファイルにログ・モードが記録されました。OPEN 中に実行すると ORA-01126 になります。"),
            Step("データベースをオープンしてください。",
                "alter database open;",
                c => Ok(c.Server.State == InstanceState.Open && c.Server.ArchiveLogMode, "ALTER DATABASE OPEN; を実行してください。"),
                "ARC0 プロセスが動き出しました(「アーキテクチャ」タブ)。",
                panel: "ARCH"),
            Step("ログ・スイッチを起こし、アーカイブ・ログができたことを確認してください。",
                """
                alter system switch logfile;
                select sequence#, name from v$archived_log;
                """,
                c => Ok(c.Server.ArchivedLogs.Count > 0 && c.Ran("A", @"V\$ARCHIVED_LOG"), "ALTER SYSTEM SWITCH LOGFILE; の後で V$ARCHIVED_LOG を問い合わせてください。"),
                "…/dbs/arch1_<順序番号>_<リセットログ ID>.dbf というファイルが作られました。高速リカバリ領域(DB_RECOVERY_FILE_DEST)を設定すると、そちらに自動で整理して保存されます。"),
        }
    };

    static Lesson L15() => new()
    {
        Id = "L15", Title = "RMAN でバックアップする",
        Intro = """
            RMAN(Recovery Manager)は Oracle 標準のバックアップ・リカバリ・ツールです。
            データファイルをブロック単位で読み、使っているブロックだけを「バックアップ・ピース」にまとめます。
            何をいつバックアップしたかは制御ファイルに記録されるので、RESTORE では必要なピースを自動で選んでくれます。

            画面の「RMAN」タブで操作します(模範解答では行頭の RMAN> が目印)。
              BACKUP DATABASE PLUS ARCHIVELOG … データファイル全部＋アーカイブ・ログ
              LIST BACKUP SUMMARY … バックアップの一覧
              REPORT SCHEMA … データファイルの一覧
            制御ファイルと SPFILE は「自動バックアップ」(既定で ON)で毎回一緒に取られます。
            """,
        SqlServerNote = """
            ・BACKUP DATABASE PLUS ARCHIVELOG は、SQL Server の完全バックアップ＋ログ・バックアップをまとめて行うイメージです。
            ・msdb のバックアップ履歴に当たるのが、制御ファイル内の RMAN リポジトリ(LIST BACKUP で見る)です。
            ・26ai では Data Recovery Advisor(LIST FAILURE など)が廃止されました。障害の特定は V$RECOVER_FILE などで行います。
            """,
        Prepare = "!ENSUREARCHIVELOG\nconn / as sysdba",
        Steps =
        {
            Step("RMAN の構成を表示してください。",
                "RMAN> show all;",
                c => Ok(c.RanRman(@"^SHOW ALL"), "RMAN タブで SHOW ALL; を実行してください。"),
                "CONTROLFILE AUTOBACKUP ON(既定)、保存方針は冗長性 1(最新 1 世代を残す)などが分かります。",
                panel: "RMAN"),
            Step("データベース全体とアーカイブ・ログをバックアップしてください。",
                "RMAN> backup database plus archivelog;",
                c => Ok(c.Server.Rman.Backups.Any(b => b.Kind == "DATAFILE") && c.Server.Rman.Backups.Any(b => b.Kind == "ARCHIVELOG"), "BACKUP DATABASE PLUS ARCHIVELOG; を実行してください(ARCHIVELOG モードである必要があります)。"),
                "①まずアーカイブ・ログ、②CDB$ROOT・FREEPDB1・PDB$SEED のデータファイル(コンテナごとに 1 セット)、③最後のアーカイブ・ログ、④制御ファイルの自動バックアップ、の順に取得されました。データベースは OPEN のままです(オンライン・バックアップ)。",
                panel: "RMAN"),
            Step("バックアップの一覧を表示してください。",
                "RMAN> list backup summary;",
                c => Ok(c.RanRman(@"^LIST BACKUP"), "LIST BACKUP SUMMARY; を実行してください。"),
                "TY=B(バックアップ・セット)、LV=F(フル)/A(アーカイブ・ログ)です。LIST BACKUP OF DATAFILE 19 で特定ファイルの詳細も見られます。",
                panel: "RMAN"),
            Step("データベースを構成するファイルの一覧を表示してください。",
                "RMAN> report schema;",
                c => Ok(c.RanRman(@"^REPORT SCHEMA"), "REPORT SCHEMA; を実行してください。"),
                "FREEPDB1:USERS の users01.dbf がファイル番号 19 です。次のレッスンでこのファイルを壊します。",
                panel: "RMAN"),
            Step("26ai で廃止された Data Recovery Advisor のコマンドを試してください(エラーになるのが正解です)。",
                "RMAN> list failure;",
                c => Ok(c.Rman.History.Any(h => h.Command.ToUpperInvariant().Contains("LIST FAILURE")), "LIST FAILURE; を実行してください。"),
                "RMAN-01009 の構文エラーになります。19c までの手順書にある LIST FAILURE → ADVISE FAILURE → REPAIR FAILURE は、26ai では使えません。",
                panel: "RMAN"),
        }
    };

    static Lesson L16() => new()
    {
        Id = "L16", Title = "データファイル障害から復旧する",
        Intro = """
            ディスク障害や誤削除でデータファイルが失われた(メディア障害)ときは、次の流れで直します。
              ① 障害ファイルを特定する(エラーの ORA-01110 に書かれたファイル番号、V$RECOVER_FILE)
              ② そのファイルを OFFLINE にする(PDB のファイルは、その PDB に入ってから)
              ③ RESTORE … バックアップからファイルを書き戻す(中身はバックアップ時点)
              ④ RECOVER … アーカイブ・ログとオンライン REDO ログを適用して、最新の状態まで進める
              ⑤ ONLINE に戻す
            ARCHIVELOG モードでバックアップ以降の REDO がそろっていれば、コミット済みのデータは 1 件も失われません(完全リカバリ)。
            """,
        SqlServerNote = """
            ・SQL Server の「完全バックアップをリストア(NORECOVERY)→ ログを順にリストア → RECOVERY」に相当する流れを、RMAN の RESTORE と RECOVER の 2 コマンドで行います。
            ・Oracle はファイル単位で復旧でき、ほかの表領域・PDB は動かしたまま直せます。
            """,
        Prepare = "!ENSUREARCHIVELOG\n!ENSUREBACKUP\nconn / as sysdba",
        Steps =
        {
            Step("バックアップの後の変更として、SCOTT で部門 60 を追加・コミットしてください。",
                """
                conn scott/tiger@localhost/freepdb1
                insert into dept values (60, 'AFTER BACKUP', 'KOBE');
                commit;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from scott.dept where deptno = 60") ?? 0m) == 1, "SCOTT で INSERT INTO dept VALUES (60, 'AFTER BACKUP', 'KOBE'); と COMMIT; を実行してください。"),
                "この行はバックアップには入っていません。REDO(オンライン/アーカイブ・ログ)にだけ記録されています。"),
            Step("障害を発生させてください: FREEPDB1 の users01.dbf(ファイル 19)を消失させます。",
                "!DATAFILE 19",
                c => Ok(c.Server.Datafiles.Any(d => d.FileNo == 19 && (!d.Exists || d.NeedsRecovery || d.Status == "OFFLINE")) || c.RanRman(@"^RESTORE"), "「障害を発生させる」→「データファイル消失」でファイル 19 を選んでください。"),
                "OS 上からファイルが消えました。インスタンスはまだ動いています。",
                panel: "ARCH"),
            Step("SCOTT の DEPT 表を読んで、エラーを確認してください。",
                "select * from dept;",
                c => Ok(c.Failed("A", 1116) || c.Failed("A", 376), "SELECT * FROM dept; を実行して ORA-01116 を確認してください。"),
                "ORA-01116 と ORA-01110: data file 19 … が出ました。どのファイルが壊れたかはこのメッセージで分かります。"),
            Step("SYSDBA で FREEPDB1 に入り、ファイル 19 を OFFLINE にしてください。",
                """
                conn / as sysdba
                alter session set container = freepdb1;
                alter database datafile 19 offline;
                """,
                c => Ok(c.Server.Datafiles.Any(d => d.FileNo == 19 && d.Status == "OFFLINE"), "CONN / AS SYSDBA → ALTER SESSION SET CONTAINER = FREEPDB1; → ALTER DATABASE DATAFILE 19 OFFLINE; を実行してください。"),
                "OFFLINE にしないと、RMAN のリストアは ORA-19573(使用中)で失敗します。ルートから ALTER PLUGGABLE DATABASE … DATAFILE 19 OFFLINE とすると ORA-65046 になる点にも注意(PDB 内で実行します)。"),
            Step("RMAN でファイル 19 をリストアしてください。",
                "RMAN> restore datafile 19;",
                c => Ok(c.Server.Datafiles.Any(d => d.FileNo == 19 && d.Exists) && c.RanRman(@"^RESTORE"), "RMAN タブで RESTORE DATAFILE 19; を実行してください。"),
                "バックアップ・ピースからファイルが書き戻されました。ただし中身はバックアップ時点なので、部門 60 はまだありません。",
                panel: "RMAN"),
            Step("RMAN でファイル 19 をリカバリしてください。",
                "RMAN> recover datafile 19;",
                c => Ok(c.Server.Datafiles.Any(d => d.FileNo == 19 && !d.NeedsRecovery) && c.RanRman(@"^RECOVER"), "RECOVER DATAFILE 19; を実行してください。"),
                "アーカイブ・ログとオンライン REDO ログが適用され、ファイルが最新の SCN まで進みました(media recovery complete)。",
                panel: "RMAN"),
            Step("ファイル 19 を ONLINE に戻し、部門 60 が残っていることを確認してください。",
                """
                alter database datafile 19 online;
                select deptno, dname, loc from scott.dept order by deptno;
                """,
                c => Ok(c.Server.Datafiles.Any(d => d.FileNo == 19 && d.Status == "ONLINE" && d.Exists && !d.NeedsRecovery) && c.Ran("A", @"FROM SCOTT\.DEPT"), "ALTER DATABASE DATAFILE 19 ONLINE; の後で SCOTT.DEPT を確認してください。"),
                "バックアップより後に追加した部門 60 も戻っています。これが「完全リカバリ」です。NOARCHIVELOG モードだと、上書きされた REDO が無いためここまで戻せません。"),
        }
    };

    static Lesson L17() => new()
    {
        Id = "L17", Title = "フラッシュバックで誤操作を戻す",
        Intro = """
            人為的なミス(誤った DELETE や DROP)は、バックアップからのリストアより速い「フラッシュバック」で戻せます。
              ・ごみ箱(RECYCLEBIN)… DROP TABLE した表はすぐには消えず BIN$… という名前でごみ箱へ移る。
                                      FLASHBACK TABLE 表 TO BEFORE DROP で復元。
              ・フラッシュバック問合せ … SELECT … AS OF SCN n / AS OF TIMESTAMP で過去の内容を読む(UNDO を使う)
              ・FLASHBACK TABLE … TO SCN n … 表全体を過去の状態に戻す(事前に ENABLE ROW MOVEMENT が必要)
            SCN(System Change Number)は、データベース全体で増え続ける“時刻”のような番号です。
            なお、SYS ユーザーの表や SYSTEM 表領域の表はごみ箱に入りません。
            """,
        SqlServerNote = """
            ・SQL Server に DROP したテーブルのごみ箱はありません(復旧はバックアップから)。
            ・AS OF による過去データの参照は、SQL Server のテンポラル・テーブル(FOR SYSTEM_TIME AS OF)に似ていますが、Oracle は通常の表でも UNDO が残っている範囲で使えます。
            """,
        Prepare = "!ENSUREOPEN\nconn scott/tiger@localhost/freepdb1",
        Steps =
        {
            Step("SCOTT でメモ表を作り、1 件登録してください。",
                """
                conn scott/tiger@localhost/freepdb1
                create table memo (id number primary key, txt varchar2(50));
                insert into memo values (1, '大事なメモ');
                commit;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from scott.memo") ?? 0m) >= 1, "SCOTT で CREATE TABLE memo … と INSERT、COMMIT を実行してください。"),
                "準備ができました。"),
            Step("誤ってメモ表を DROP し、ごみ箱を確認してください。",
                """
                drop table memo;
                select object_name, original_name, type from recyclebin;
                """,
                c => Ok(c.Ran("A", @"FROM RECYCLEBIN"), "DROP TABLE memo; の後で SELECT … FROM recyclebin; を実行してください。"),
                "MEMO は BIN$… という名前でごみ箱に入っています。領域もまだ解放されていません。PURGE を付けて DROP するとごみ箱を経由しません。"),
            Step("メモ表を DROP 前に戻してください。",
                "flashback table memo to before drop;",
                c => Ok(c.Probe("select count(*) from scott.memo") != null, "FLASHBACK TABLE memo TO BEFORE DROP; を実行してください。"),
                "表とデータが戻りました。ただし主キーの索引名は BIN$… のまま戻ります(USER_INDEXES で確認できます)。"),
            Step("現在の SCN を記録してください。",
                "select dbms_flashback.get_system_change_number scn from dual;",
                c => Ok(c.Ran("A", @"GET_SYSTEM_CHANGE_NUMBER"), "SELECT DBMS_FLASHBACK.GET_SYSTEM_CHANGE_NUMBER scn FROM dual; を実行してください。"),
                "表示された数値を控えておきます(模範解答では自動で {SCN} に入ります)。V$DATABASE.CURRENT_SCN でも見られます。"),
            Step("メモを全件削除してコミットし、控えた SCN の時点のデータを読んでください。",
                """
                delete from memo;
                commit;
                select * from memo as of scn {SCN};
                """,
                c => Ok(c.Ran("A", @"AS OF SCN"), "DELETE → COMMIT の後、SELECT * FROM memo AS OF SCN 控えた番号; を実行してください。"),
                "コミット済みの削除の前のデータが読めました。UNDO に変更前の値が残っている間(UNDO_RETENTION の目安 900 秒)は過去を読めます。"),
            Step("行の移動を許可してから、メモ表全体を控えた SCN の状態に戻してください。",
                """
                alter table memo enable row movement;
                flashback table memo to scn {SCN};
                select * from memo;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from scott.memo") ?? 0m) >= 1, "ALTER TABLE memo ENABLE ROW MOVEMENT; → FLASHBACK TABLE memo TO SCN 控えた番号; を実行してください。"),
                "削除した行が戻りました。FLASHBACK TABLE は内部で DML を実行してコミットします。ROW MOVEMENT を許可しないと ORA-08189 になります。"),
        }
    };

    // =====================================================================
    // コース 5: 26ai の新機能
    // =====================================================================
    static Lesson L18() => new()
    {
        Id = "L18", Title = "AI Vector Search(ベクトル検索)",
        Intro = """
            文章や画像を AI モデルで「ベクトル(数値の並び)」に変換すると、意味の近さをベクトル同士の距離で測れます。
            23ai から VECTOR 型と、類似検索の SQL が標準で使えます。
              ・VECTOR(次元数, 形式) … 例 VECTOR(8, FLOAT32)
              ・VECTOR_EMBEDDING(モデル USING 文字列 AS data) … DB 内の埋め込みモデルでベクトル化
              ・VECTOR_DISTANCE(v1, v2, COSINE) … 距離(小さいほど似ている)
              ・ORDER BY 距離 FETCH FIRST n ROWS ONLY … 近い順に n 件(完全検索)
              ・ベクトル索引(HNSW / IVF)と FETCH APPROX … 近似検索で高速化

            ※ このシミュレーターの埋め込みモデル DEMO_MODEL は学習用の簡易モデルです。
              実機では ONNX 形式のモデル(例: all-MiniLM-L12-v2、384 次元)を DBMS_VECTOR.LOAD_ONNX_MODEL で読み込みます。
              DEMO_MODEL は「動物・果物・乗り物・データベース・天気・食べ物・スポーツ・感情」の 8 つの軸で単語を数える 8 次元モデルです。
            """,
        SqlServerNote = """
            ・SQL Server 2025 の vector データ型と VECTOR_DISTANCE 関数に相当する機能です(Oracle は 23ai から)。
            ・Oracle は DB 内で埋め込みモデルを動かせる(VECTOR_EMBEDDING)点と、HNSW 索引を SGA のベクトル・プールに持つ点が特徴です。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("文章とベクトルを入れる表 docs を作ってください(8 次元、FLOAT32)。",
                "create table docs (id number, txt varchar2(200), emb vector(8, float32));",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Objects.GetValueOrDefault("DOCS") is Table t && t.Columns.Any(x => x.Type.Kind == TypeKind.Vector), "CREATE TABLE docs (id NUMBER, txt VARCHAR2(200), emb VECTOR(8, FLOAT32)); を app で実行してください。"),
                "DESC docs で EMB 列が VECTOR(8, FLOAT32, DENSE) と表示されます。"),
            Step("5 件の文章を、ベクトル化しながら登録してコミットしてください。",
                """
                insert into docs values (1, 'かわいい子犬の写真', vector_embedding(demo_model using 'かわいい子犬の写真' as data));
                insert into docs values (2, 'りんごとバナナのスムージー', vector_embedding(demo_model using 'りんごとバナナのスムージー' as data));
                insert into docs values (3, '電車と自動車の比較', vector_embedding(demo_model using '電車と自動車の比較' as data));
                insert into docs values (4, '猫はかわいいペット', vector_embedding(demo_model using '猫はかわいいペット' as data));
                insert into docs values (5, 'Oracle データベースの索引', vector_embedding(demo_model using 'Oracle データベースの索引' as data));
                commit;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from app.docs") ?? 0m) >= 5, "VECTOR_EMBEDDING を使って 5 件 INSERT し、COMMIT してください。"),
                "SELECT id, emb FROM docs; で、[4.47E-001,…] のような 8 個の数値が入ったことを確認できます。"),
            Step("「犬と猫」に意味が近い順に上位 3 件を検索してください。",
                """
                column txt format a30
                select id, txt, round(to_number(vector_distance(emb, vector_embedding(demo_model using '犬と猫' as data), cosine)), 4) dist from docs order by dist fetch first 3 rows only;
                """,
                c => Ok(c.Ran("A", @"VECTOR_DISTANCE") && c.Ran("A", @"FETCH FIRST"), "VECTOR_DISTANCE(… , COSINE) で並べ、FETCH FIRST 3 ROWS ONLY で絞ってください。"),
                "子犬と猫の文章が上位に来ます。キーワードが一致しなくても「動物」という意味が近いものを見つけられるのがベクトル検索です。VECTOR_DISTANCE の戻り値は BINARY_DOUBLE なので、そのままだと SQL*Plus は 1.06E-001 のような指数表記で表示します(TO_NUMBER で NUMBER に変換すると .1056 のように読めます。SQL*Plus は 1 未満の数の先頭の 0 を省略します)。COLUMN txt FORMAT a30 は SQL*Plus で列幅を 30 文字にする指定です。"),
            Step("HNSW のベクトル索引を作ってみてください(Free の既定の設定では失敗します)。",
                "create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;",
                c => Ok(c.Failed("A", 51962) || c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Indexes.Values.Any(i => i.IndexType == "VECTOR") == true, "CREATE VECTOR INDEX docs_hnsw ON docs(emb) ORGANIZATION INMEMORY NEIGHBOR GRAPH DISTANCE COSINE WITH TARGET ACCURACY 95; を実行してください。"),
                "ORA-51962(ベクトル・メモリ領域に空きがない)になりました。HNSW(階層型ナビゲーション可能スモールワールド)索引はメモリ上のグラフで、SGA の中のベクトル・プールに置かれます。Free の既定では VECTOR_MEMORY_SIZE が 0 なので置き場所がありません(実機 26ai Free 23.26.3 で同じ結果になることを確認済み)。"),
            Step("SYSDBA で VECTOR_MEMORY_SIZE を 256MB にして(SPFILE に保存)、インスタンスを再起動してください。",
                """
                conn / as sysdba
                alter system set vector_memory_size = 256M scope=spfile;
                shutdown immediate
                startup
                """,
                c => Ok(c.Server.VectorMemory > 0 && c.Server.State == InstanceState.Open, "CONN / AS SYSDBA → ALTER SYSTEM SET vector_memory_size = 256M SCOPE=SPFILE; → SHUTDOWN IMMEDIATE → STARTUP の順に実行してください。"),
                "起動メッセージに「Vector Memory Area 268435456 bytes」が加わり、その分 Database Buffers などが減りました。OPEN 中に SCOPE=BOTH で 0 から増やそうとすると ORA-51950 になります(試してみても構いません)。IVF 索引(ORGANIZATION NEIGHBOR PARTITIONS)ならベクトル・プールは不要です。",
                panel: "ARCH"),
            Step("app で接続し直して、HNSW のベクトル索引を作ってください。",
                """
                conn app/App#2026@localhost/freepdb1
                create vector index docs_hnsw on docs(emb) organization inmemory neighbor graph distance cosine with target accuracy 95;
                """,
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Indexes.Values.Any(i => i.IndexType == "VECTOR") == true, "CONN app/… の後で CREATE VECTOR INDEX … を実行してください。"),
                "「Index created.」になりました。V$VECTOR_MEMORY_POOL でベクトル・プールの使用量を確認できます(SYSDBA で)。"),
            Step("近似検索(FETCH APPROX)の実行計画を確認してください。",
                """
                set linesize 150
                explain plan for select id from docs order by vector_distance(emb, to_vector('[1,0,0,0,0,0,0,0]'), cosine) fetch approx first 3 rows only;
                select * from table(dbms_xplan.display);
                """,
                c => Ok(c.Ran("A", @"FETCH APPROX"), "EXPLAIN PLAN FOR … FETCH APPROX FIRST 3 ROWS ONLY; の後で DBMS_XPLAN.DISPLAY を実行してください。"),
                "VECTOR INDEX HNSW SCAN → TABLE ACCESS BY INDEX ROWID → SORT ORDER BY STOPKEY の計画になります(実機と同じ形)。APPROX を付けると、目標精度の範囲で近似的に(速く)上位を探します。"),
        }
    };

    static Lesson L19() => new()
    {
        Id = "L19", Title = "JSON とデュアリティ・ビュー",
        Intro = """
            21c 以降、JSON 専用のデータ型 JSON があり、23ai からは「JSON リレーショナル・デュアリティ・ビュー」が加わりました。
              ・JSON 型の列はドット記法(表別名.列.キー)や JSON_VALUE で中身を取り出せる
              ・デュアリティ・ビューは、普通の表(正規化されたリレーショナル表)を JSON 文書として読み書きできるビュー。
                アプリは JSON 文書 1 つを読み書きし、DB 側は表(DEPT と EMP)に分けて整合性を保って保存する
            """,
        SqlServerNote = """
            ・SQL Server の FOR JSON / OPENJSON に近いことを、デュアリティ・ビューは「ビューへの INSERT/UPDATE」で双方向に行えます。
            ・SQL Server 2025 の json 型に当たるのが Oracle の JSON 型です。
            """,
        Prepare = "!ENSUREOPEN\nconn scott/tiger@localhost/freepdb1",
        Steps =
        {
            Step("SCOTT で JSON 列を持つ表を作り、1 件登録してください。",
                """
                conn scott/tiger@localhost/freepdb1
                create table events (id number, doc json);
                insert into events values (1, '{"type":"login","user":"taro","tags":["web","pc"]}');
                commit;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from scott.events") ?? 0m) >= 1, "SCOTT で CREATE TABLE events (id NUMBER, doc JSON); と INSERT、COMMIT を実行してください。"),
                "JSON 型は内部で OSON というバイナリ形式で保存され、文法チェックも行われます(壊れた JSON は ORA-40441)。"),
            Step("ドット記法と JSON_VALUE で中身を取り出してください。",
                "select e.doc.type, e.doc.user, json_value(doc, '$.tags[0]') first_tag from events e;",
                c => Ok(c.Ran("A", @"FROM EVENTS"), "SELECT e.doc.type … FROM events e; を実行してください(ドット記法には表別名が必要)。"),
                "type=login、user=taro、最初のタグ=web が取り出せました。"),
            Step("部門と社員を 1 つの JSON 文書として扱うデュアリティ・ビュー dept_dv を作ってください。",
                """
                create json relational duality view dept_dv as
                select json {'_id' : d.deptno, 'name' : d.dname, 'loc' : d.loc,
                             'emps' : [select json {'empno' : e.empno, 'ename' : e.ename, 'job' : e.job}
                                       from emp e with insert update delete where e.deptno = d.deptno]}
                from dept d with insert update delete;
                """,
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("SCOTT")?.Objects.GetValueOrDefault("DEPT_DV") is View v && v.IsDuality, "CREATE JSON RELATIONAL DUALITY VIEW dept_dv AS … を実行してください。"),
                "_id が文書のキー(DEPT の主キー)です。WITH INSERT UPDATE DELETE で、ビュー経由の更新を許可しています。"),
            Step("デュアリティ・ビューを読んでください。",
                "select data from dept_dv where json_value(data, '$._id') = 10;",
                c => Ok(c.Ran("A", @"FROM DEPT_DV"), "SELECT data FROM dept_dv …; を実行してください。"),
                "部門 10 の文書の中に、社員の配列(CLARK・KING・MILLER)が入っています。_metadata の etag は楽観ロックに使われます。"),
            Step("JSON 文書をビューに挿入して、表に分かれて保存されることを確認してください。",
                """
                insert into dept_dv values ('{"_id":70,"name":"DV-TEAM","loc":"FUKUOKA","emps":[{"empno":9100,"ename":"JSONMAN","job":"CLERK"}]}');
                commit;
                select deptno, dname from dept where deptno = 70;
                select empno, ename, deptno from emp where empno = 9100;
                """,
                c => Ok(Convert.ToDecimal(c.Probe("select count(*) from scott.emp where empno = 9100") ?? 0m) == 1, "INSERT INTO dept_dv VALUES ('{…}'); と COMMIT; を実行し、DEPT と EMP を確認してください。"),
                "1 つの JSON 文書が DEPT に 1 行、EMP に 1 行として保存されました(DEPTNO=70 も自動で設定)。リレーショナルの正規化と、文書の扱いやすさを両立できます。"),
        }
    };

    static Lesson L20() => new()
    {
        Id = "L20", Title = "SQL ドメインとアノテーション",
        Intro = """
            23ai では、列の意味をデータベースに持たせる仕組みが増えました。
              ・SQL ドメイン … 「メールアドレス」のような型＋CHECK 制約＋表示方法をひとまとめにして名前を付け、列に使い回す
              ・アノテーション … 表や列に「説明」「個人情報か」などの自由なメタデータを付け、USER_ANNOTATIONS_USAGE で検索できる
              ・表値コンストラクタ … VALUES (…), (…) を表のように FROM 句で使える
            """,
        SqlServerNote = """
            ・SQL Server の別名データ型(CREATE TYPE … FROM varchar(100))に近いですが、ドメインは CHECK 制約や既定値も一緒に持てます。
            ・アノテーションは SQL Server の拡張プロパティ(sp_addextendedproperty)に相当し、DDL の中で直接書けます。
            """,
        Prepare = ConnApp,
        Steps =
        {
            Step("メールアドレスのドメイン email_d を作ってください(@ を 1 つ含むこと)。",
                "create domain email_d as varchar2(100) constraint email_chk check (regexp_like(value, '^[^@]+@[^@]+$')) annotations (description 'メールアドレス');",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Objects.GetValueOrDefault("EMAIL_D") is Domain, "CREATE DOMAIN email_d AS VARCHAR2(100) … を app で実行してください。"),
                "VALUE はこのドメインを使う列の値を表します。"),
            Step("ドメインを使った列を持つ会員表を作ってください。列には「個人情報」のアノテーションを付けます。",
                "create table members (id number primary key, mail domain email_d annotations (pii 'yes'));",
                c => Ok(c.Server.FindContainer("FREEPDB1")?.FindUser("APP")?.Objects.GetValueOrDefault("MEMBERS") is Table, "CREATE TABLE members (id NUMBER PRIMARY KEY, mail DOMAIN email_d ANNOTATIONS (pii 'yes')); を実行してください。"),
                "列の型(VARCHAR2(100))はドメインから決まります。"),
            Step("正しいアドレスと誤ったアドレスを登録してみてください。",
                """
                insert into members values (1, 'taro@example.com');
                insert into members values (2, 'not-an-email');
                commit;
                """,
                c => Ok(c.Failed("A", 11534), "@ を含まないアドレスを INSERT して ORA-11534 を出してください。"),
                "ドメインの CHECK 制約で 2 件目が拒否されました。普通の CHECK 違反(ORA-02290)と違い、ORA-11534 で「どのドメインのどの制約か」まで示されます。同じドメインを使う列すべてに同じルールが効きます。DESC members で型の後ろに APP.EMAIL_D とドメイン名が表示されることも確認してみてください。"),
            Step("アノテーションを辞書で確認してください。",
                "select object_name, column_name, annotation_name, annotation_value from user_annotations_usage;",
                c => Ok(c.Ran("A", @"USER_ANNOTATIONS_USAGE"), "SELECT … FROM user_annotations_usage; を実行してください。"),
                "MEMBERS.MAIL の pii=yes、EMAIL_D の description が見えます。データカタログや AI にスキーマの意味を伝える用途にも使えます。"),
            Step("表値コンストラクタ(VALUES を FROM 句で使う)を試してください。",
                "select * from (values (1, 'Tokyo'), (2, 'Osaka'), (3, 'Nagoya')) t (id, city);",
                c => Ok(c.Ran("A", @"FROM \(VALUES"), "SELECT * FROM (VALUES (1,'Tokyo'), …) t (id, city); を実行してください。"),
                "一時的な参照データを、表を作らずに問い合わせの中で書けます。"),
        }
    };
}
