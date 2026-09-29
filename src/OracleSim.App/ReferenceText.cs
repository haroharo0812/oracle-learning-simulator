namespace OracleSim.App;

/// <summary>「リファレンス」タブの本文。</summary>
static class ReferenceText
{
    public const string Body = """
        ■ このシミュレーターについて
        Oracle AI Database 26ai Free(23.26.3)の動きを、パソコンの中だけで再現する学習用アプリです。
        Oracle 本体は使っていません。SQL の解析・実行、トランザクション、ロック、起動と停止、REDO/UNDO、RMAN、
        障害と復旧を自前のエンジンでシミュレートしています。
        表示の書式やエラー・メッセージは、実機(Oracle AI Database 26ai Free 23.26.3 / SQL*Plus 23.26.3 / RMAN)で
        同じ操作をして採取した出力に合わせてあります。

        ■ 画面の使い方
        ・左の「学習コース」でレッスンを選び、「解説」を読んでから手順どおりにコンソールで操作します。操作するたびに自動で採点されます。
        ・コンソールは SQL*Plus と同じく、; で終わる文や SQL*Plus コマンド(SHOW・DESC など)で Enter を押すと実行されます。
          文が途中なら改行になります。Ctrl+Enter で強制実行、↑↓ で履歴、Ctrl+L で画面消去です。
        ・PL/SQL ブロックは、最後の行に / だけを書いて Enter を押すと実行されます。
        ・セッション A と B は別々の接続です。ロック待ちや読み取り一貫性の実験に使います(待機中の B は応答が返りません)。
        ・メニュー「障害を発生させる」で、データファイルの消失・制御ファイルの消失・インスタンス障害を起こせます。
        ・「環境」→「初期状態に戻す」で、データベースをまっさらな状態に戻せます(学習の進み具合は残ります)。

        ■ SQL Server 経験者向け 用語の対応
          SQL Server                          Oracle
          ─────────────────────────────  ─────────────────────────────
          インスタンス                         インスタンス(SGA＋バックグラウンド・プロセス)
          データベース                         PDB(プラガブル・データベース)
          master などのシステム DB             CDB$ROOT
          model データベース                   PDB$SEED(新しい PDB のひな型)
          USE db                               ALTER SESSION SET CONTAINER = pdb
          ログイン＋データベース・ユーザー      ユーザー(＝スキーマ)
          sa / sysadmin                        SYS(SYSDBA)/ DBA ロール
          dbo スキーマ                          ユーザー名と同じ名前のスキーマ
          sqlcmd / SSMS                        SQL*Plus / SQLcl / SQL Developer
          トランザクション・ログ(.ldf)         オンライン REDO ログ＋UNDO 表領域
          単純/完全 復旧モデル                  NOARCHIVELOG / ARCHIVELOG モード
          ログ・バックアップ                    アーカイブ・ログ(自動)
          BACKUP / RESTORE                     RMAN の BACKUP / RESTORE / RECOVER
          tempdb                               TEMP 表領域(一時表領域)
          ファイル・グループ                    表領域(TABLESPACE)
          IDENTITY(1,1)                        GENERATED ALWAYS AS IDENTITY
          TOP n                                FETCH FIRST n ROWS ONLY
          ISNULL(a,b)                          NVL(a,b)
          GETDATE()                            SYSDATE / SYSTIMESTAMP
          + (文字列連結)                       ||
          BIT                                  BOOLEAN(23ai 以降)
          sys.dm_exec_sessions                 V$SESSION
          sys.dm_tran_locks                    V$LOCK
          sys.tables / sys.columns             USER_TABLES / USER_TAB_COLUMNS(DBA_ / ALL_)
          RCSI(行バージョン管理)               Oracle の既定の動き(UNDO による読み取り一貫性)

        ■ SQL*Plus のよく使うコマンド
          CONNECT ユーザー/パスワード@ホスト/サービス   接続(CONN / AS SYSDBA は OS 認証で SYS として接続)
          SHOW USER / SHOW CON_NAME / SHOW PDBS          今の状態を表示
          SHOW PARAMETER 名前                            初期化パラメータ(部分一致)
          DESC 表名                                      表の列一覧
          SET LINESIZE 200 / SET PAGESIZE 100            1 行の幅 / 1 ページの行数(見出しを繰り返す間隔)
          SET SERVEROUTPUT ON                            DBMS_OUTPUT を表示
          SET AUTOTRACE ON                               実行計画と統計を表示
          SET TIMING ON                                  実行時間を表示
          COLUMN 列名 FORMAT a20                          文字列の列幅を 20 に
          STARTUP [NOMOUNT|MOUNT] / SHUTDOWN IMMEDIATE    起動 / 停止(SYSDBA)
          ARCHIVE LOG LIST                               ログ・モードの確認
          VARIABLE v NUMBER / EXEC proc / PRINT v         バインド変数と PL/SQL の実行
          / (スラッシュ)                                 直前の SQL(バッファ)をもう一度実行

        ■ 26ai(23ai 系)で覚えておきたい新しい書き方
          SELECT SYSDATE;                               FROM DUAL の省略
          CREATE TABLE IF NOT EXISTS … / DROP TABLE IF EXISTS …
          BOOLEAN 型、WHERE flag(真偽値をそのまま条件に)
          INSERT … VALUES (…), (…), (…)                 複数行 INSERT
          GROUP BY 別名 / GROUP BY 位置                 SELECT の別名を GROUP BY で使える
          UPDATE … SET … FROM 他表 WHERE …             結合を使った UPDATE / DELETE
          SELECT * FROM (VALUES (1,'a'),(2,'b')) t(id, name)
          GRANT SELECT ANY TABLE ON SCHEMA hr TO u      スキーマ権限
          DB_DEVELOPER_ROLE                             開発者向けの推奨ロール
          CREATE DOMAIN … / ANNOTATIONS (…)            SQL ドメインとアノテーション
          VECTOR 型、VECTOR_DISTANCE、CREATE VECTOR INDEX … AI Vector Search
          CREATE JSON RELATIONAL DUALITY VIEW …       JSON リレーショナル・デュアリティ・ビュー
          エラー・メッセージの改善(対象の名前入り、Help: の URL 付き、ORA-03301 などの詳細行)

        ■ 26ai で廃止・非推奨になった主なもの(実務で古い手順書を読むときの注意)
          ・Data Recovery Advisor(RMAN の LIST FAILURE / ADVISE FAILURE / REPAIR FAILURE)… 廃止
          ・従来型監査(AUDIT_TRAIL)… 統合監査へ
          ・DBUA と手動アップグレード … AutoUpgrade へ
          ・exp(旧エクスポート)… Data Pump(expdp)へ
          ・Enterprise Manager Database Express … 廃止

        ■ このシミュレーターの制限(実機との違い)
          ・SQL・PL/SQL は学習に必要な範囲のサブセットです。パッケージ、型(TYPE)、マテリアライズド・ビュー、パーティション、
            データベース・リンク、シノニム、Data Pump などは使えません。
          ・オプティマイザは簡易版です。実行計画の形は代表的なパターンを再現しますが、コスト・行数の見積りは実機と一致しません。
          ・ベクトル埋め込みモデル DEMO_MODEL は学習用の 8 次元の簡易モデルです(実機では ONNX モデルを読み込みます)。
          ・バッファ・キャッシュやログ・スイッチの量は、見て分かるように単純化しています。
          ・Free 版の構成(データファイル番号・サイズ、SGA の内訳)は gvenzl/oracle-free:23.26.3 の実測値です。
            ただし共通ユーザーの接頭辞 C## は Oracle の標準どおり有効にしています(このコンテナは無効化されています)。
        """;
}
