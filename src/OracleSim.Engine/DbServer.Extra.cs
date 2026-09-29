namespace OracleSim.Engine;

public sealed partial class DbServer
{
    /// <summary>common_user_prefix を無視する(gvenzl 版コンテナのように空にした環境の再現用)。</summary>
    public bool RelaxCommonPrefix;

    /// <summary>PDB を複製(PDB$SEED からの新規作成、または既存 PDB のクローン)。</summary>
    public Container ClonePdb(Container src, string name, int conId, bool fromSeed)
    {
        var pdb = new Container
        {
            ConId = conId, Name = name, Dbid = 1000000000L + new Random().Next(1, int.MaxValue), Guid = Guid.NewGuid().ToString("N").ToUpperInvariant(),
            Created = Now(), OpenMode = "MOUNTED", NextObjectId = src.NextObjectId, NextConstraintNo = src.NextConstraintNo + 100
        };
        foreach (var (n, u) in src.Users)
        {
            if (fromSeed || u.OracleMaintained)
            {
                pdb.Users[n] = new User { Name = u.Name, Password = u.Password, UserId = u.UserId, Created = u.Created, OracleMaintained = u.OracleMaintained, AccountStatus = u.AccountStatus, Common = u.Common, NoAuthentication = u.NoAuthentication, DefaultTablespace = u.DefaultTablespace };
                continue;
            }
            // 既存 PDB のクローン: ユーザーとオブジェクト(確定済みデータ)を複製
            var nu = new User { Name = u.Name, Password = u.Password, UserId = u.UserId, Created = u.Created, AccountStatus = u.AccountStatus, DefaultTablespace = u.DefaultTablespace, Quotas = new(u.Quotas) };
            foreach (var (on, o) in u.Objects)
            {
                if (o is Table t)
                {
                    var nt = new Table { Owner = t.Owner, Name = t.Name, ObjectId = t.ObjectId, DataObjectId = t.DataObjectId, Created = t.Created, LastDdl = t.LastDdl, Tablespace = t.Tablespace, Container = pdb, Columns = t.Columns, SegmentCreated = t.SegmentCreated, NextRowId = t.NextRowId };
                    foreach (var r in t.Rows)
                    {
                        var v = r.Latest?.Values;
                        if (v == null) continue;
                        var nr = new Row { Id = r.Id, Block = r.Block };
                        nr.Versions.Add(new RowVersion { Scn = Scn, Values = (object[])v.Clone() });
                        nt.Rows.Add(nr);
                    }
                    nu.Objects[on] = nt;
                }
                else nu.Objects[on] = o;
            }
            foreach (var (cn, c) in u.Constraints) nu.Constraints[cn] = c;
            foreach (var (iname, ix) in u.Indexes) nu.Indexes[iname] = ix;
            pdb.Users[n] = nu;
        }
        foreach (var (n, r) in src.Roles) pdb.Roles[n] = r;
        pdb.Grants.AddRange(src.Grants.Where(g => fromSeed ? g.Common || pdb.Users.ContainsKey(g.Grantee) && pdb.Users[g.Grantee].OracleMaintained || pdb.Roles.ContainsKey(g.Grantee) : true));
        int fileNo = Datafiles.Where(d => !d.Temp).Max(d => d.FileNo);
        foreach (var ts in new[] { "SYSTEM", "SYSAUX", "UNDOTBS1", "USERS", "TEMP" })
        {
            if (!src.Tablespaces.ContainsKey(ts) && ts != "USERS") continue;
            bool temp = ts == "TEMP";
            var fname = ts switch { "SYSTEM" => "system01.dbf", "SYSAUX" => "sysaux01.dbf", "UNDOTBS1" => "undotbs01.dbf", "USERS" => "users01.dbf", _ => "temp01.dbf" };
            var df = new Datafile
            {
                FileNo = temp ? Datafiles.Where(d => d.Temp).Max(d => d.FileNo) + 1 : ++fileNo, ConId = conId, Name = $"{OraData}/{name}/{fname}", Tablespace = ts,
                Bytes = ts switch { "SYSTEM" => 298L << 20, "SYSAUX" => 374L << 20, "USERS" => 5L << 20, _ => 11L << 20 }, Status = ts == "SYSTEM" ? "SYSTEM" : "ONLINE", Temp = temp, CheckpointScn = Scn
            };
            Datafiles.Add(df);
            pdb.Tablespaces[ts] = new Tablespace { Name = ts, Contents = ts == "UNDOTBS1" ? "UNDO" : temp ? "TEMPORARY" : "PERMANENT", Bigfile = !temp, Files = { df } };
        }
        Containers.Add(pdb);
        NextScn();
        NotifyChanged();
        return pdb;
    }

    /// <summary>FLASHBACK DATABASE / 不完全リカバリ: 全表を指定 SCN の状態へ戻す。</summary>
    public int RewindTo(long scn)
    {
        int n = 0;
        foreach (var c in Containers)
            foreach (var u in c.Users.Values)
                foreach (var t in u.Objects.Values.OfType<Table>())
                {
                    for (int i = t.Rows.Count - 1; i >= 0; i--)
                    {
                        var r = t.Rows[i];
                        r.PendingTxn = null; r.PendingValues = null; r.PendingDeleted = false; r.LockedOnly = false;
                        int before = r.Versions.Count;
                        r.Versions.RemoveAll(v => v.Scn > scn);
                        n += before - r.Versions.Count;
                        if (r.Versions.Count == 0) t.Rows.RemoveAt(i);
                    }
                }
        return n;
    }

    /// <summary>ALTER SYSTEM で既定値以外にしたパラメータの一覧(SPFILE の内容)。</summary>
    public IEnumerable<Parameter> SpfileEntries() => Parameters.Values.Where(p => p.SpfileValue != p.DefaultValue).OrderBy(p => p.Name);
}
