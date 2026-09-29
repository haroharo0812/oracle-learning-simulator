using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OracleSim.Engine;

/// <summary>組み込み関数・集計関数。</summary>
public sealed partial class Executor
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    object EvalFunc(FuncCall f, Scope sc)
    {
        if (f.Over != null)
        {
            for (var s = sc; s != null; s = s.Parent)
                if (s.Computed != null && s.Computed.TryGetValue(f, out var wv)) return wv;
            throw Ora.E(30483, "window  functions are not allowed here");
        }
        if (f.IsAggregate)
        {
            var gs = sc;
            while (gs != null && !gs.Grouped) gs = gs.Parent;
            if (gs == null) throw Ora.GroupFunctionNotAllowed();
            return Aggregate(f, gs);
        }
        var name = f.Name;
        if (f.Schema != null) return EvalPackageFunc(f, sc);

        // 遅延評価が必要な関数
        switch (name)
        {
            case "NVL":
            {
                Need(f, 2, 2);
                var a = Eval(f.Args[0], sc);
                return Val.IsNull(a) ? Eval(f.Args[1], sc) : a;
            }
            case "NVL2":
            {
                Need(f, 3, 3);
                var a = Eval(f.Args[0], sc);
                return Val.IsNull(a) ? Eval(f.Args[2], sc) : Eval(f.Args[1], sc);
            }
            case "COALESCE":
            {
                if (f.Args.Count < 1) throw Ora.E(938, "not enough arguments for function");
                foreach (var a in f.Args) { var v = Eval(a, sc); if (!Val.IsNull(v)) return v; }
                return null;
            }
            case "DECODE":
            {
                if (f.Args.Count < 3) throw Ora.E(938, "not enough arguments for function");
                var v = Eval(f.Args[0], sc);
                int i = 1;
                for (; i + 1 < f.Args.Count; i += 2)
                {
                    var w = Eval(f.Args[i], sc);
                    if ((Val.IsNull(v) && Val.IsNull(w)) || Val.Equal(v, w, Session)) return Eval(f.Args[i + 1], sc);
                }
                return i < f.Args.Count ? Eval(f.Args[i], sc) : null;
            }
            case "$DEFAULT": throw Ora.E(1, "DEFAULT");
            case "$IS_JSON":
            case "$IS_NOT_JSON":
            {
                var v = Eval(f.Args[0], sc);
                if (Val.IsNull(v)) return null;
                bool ok = v is OraJson;
                if (!ok) { try { System.Text.Json.JsonDocument.Parse(Val.ToStr(v)); ok = true; } catch { ok = false; } }
                return name == "$IS_JSON" ? ok : !ok;
            }
            case "SYS_CONNECT_BY_PATH":
            {
                Need(f, 2, 2);
                var sep = Val.ToStr(Eval(f.Args[1], sc), Session);
                var ls = FindLevelScope(sc) ?? sc;
                var chain = new List<string>();
                if (ls.Ancestors != null) foreach (var a in ls.Ancestors) chain.Add(Val.ToStr(Eval(f.Args[0], a), Session));
                chain.Add(Val.ToStr(Eval(f.Args[0], ls), Session));
                return string.Concat(chain.Select(c => sep + c));
            }
            case "JSON_OBJECT":
            {
                var o = new JsonObject();
                if (f.NamedArgs != null)
                    foreach (var (k, ve) in f.NamedArgs)
                    {
                        var v = Eval(ve, sc);
                        if (v == null && f.Keyword == "ABSENT") continue;
                        o[k] = JsonUtil.ToNode(v);
                    }
                return new OraJson(JsonUtil.ToText(o));
            }
            case "VECTOR_DISTANCE":
            {
                var a = Eval(f.Args[0], sc); var b = Eval(f.Args[1], sc);
                if (Val.IsNull(a) || Val.IsNull(b)) return null;
                return Vectors.Distance(AsVector(a), AsVector(b), f.Keyword ?? "COSINE");
            }
            case "TO_VECTOR":
            {
                var a = Eval(f.Args[0], sc);
                if (Val.IsNull(a)) return null;
                var fmt = f.Keyword ?? "FLOAT32";
                var vec = a is OraVector ov ? ov : Vectors.Parse(Val.ToStr(a, Session), fmt);
                if (f.Args.Count > 1)
                {
                    var dims = Eval(f.Args[1], sc);
                    if (dims != null && (int)Val.ToDecimal(dims) != vec.Values.Length)
                        throw Ora.E(51803, $"Vector dimension count must match the dimension count specified in the column definition (expected {Val.ToDecimal(dims)} dimensions, specified {vec.Values.Length} dimensions).");
                }
                return f.Keyword != null && vec.Format != fmt ? new OraVector(vec.Values, fmt) : vec;
            }
            case "VECTOR_EMBEDDING":
            {
                var text = Val.ToStr(Eval(f.Args[^1], sc), Session);
                return ToyEmbedding.Embed(text);
            }
        }

        // 引数を先に評価する関数
        var args = f.Args.Select(a => Eval(a, sc)).ToList();
        object A(int i) => i < args.Count ? Val.Norm(args[i]) : null;
        string S(int i) => Val.ToStr(A(i), Session);
        decimal N(int i) => Val.ToDecimal(A(i));
        bool AnyNull(params int[] idx) => idx.Any(i => i < args.Count && Val.IsNull(args[i]));

        switch (name)
        {
            // ---------- 文字列 ----------
            case "UPPER": Need(f, 1, 1); return S(0)?.ToUpperInvariant();
            case "LOWER": Need(f, 1, 1); return S(0)?.ToLowerInvariant();
            case "INITCAP":
            {
                Need(f, 1, 1);
                var s = S(0); if (s == null) return null;
                var sb = new StringBuilder(); bool start = true;
                foreach (var ch in s)
                {
                    if (char.IsLetterOrDigit(ch)) { sb.Append(start ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch)); start = false; }
                    else { sb.Append(ch); start = true; }
                }
                return sb.ToString();
            }
            case "LENGTH": case "LENGTHC": case "LENGTH4": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)S(0).Length;
            case "LENGTHB": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)Val.ByteLen(S(0));
            case "VSIZE": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)(A(0) is string s0 ? Val.ByteLen(s0) : A(0) is DateTime ? 7 : Math.Max(1, (Val.NumToString(Val.ToDecimal(A(0))).Trim('-', '.').Length + 1) / 2 + 1));
            case "SUBSTR": case "SUBSTRC": case "SUBSTRB":
            {
                Need(f, 2, 3);
                if (AnyNull(0, 1, 2)) return null;
                var s = S(0);
                long pos = (long)Math.Truncate(N(1));
                if (pos == 0) pos = 1;
                long start = pos > 0 ? pos - 1 : s.Length + pos;
                if (start < 0 || start >= s.Length) return null;
                long len = args.Count > 2 ? (long)Math.Truncate(N(2)) : s.Length - start;
                if (len < 1) return null;
                len = Math.Min(len, s.Length - start);
                return s.Substring((int)start, (int)len);
            }
            case "INSTR":
            {
                Need(f, 2, 4);
                if (AnyNull(0, 1)) return null;
                var s = S(0); var sub = S(1);
                int pos = args.Count > 2 ? (int)N(2) : 1;
                int occ = args.Count > 3 ? (int)N(3) : 1;
                if (occ < 1) throw Ora.E(1428, $"argument '{occ}' is out of range");
                if (pos > 0)
                {
                    int idx = pos - 2;
                    for (int k = 0; k < occ; k++) { idx = s.IndexOf(sub, idx + 1, StringComparison.Ordinal); if (idx < 0) return 0m; }
                    return (decimal)(idx + 1);
                }
                else
                {
                    int idx = s.Length + pos + 1;
                    for (int k = 0; k < occ; k++) { if (idx - 1 < 0) return 0m; idx = s.LastIndexOf(sub, Math.Min(idx - 1, s.Length - 1), StringComparison.Ordinal); if (idx < 0) return 0m; }
                    return (decimal)(idx + 1);
                }
            }
            case "CONCAT": Need(f, 2, 2); { var r = (S(0) ?? "") + (S(1) ?? ""); return r.Length == 0 ? null : r; }
            case "LPAD": case "RPAD":
            {
                Need(f, 2, 3);
                if (AnyNull(0, 1, 2)) return null;
                var s = S(0); int n = (int)N(1); var pad = args.Count > 2 ? S(2) : " ";
                if (n <= 0) return null;
                if (s.Length >= n) return s.Substring(0, n);
                var fill = new StringBuilder();
                while (fill.Length < n - s.Length) fill.Append(pad);
                var fs = fill.ToString().Substring(0, n - s.Length);
                return name == "LPAD" ? fs + s : s + fs;
            }
            case "LTRIM": case "RTRIM":
            {
                Need(f, 1, 2);
                if (AnyNull(0, 1)) return null;
                var set = args.Count > 1 ? S(1).ToCharArray() : new[] { ' ' };
                var r = name == "LTRIM" ? S(0).TrimStart(set) : S(0).TrimEnd(set);
                return r.Length == 0 ? null : r;
            }
            case "TRIM":
            {
                if (f.Keyword == null) { var r = S(0)?.Trim(' '); return string.IsNullOrEmpty(r) ? null : r; }
                if (AnyNull(0, 1)) return null;
                var ch = S(0);
                if (ch.Length != 1) throw Ora.E(30001, "trim set should have only one character");
                var s = S(1);
                var r2 = f.Keyword switch { "LEADING" => s.TrimStart(ch[0]), "TRAILING" => s.TrimEnd(ch[0]), _ => s.Trim(ch[0]) };
                return r2.Length == 0 ? null : r2;
            }
            case "REPLACE":
            {
                Need(f, 2, 3);
                if (AnyNull(0)) return null;
                if (AnyNull(1)) return S(0);
                var r = S(0).Replace(S(1), args.Count > 2 ? (S(2) ?? "") : "", StringComparison.Ordinal);
                return r.Length == 0 ? null : r;
            }
            case "TRANSLATE":
            {
                Need(f, 3, 3);
                if (AnyNull(0, 1, 2)) return null;
                var s = S(0); var from = S(1); var to = S(2);
                var sb = new StringBuilder();
                foreach (var ch in s)
                {
                    int i = from.IndexOf(ch);
                    if (i < 0) sb.Append(ch);
                    else if (i < to.Length) sb.Append(to[i]);
                }
                return sb.Length == 0 ? null : sb.ToString();
            }
            case "REVERSE": return S(0) == null ? null : new string(S(0).Reverse().ToArray());
            case "ASCII": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)Encoding.UTF8.GetBytes(S(0).Substring(0, 1)).Aggregate(0, (acc, b) => acc * 256 + b);
            case "CHR": Need(f, 1, 1); return AnyNull(0) ? null : ((char)(int)N(0)).ToString();
            case "REGEXP_LIKE":
            {
                Need(f, 2, 3);
                if (AnyNull(0, 1)) return null;
                return Regex.IsMatch(S(0), S(1), RegexOpts(args.Count > 2 ? S(2) : null));
            }
            case "REGEXP_SUBSTR":
            {
                Need(f, 2, 6);
                if (AnyNull(0, 1)) return null;
                int pos = args.Count > 2 ? (int)N(2) : 1;
                int occ = args.Count > 3 ? (int)N(3) : 1;
                var re = new Regex(S(1), RegexOpts(args.Count > 4 ? S(4) : null));
                var ms = re.Matches(S(0).Substring(Math.Min(pos - 1, S(0).Length)));
                if (ms.Count < occ) return null;
                var m = ms[occ - 1];
                if (args.Count > 5) { int g = (int)N(5); return m.Groups[g].Success && m.Groups[g].Length > 0 ? m.Groups[g].Value : null; }
                return m.Value.Length == 0 ? null : m.Value;
            }
            case "REGEXP_REPLACE":
            {
                Need(f, 2, 6);
                if (AnyNull(0)) return null;
                var repl = args.Count > 2 ? (S(2) ?? "") : "";
                repl = Regex.Replace(repl, @"\\(\d)", "$$$1");
                var r = new Regex(S(1) ?? "", RegexOpts(args.Count > 5 ? S(5) : null)).Replace(S(0), repl);
                return r.Length == 0 ? null : r;
            }
            case "REGEXP_INSTR":
            {
                Need(f, 2, 6);
                if (AnyNull(0, 1)) return null;
                var m = Regex.Match(S(0), S(1));
                return m.Success ? (decimal)(m.Index + 1) : 0m;
            }
            case "REGEXP_COUNT":
            {
                Need(f, 2, 4);
                if (AnyNull(0, 1)) return null;
                return (decimal)Regex.Matches(S(0), S(1), RegexOpts(args.Count > 3 ? S(3) : null)).Count;
            }
            case "SOUNDEX": return S(0) == null ? null : Soundex(S(0));
            case "DUMP":
            {
                var v = A(0);
                if (v == null) return "NULL";
                if (v is string sv) { var bytes = Encoding.UTF8.GetBytes(sv); return $"Typ=1 Len={bytes.Length}: {string.Join(",", bytes)}"; }
                if (v is DateTime dt) return $"Typ=12 Len=7: {dt.Year / 100 + 100},{dt.Year % 100 + 100},{dt.Month},{dt.Day},{dt.Hour + 1},{dt.Minute + 1},{dt.Second + 1}";
                if (Val.IsNumber(v)) { var b = OracleNumberBytes(Val.ToDecimal(v)); return $"Typ=2 Len={b.Length}: {string.Join(",", b)}"; }
                if (v is bool bb) return $"Typ=252 Len=1: {(bb ? 1 : 0)}";
                return "Typ=127";
            }

            // ---------- 数値 ----------
            case "ABS": Need(f, 1, 1); return AnyNull(0) ? null : A(0) is double d0 ? Math.Abs(d0) : (object)Math.Abs(N(0));
            case "CEIL": Need(f, 1, 1); return AnyNull(0) ? null : (object)Math.Ceiling(N(0));
            case "FLOOR": Need(f, 1, 1); return AnyNull(0) ? null : (object)Math.Floor(N(0));
            case "SIGN": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)Math.Sign(N(0));
            case "MOD":
            {
                Need(f, 2, 2);
                if (AnyNull(0, 1)) return null;
                var m = N(1);
                return m == 0 ? N(0) : N(0) % m;
            }
            case "REMAINDER":
            {
                Need(f, 2, 2);
                if (AnyNull(0, 1)) return null;
                var a = N(0); var b = N(1);
                return a - b * Math.Round(a / b, MidpointRounding.ToEven);
            }
            case "POWER": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)ToDec(Math.Pow((double)N(0), (double)N(1)));
            case "SQRT":
            {
                Need(f, 1, 1);
                if (AnyNull(0)) return null;
                if (A(0) is double dd) return Math.Sqrt(dd);
                if (N(0) < 0) throw Ora.E(1428, $"argument '{Val.NumToString(N(0))}' is out of range");
                return ToDec(Math.Sqrt((double)N(0)));
            }
            case "EXP": return AnyNull(0) ? null : (object)ToDec(Math.Exp((double)N(0)));
            case "LN": return AnyNull(0) ? null : (object)ToDec(Math.Log((double)N(0)));
            case "LOG": return AnyNull(0, 1) ? null : (object)ToDec(Math.Log((double)N(1)) / Math.Log((double)N(0)));
            case "SIN": return AnyNull(0) ? null : (object)ToDec(Math.Sin((double)N(0)));
            case "COS": return AnyNull(0) ? null : (object)ToDec(Math.Cos((double)N(0)));
            case "TAN": return AnyNull(0) ? null : (object)ToDec(Math.Tan((double)N(0)));
            case "BITAND": return AnyNull(0, 1) ? null : (object)(decimal)((long)N(0) & (long)N(1));
            case "ROUND": case "TRUNC":
            {
                Need(f, 1, 2);
                if (AnyNull(0)) return null;
                if (Val.IsDateLike(A(0)) || (A(0) is string && args.Count > 1 && !Val.IsNumber(A(1)) && !decimal.TryParse(S(1), out _)))
                    return RoundDate(Val.ToDateTime(A(0), Session), args.Count > 1 ? S(1) : "DD", name == "ROUND");
                if (AnyNull(1)) return null;
                int digits = args.Count > 1 ? (int)N(1) : 0;
                if (A(0) is double dv)
                {
                    var p = Math.Pow(10, digits);
                    return name == "ROUND" ? Math.Round(dv * p, MidpointRounding.AwayFromZero) / p : Math.Truncate(dv * p) / p;
                }
                var x = N(0);
                if (digits >= 0)
                {
                    digits = Math.Min(digits, 28);
                    if (name == "ROUND") return Math.Round(x, digits, MidpointRounding.AwayFromZero);
                    var p = Pow10(digits);
                    return Math.Truncate(x * p) / p;
                }
                else
                {
                    var p = Pow10(-digits);
                    return name == "ROUND" ? Math.Round(x / p, MidpointRounding.AwayFromZero) * p : Math.Truncate(x / p) * p;
                }
            }
            case "GREATEST": case "LEAST":
            {
                if (args.Count < 1) throw Ora.E(938, "not enough arguments for function");
                if (args.Any(Val.IsNull)) return null;
                object best = args[0];
                foreach (var v in args.Skip(1))
                {
                    var c = Val.Compare(v, best, Session);
                    if (name == "GREATEST" ? c > 0 : c < 0) best = v;
                }
                if (Val.IsNumber(args[0])) return Val.IsNumber(best) ? best : Val.ToDecimal(best);
                return best is string ? best : Val.ToStr(best, Session);
            }
            case "NULLIF": Need(f, 2, 2); return Val.Equal(A(0), A(1), Session) ? null : A(0);
            case "LNNVL": Need(f, 1, 1); return !(Val.ToBool(A(0)) == true);
            case "WIDTH_BUCKET":
            {
                Need(f, 4, 4);
                if (AnyNull(0, 1, 2, 3)) return null;
                decimal x = N(0), lo = N(1), hi = N(2), n = N(3);
                if (x < lo) return 0m;
                if (x >= hi) return n + 1;
                return Math.Floor((x - lo) / ((hi - lo) / n)) + 1;
            }

            // ---------- 変換 ----------
            case "TO_CHAR": case "TO_NCHAR":
            {
                Need(f, 1, 3);
                var v = A(0);
                if (v == null) return null;
                if (args.Count == 1 || AnyNull(1))
                {
                    if (args.Count > 1 && AnyNull(1)) return null;
                    return Val.ToStr(v, Session);
                }
                var fmt = S(1);
                if (Val.IsDateLike(v)) return DateFmt.Format(Val.ToDateTime(v), fmt, (v as OraTimestamp)?.Offset);
                if (v is string sv && !decimal.TryParse(sv, NumberStyles.Float, Inv, out _)) return sv;
                return NumFmt.Format(Val.ToDecimal(v), fmt);
            }
            case "TO_NUMBER":
            {
                Need(f, 1, 3);
                if (AnyNull(0)) return null;
                if (Val.IsNumber(A(0))) return Val.ToDecimal(A(0));
                if (args.Count > 1) return NumFmt.Parse(S(0), S(1));
                return Val.ToDecimal(S(0));
            }
            case "TO_BINARY_DOUBLE": case "TO_BINARY_FLOAT": return AnyNull(0) ? null : (object)Val.ToDouble(A(0));
            case "TO_DATE":
            {
                Need(f, 1, 3);
                if (AnyNull(0)) return null;
                if (A(0) is DateTime dd) return dd;
                return DateFmt.Parse(S(0), args.Count > 1 ? S(1) : Session.NlsDateFormat, Session);
            }
            case "TO_TIMESTAMP":
            {
                Need(f, 1, 3);
                if (AnyNull(0)) return null;
                return new OraTimestamp(DateFmt.Parse(S(0), args.Count > 1 ? S(1) : Session.NlsTimestampFormat, Session));
            }
            case "TO_CLOB": case "TO_NCLOB": return AnyNull(0) ? null : S(0);
            case "TO_BOOLEAN": Need(f, 1, 1); return AnyNull(0) ? null : Val.ToBool(A(0));
            case "NUMTODSINTERVAL":
            {
                Need(f, 2, 2);
                if (AnyNull(0, 1)) return null;
                var n = (double)N(0);
                return new OraInterval(S(1).ToUpperInvariant() switch
                {
                    "DAY" => TimeSpan.FromDays(n), "HOUR" => TimeSpan.FromHours(n), "MINUTE" => TimeSpan.FromMinutes(n), _ => TimeSpan.FromSeconds(n)
                });
            }
            case "NUMTOYMINTERVAL":
                Need(f, 2, 2);
                return AnyNull(0, 1) ? null : new OraIntervalYM((int)(S(1).ToUpperInvariant() == "YEAR" ? N(0) * 12 : N(0)));
            case "ROWIDTOCHAR": case "CHARTOROWID": return S(0);
            case "HEXTORAW": case "RAWTOHEX": return S(0)?.ToUpperInvariant();
            case "UTL_RAW": return S(0);
            case "JSON":
            {
                Need(f, 1, 1);
                if (AnyNull(0)) return null;
                return A(0) is OraJson ? A(0) : new OraJson(JsonUtil.Normalize(S(0)));
            }

            // ---------- 日付 ----------
            case "ADD_MONTHS":
            {
                Need(f, 2, 2);
                if (AnyNull(0, 1)) return null;
                var d = Val.ToDateTime(A(0), Session);
                var r = d.AddMonths((int)N(1));
                if (d.Day == DateTime.DaysInMonth(d.Year, d.Month)) r = new DateTime(r.Year, r.Month, DateTime.DaysInMonth(r.Year, r.Month), d.Hour, d.Minute, d.Second);
                return r;
            }
            case "MONTHS_BETWEEN":
            {
                Need(f, 2, 2);
                if (AnyNull(0, 1)) return null;
                var a = Val.ToDateTime(A(0), Session); var b = Val.ToDateTime(A(1), Session);
                bool bothLast = a.Day == DateTime.DaysInMonth(a.Year, a.Month) && b.Day == DateTime.DaysInMonth(b.Year, b.Month);
                decimal months = (a.Year - b.Year) * 12 + (a.Month - b.Month);
                if (a.Day == b.Day || bothLast) return months;
                var diff = (decimal)((a.Day - b.Day) + (a.TimeOfDay - b.TimeOfDay).TotalDays) / 31m;
                return RoundSig(months + diff);
            }
            case "LAST_DAY":
            {
                if (AnyNull(0)) return null;
                var d = Val.ToDateTime(A(0), Session);
                return new DateTime(d.Year, d.Month, DateTime.DaysInMonth(d.Year, d.Month), d.Hour, d.Minute, d.Second);
            }
            case "NEXT_DAY":
            {
                if (AnyNull(0, 1)) return null;
                var d = Val.ToDateTime(A(0), Session);
                var target = S(1).Trim().ToUpperInvariant();
                for (int i = 1; i <= 7; i++)
                {
                    var c = d.AddDays(i);
                    if (c.DayOfWeek.ToString().ToUpperInvariant().StartsWith(target.Substring(0, Math.Min(3, target.Length)))) return c;
                }
                throw Ora.E(1846, "not a valid day of the week");
            }
            case "EXTRACT":
            {
                if (AnyNull(0)) return null;
                var v = A(0);
                if (v is OraInterval iv)
                    return f.Keyword switch { "DAY" => (decimal)iv.Value.Days, "HOUR" => (decimal)iv.Value.Hours, "MINUTE" => (decimal)iv.Value.Minutes, _ => (decimal)iv.Value.Seconds };
                if (v is OraJson || v is string && f.Keyword is not ("YEAR" or "MONTH" or "DAY")) throw Ora.E(30076, "invalid extract field for extract source");
                var d = Val.ToDateTime(v, Session);
                return f.Keyword switch
                {
                    "YEAR" => (decimal)d.Year, "MONTH" => (decimal)d.Month, "DAY" => (decimal)d.Day,
                    "HOUR" => v is DateTime ? throw Ora.E(30076, "invalid extract field for extract source") : (decimal)d.Hour,
                    "MINUTE" => (decimal)d.Minute,
                    "SECOND" => (decimal)d.Second + (decimal)(d.Ticks % TimeSpan.TicksPerSecond) / TimeSpan.TicksPerSecond,
                    _ => throw Ora.E(30076, "invalid extract field for extract source")
                };
            }
            case "SYSDATE": return TruncSeconds(Server.Now());
            case "SYS_EXTRACT_UTC": return AnyNull(0) ? null : new OraTimestamp(Val.ToDateTime(A(0)).ToUniversalTime());
            case "FROM_TZ": return AnyNull(0) ? null : new OraTimestamp(Val.ToDateTime(A(0)), TimeSpan.Zero);
            case "$AT_TIME_ZONE": return A(0);
            case "SCN_TO_TIMESTAMP": return AnyNull(0) ? null : new OraTimestamp(Server.TimeAtScn((long)N(0)));
            case "TIMESTAMP_TO_SCN": return AnyNull(0) ? null : (object)(decimal)Server.ScnAtTime(Val.ToDateTime(A(0), Session));

            // ---------- その他 ----------
            case "SYS_CONTEXT": Need(f, 2, 3); return SysContext(S(0), S(1));
            case "USERENV": return SysContext("USERENV", S(0));
            case "SYS_GUID": return Guid.NewGuid().ToString("N").ToUpperInvariant();
            case "ORA_HASH":
            {
                if (AnyNull(0)) return null;
                var h = BitConverter.ToUInt32(MD5.HashData(Encoding.UTF8.GetBytes(S(0))), 0);
                var max = args.Count > 1 ? (uint)N(1) : 4294967295u;
                return (decimal)(max == 4294967295u ? h : h % (max + 1));
            }
            case "STANDARD_HASH":
                return AnyNull(0) ? null : Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(S(0))));
            case "UID": return (decimal)(Session.Container.FindUser(Session.UserName)?.UserId ?? 0);
            case "USER": return Session.UserName;
            case "EMPTY_CLOB": case "EMPTY_BLOB": return null;
            case "BIN_TO_NUM": return (decimal)args.Aggregate(0L, (acc, v) => acc * 2 + (long)Val.ToDecimal(v));

            // ---------- AI Vector Search ----------
            case "VECTOR_DIMENSION_COUNT": case "VECTOR_DIMS": Need(f, 1, 1); return AnyNull(0) ? null : (object)(decimal)AsVector(A(0)).Values.Length;
            case "VECTOR_DIMENSION_FORMAT": Need(f, 1, 1); return AnyNull(0) ? null : AsVector(A(0)).Format;
            case "VECTOR_NORM": Need(f, 1, 1); return AnyNull(0) ? null : (object)Vectors.Norm(AsVector(A(0)));
            case "COSINE_DISTANCE": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)Vectors.Distance(AsVector(A(0)), AsVector(A(1)), "COSINE");
            case "L1_DISTANCE": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)Vectors.Distance(AsVector(A(0)), AsVector(A(1)), "MANHATTAN");
            case "L2_DISTANCE": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)Vectors.Distance(AsVector(A(0)), AsVector(A(1)), "EUCLIDEAN");
            case "INNER_PRODUCT": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)(-Vectors.Distance(AsVector(A(0)), AsVector(A(1)), "DOT"));
            case "HAMMING_DISTANCE": Need(f, 2, 2); return AnyNull(0, 1) ? null : (object)Vectors.Distance(AsVector(A(0)), AsVector(A(1)), "HAMMING");
            case "FROM_VECTOR": case "VECTOR_SERIALIZE": Need(f, 1, 2); return AnyNull(0) ? null : AsVector(A(0)).ToString();

            // ---------- JSON ----------
            case "JSON_VALUE":
            {
                Need(f, 2, 2);
                if (AnyNull(0)) return null;
                var node = JsonUtil.Eval(JsonUtil.ParseNode(A(0) is OraJson j ? j.Text : S(0)), S(1));
                if (node == null || node is JsonObject || node is JsonArray) return null;
                var sv = JsonUtil.ToScalar(node);
                if (f.Returning != null) return Val.Coerce(sv, f.Returning, Session, null, null, null);
                return sv is decimal dv ? Val.NumToString(dv) : sv;
            }
            case "JSON_QUERY":
            {
                Need(f, 2, 2);
                if (AnyNull(0)) return null;
                var node = JsonUtil.Eval(JsonUtil.ParseNode(A(0) is OraJson j ? j.Text : S(0)), S(1));
                if (node == null || node is JsonValue) return null;
                return JsonUtil.ToText(node, f.Keyword == "PRETTY");
            }
            case "JSON_EXISTS":
            {
                Need(f, 2, 2);
                if (AnyNull(0)) return false;
                var node = JsonUtil.Eval(JsonUtil.ParseNode(A(0) is OraJson j ? j.Text : S(0)), S(1));
                return node != null;
            }
            case "JSON_SERIALIZE":
            {
                if (AnyNull(0)) return null;
                var txt = A(0) is OraJson j ? j.Text : S(0);
                return JsonUtil.ToText(JsonUtil.ParseNode(txt), f.Keyword == "PRETTY");
            }
            case "JSON_ARRAY":
            {
                var arr = new JsonArray();
                foreach (var v in args) if (v != null) arr.Add(JsonUtil.ToNode(v));
                return new OraJson(JsonUtil.ToText(arr));
            }
        }

        // ユーザー定義関数
        var fn = FindPlsqlUnit(null, name, "FUNCTION");
        if (fn != null) return CallUserFunction(fn, args, sc);
        var e = new OracleException(904, $"\"{name}\": invalid identifier");
        e.Position = f.Pos;
        throw e;
    }

    static decimal Pow10(int n) { decimal r = 1; for (int i = 0; i < n; i++) r *= 10; return r; }

    static decimal ToDec(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) throw Ora.E(1426, "numeric overflow");
        return RoundSig((decimal)d);
    }

    static void Need(FuncCall f, int min, int max)
    {
        if (f.Args.Count < min) throw Ora.E(938, "not enough arguments for function");
        if (f.Args.Count > max) throw Ora.E(939, "too many arguments for function");
    }

    static RegexOptions RegexOpts(string m)
    {
        var o = RegexOptions.None;
        if (m == null) return o;
        if (m.Contains('i')) o |= RegexOptions.IgnoreCase;
        if (m.Contains('n')) o |= RegexOptions.Singleline;
        if (m.Contains('m')) o |= RegexOptions.Multiline;
        if (m.Contains('x')) o |= RegexOptions.IgnorePatternWhitespace;
        return o;
    }

    OraVector AsVector(object v) => v switch
    {
        OraVector ov => ov,
        string s => Vectors.Parse(s),
        _ => throw Ora.InconsistentTypes("VECTOR", Val.TypeName(v))
    };

    static DateTime RoundDate(DateTime d, string fmt, bool round)
    {
        var f = (fmt ?? "DD").ToUpperInvariant();
        DateTime t;
        switch (f)
        {
            case "YYYY": case "YEAR": case "YY": case "Y": case "RRRR":
                t = new DateTime(d.Year, 1, 1);
                if (round && d.Month >= 7) t = t.AddYears(1);
                return t;
            case "Q":
                t = new DateTime(d.Year, (d.Month - 1) / 3 * 3 + 1, 1);
                if (round && (d.Month - 1) % 3 == 1 && d.Day >= 16 || round && (d.Month - 1) % 3 == 2) t = t.AddMonths(3);
                return t;
            case "MM": case "MON": case "MONTH":
                t = new DateTime(d.Year, d.Month, 1);
                if (round && d.Day >= 16) t = t.AddMonths(1);
                return t;
            case "HH": case "HH24": case "HH12":
                t = new DateTime(d.Year, d.Month, d.Day, d.Hour, 0, 0);
                if (round && d.Minute >= 30) t = t.AddHours(1);
                return t;
            case "MI":
                t = new DateTime(d.Year, d.Month, d.Day, d.Hour, d.Minute, 0);
                if (round && d.Second >= 30) t = t.AddMinutes(1);
                return t;
            case "D": case "DY": case "DAY":
                t = d.Date.AddDays(-(int)d.DayOfWeek);
                return t;
            default:
                t = d.Date;
                if (round && d.Hour >= 12) t = t.AddDays(1);
                return t;
        }
    }

    object SysContext(string ns, string p)
    {
        if (!string.Equals(ns, "USERENV", StringComparison.OrdinalIgnoreCase)) return null;
        switch (p?.ToUpperInvariant())
        {
            case "CON_NAME": return Session.ConName;
            case "CON_ID": return Session.ConId.ToString();
            case "CURRENT_SCHEMA": return Session.CurrentSchema;
            case "CURRENT_USER": case "SESSION_USER": return Session.UserName;
            case "DB_NAME": return Session.Container.IsRoot ? "FREE" : Session.ConName;
            case "CDB_NAME": return "FREE";
            case "DB_UNIQUE_NAME": return "FREE";
            case "INSTANCE_NAME": return "FREE";
            case "INSTANCE": return "1";
            case "SERVER_HOST": case "HOST": return DbServer.HostName;
            case "SERVICE_NAME": return Session.Container.IsRoot ? "SYS$USERS" : Session.ConName.ToLowerInvariant();
            case "SID": return Session.Sid.ToString();
            case "ISDBA": return Session.IsSysdba ? "TRUE" : "FALSE";
            case "LANGUAGE": return "AMERICAN_AMERICA.AL32UTF8";
            case "NLS_DATE_FORMAT": return Session.NlsDateFormat;
            case "NLS_TERRITORY": return Session.NlsTerritory;
            case "DATABASE_ROLE": return "PRIMARY";
            case "OS_USER": return "oracle";
            case "TERMINAL": return "pts/0";
            case "MODULE": return "SQL*Plus";
            case "IP_ADDRESS": return "127.0.0.1";
            case "AUTHENTICATION_METHOD": return Session.IsSysdba ? "OS" : "PASSWORD";
            case "SESSIONID": return (Session.Sid * 1000 + 17).ToString();
            case "CLIENT_INFO": case "ACTION": case "CLIENT_IDENTIFIER": return null;
            default: throw Ora.E(2003, "invalid USERENV parameter");
        }
    }

    static string Soundex(string s)
    {
        s = new string(s.ToUpperInvariant().Where(char.IsLetter).ToArray());
        if (s.Length == 0) return null;
        const string codes = "01230120022455012623010202";
        var sb = new StringBuilder().Append(s[0]);
        char last = codes[s[0] - 'A'];
        foreach (var c in s.Skip(1))
        {
            if (c < 'A' || c > 'Z') continue;
            var code = codes[c - 'A'];
            if (code != '0' && code != last) sb.Append(code);
            if (c != 'H' && c != 'W') last = code;
            if (sb.Length == 4) break;
        }
        return sb.ToString().PadRight(4, '0');
    }

    /// <summary>Oracle NUMBER の内部表現(DUMP 用)。</summary>
    static int[] OracleNumberBytes(decimal d)
    {
        if (d == 0) return new[] { 128 };
        bool neg = d < 0;
        d = Math.Abs(d);
        // 100 進数に分解
        int exp = 0;
        while (d >= 100) { d /= 100; exp++; }
        while (d < 1) { d *= 100; exp--; }
        var digits = new List<int>();
        for (int i = 0; i < 20 && d != 0; i++)
        {
            int dig = (int)Math.Truncate(d);
            digits.Add(dig);
            d = (d - dig) * 100;
        }
        while (digits.Count > 1 && digits[^1] == 0) digits.RemoveAt(digits.Count - 1);
        var res = new List<int>();
        if (!neg)
        {
            res.Add(193 + exp);
            res.AddRange(digits.Select(x => x + 1));
        }
        else
        {
            res.Add(62 - exp);
            res.AddRange(digits.Select(x => 101 - x));
            if (digits.Count < 20) res.Add(102);
        }
        return res.ToArray();
    }

    // ===================== 集計関数 =====================
    object Aggregate(FuncCall f, Scope gs)
    {
        var rows = gs.GroupRows ?? new List<Scope>();
        if (f.Name == "COUNT" && f.Star) return (decimal)rows.Count;
        var arg = f.Args.Count > 0 ? f.Args[0] : null;
        if (arg == null) throw Ora.E(909, "invalid number of arguments");
        var vals = new List<object>();
        var rowScopes = new List<Scope>();
        foreach (var r in rows)
        {
            var v = Val.Norm(Eval(arg, r));
            if (v == null && f.Name != "JSON_ARRAYAGG") continue;
            vals.Add(v);
            rowScopes.Add(r);
        }
        if (f.Distinct)
        {
            var dv = new List<object>();
            foreach (var v in vals) if (!dv.Any(x => Val.Equal(x, v, Session))) dv.Add(v);
            vals = dv;
        }
        switch (f.Name)
        {
            case "COUNT": return (decimal)vals.Count;
            case "SUM":
                if (vals.Count == 0) return null;
                if (vals.Any(v => v is double)) return vals.Sum(Val.ToDouble);
                return vals.Aggregate(0m, (a, v) => a + Val.ToDecimal(v));
            case "AVG":
                if (vals.Count == 0) return null;
                if (vals.Any(v => v is double)) return vals.Average(Val.ToDouble);
                return RoundSig(vals.Aggregate(0m, (a, v) => a + Val.ToDecimal(v)) / vals.Count);
            case "MIN": case "MAX":
            {
                if (vals.Count == 0) return null;
                object best = vals[0];
                foreach (var v in vals.Skip(1))
                {
                    int c = Val.Compare(v, best, Session);
                    if (f.Name == "MIN" ? c < 0 : c > 0) best = v;
                }
                return best;
            }
            case "ANY_VALUE": return vals.FirstOrDefault();
            case "MEDIAN":
            {
                if (vals.Count == 0) return null;
                var ds = vals.Select(Val.ToDecimal).OrderBy(x => x).ToList();
                return ds.Count % 2 == 1 ? ds[ds.Count / 2] : (ds[ds.Count / 2 - 1] + ds[ds.Count / 2]) / 2;
            }
            case "STDDEV": case "VARIANCE": case "STDDEV_POP": case "VAR_POP":
            {
                if (vals.Count == 0) return null;
                var ds = vals.Select(Val.ToDouble).ToList();
                bool pop = f.Name.EndsWith("_POP");
                if (ds.Count == 1 && !pop) return 0m;
                var mean = ds.Average();
                var var = ds.Sum(x => (x - mean) * (x - mean)) / (pop ? ds.Count : ds.Count - 1);
                return ToDec(f.Name.StartsWith("STDDEV") ? Math.Sqrt(var) : var);
            }
            case "LISTAGG":
            {
                var sep = f.Args.Count > 1 ? Val.ToStr(Eval(f.Args[1], gs), Session) ?? "" : "";
                IEnumerable<(object V, Scope S)> items = vals.Zip(rowScopes);
                if (f.WithinGroup != null && f.WithinGroup.Count > 0)
                    items = SortByOrderItems(items.ToList(), x => x.S, f.WithinGroup);
                var r = string.Join(sep, items.Select(x => Val.ToStr(x.V, Session)));
                if (Val.ByteLen(r) > 4000) throw Ora.E(1489, "result of string concatenation is too long");
                return r.Length == 0 ? null : r;
            }
            case "JSON_ARRAYAGG":
            {
                var arr = new JsonArray();
                foreach (var v in vals) arr.Add(JsonUtil.ToNode(v));
                return new OraJson(JsonUtil.ToText(arr));
            }
            case "BOOLEAN_AND": return vals.Count == 0 ? null : vals.All(v => Val.ToBool(v) == true);
            case "BOOLEAN_OR": return vals.Count == 0 ? null : vals.Any(v => Val.ToBool(v) == true);
            case "COLLECT": case "CHECKSUM": return (decimal)vals.Count;
        }
        throw Ora.E(904, $"\"{f.Name}\": invalid identifier");
    }

    List<T> SortByOrderItems<T>(List<T> items, Func<T, Scope> scopeOf, List<OrderItem> order)
    {
        var keys = items.Select(it => order.Select(o => Val.Norm(Eval(o.Expr, scopeOf(it)))).ToArray()).ToList();
        var idx = Enumerable.Range(0, items.Count).ToList();
        idx.Sort((a, b) =>
        {
            for (int i = 0; i < order.Count; i++)
            {
                int c = CompareForSort(keys[a][i], keys[b][i], order[i]);
                if (c != 0) return c;
            }
            return a.CompareTo(b);
        });
        return idx.Select(i => items[i]).ToList();
    }

    int CompareForSort(object x, object y, OrderItem o)
    {
        bool nullsFirst = o.NullsFirst ?? o.Desc; // Oracle: 昇順では NULL が最後、降順では最初
        if (x == null && y == null) return 0;
        if (x == null) return nullsFirst ? -1 : 1;
        if (y == null) return nullsFirst ? 1 : -1;
        int c = Val.Compare(x, y, Session);
        return o.Desc ? -c : c;
    }
}

/// <summary>TO_CHAR(数値, 書式) の数値書式モデル。</summary>
public static class NumFmt
{
    public static string Format(decimal v, string fmt)
    {
        var f = fmt.ToUpperInvariant();
        bool fm = f.StartsWith("FM");
        if (fm) f = f.Substring(2);
        if (f.Contains('X'))
        {
            var hex = ((long)Math.Round(v)).ToString("X");
            return fm ? hex : hex.PadLeft(f.Length + 1);
        }
        if (f.EndsWith("EEEE"))
        {
            var core = f.Substring(0, f.Length - 4);
            int dec = core.Contains('.') ? core.Length - core.IndexOf('.') - 1 : 0;
            var s = v.ToString((dec > 0 ? "0." + new string('0', dec) : "0") + "E+00", CultureInfo.InvariantCulture);
            return fm ? s : (v < 0 ? s : " " + s);
        }
        bool dollar = f.Contains('$'), local = f.Contains('L');
        bool mi = f.EndsWith("MI"), pr = f.EndsWith("PR");
        bool sLead = f.StartsWith("S"), sTrail = !sLead && f.EndsWith("S");
        var body = f.Replace("$", "").Replace("L", "").Replace("MI", "").Replace("PR", "").Trim('S').Replace("G", ",").Replace("D", ".").Replace("B", "");
        int dot = body.IndexOf('.');
        string intPart = dot >= 0 ? body.Substring(0, dot) : body;
        string fracPart = dot >= 0 ? body.Substring(dot + 1) : "";
        int fracDigits = fracPart.Count(c => c == '9' || c == '0');
        var abs = Math.Round(Math.Abs(v), fracDigits, MidpointRounding.AwayFromZero);
        var digitsStr = abs.ToString("F" + fracDigits, CultureInfo.InvariantCulture);
        var ip = digitsStr.Split('.')[0];
        var fp = fracDigits > 0 ? digitsStr.Split('.')[1] : "";
        int intSlots = intPart.Count(c => c == '9' || c == '0');
        if (ip == "0")
        {
            int firstZero = intPart.IndexOf('0');
            ip = firstZero >= 0 ? "0" : "";
        }
        if (ip.Length > intSlots) return new string('#', fmt.Length + 1 - (fm ? 2 : 0));
        // 整数部を書式に当てはめる
        var sb = new StringBuilder();
        int di = ip.Length - 1;
        int zeroFrom = intPart.IndexOf('0');
        for (int i = intPart.Length - 1; i >= 0; i--)
        {
            char c = intPart[i];
            if (c == '9' || c == '0')
            {
                if (di >= 0) sb.Insert(0, ip[di--]);
                else if (zeroFrom >= 0 && i >= zeroFrom) sb.Insert(0, '0');
                else sb.Insert(0, ' ');
            }
            else if (c == ',')
            {
                if (di >= 0 || (zeroFrom >= 0 && i > zeroFrom)) sb.Insert(0, ',');
                else sb.Insert(0, ' ');
            }
        }
        var intStr = sb.ToString();
        var res = intStr + (dot >= 0 ? "." + fp : "");
        string trimmed = res.TrimStart(' ');
        int lead = res.Length - trimmed.Length;
        string cur = dollar ? "$" : local ? "$" : "";
        string sign = v < 0 ? "-" : (sLead || sTrail ? "+" : "");
        string outp;
        if (mi) outp = new string(' ', lead) + cur + trimmed + (v < 0 ? "-" : " ");
        else if (pr) outp = new string(' ', lead) + (v < 0 ? "<" + cur + trimmed + ">" : " " + cur + trimmed + " ");
        else if (sTrail) outp = new string(' ', lead) + cur + trimmed + sign;
        else outp = new string(' ', lead) + (sLead ? sign : (v < 0 ? "-" : " ")) + cur + trimmed;
        return fm ? outp.Trim() : outp;
    }

    public static decimal Parse(string s, string fmt)
    {
        var t = s.Trim().Replace(",", "").Replace("$", "");
        if (t.EndsWith("-")) t = "-" + t.TrimEnd('-');
        if (t.StartsWith("<") && t.EndsWith(">")) t = "-" + t.Trim('<', '>');
        if (fmt.ToUpperInvariant().Contains('X')) return long.Parse(t, NumberStyles.HexNumber);
        if (!decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) throw Ora.InvalidNumber(s);
        return d;
    }
}

/// <summary>
/// 学習用の簡易埋め込みモデル(DEMO_MODEL)。実際の ONNX モデルの代わりに、
/// 単語を意味グループ(動物・果物・乗り物・データベース・天気)の軸へ写像して 8 次元ベクトルを作る。
/// </summary>
public static class ToyEmbedding
{
    public const string ModelName = "DEMO_MODEL";
    static readonly (string Axis, string[] Words)[] Axes =
    {
        ("animal", new[] { "犬", "猫", "dog", "cat", "ペット", "pet", "動物", "animal", "ライオン", "lion", "鳥", "bird", "子犬", "puppy", "子猫", "kitten" }),
        ("fruit", new[] { "りんご", "リンゴ", "apple", "みかん", "orange", "バナナ", "banana", "果物", "fruit", "ぶどう", "grape", "いちご", "strawberry" }),
        ("vehicle", new[] { "車", "car", "自動車", "電車", "train", "バス", "bus", "自転車", "bicycle", "飛行機", "airplane", "乗り物", "vehicle", "トラック", "truck" }),
        ("database", new[] { "データベース", "database", "oracle", "sql", "表", "table", "索引", "index", "バックアップ", "backup", "トランザクション", "transaction", "db" }),
        ("weather", new[] { "雨", "rain", "晴れ", "sunny", "雪", "snow", "天気", "weather", "台風", "typhoon", "曇り", "cloudy" }),
        ("food", new[] { "ラーメン", "ramen", "寿司", "sushi", "料理", "cooking", "カレー", "curry", "パン", "bread", "食事", "meal" }),
        ("sport", new[] { "野球", "baseball", "サッカー", "soccer", "テニス", "tennis", "スポーツ", "sport", "走る", "run", "泳ぐ", "swim" }),
        ("emotion", new[] { "嬉しい", "happy", "悲しい", "sad", "楽しい", "fun", "怒る", "angry", "かわいい", "cute", "好き", "love" }),
    };

    public static OraVector Embed(string text)
    {
        var v = new double[Axes.Length];
        if (!string.IsNullOrEmpty(text))
        {
            var lower = text.ToLowerInvariant();
            for (int i = 0; i < Axes.Length; i++)
                foreach (var w in Axes[i].Words)
                    if (lower.Contains(w.ToLowerInvariant())) v[i] += 1.0;
            // どの軸にも当たらない語は文字コードから小さな値を作る(ゼロベクトル回避)
            if (v.All(x => x == 0))
            {
                int h = 0;
                foreach (var ch in text) h = h * 31 + ch;
                for (int i = 0; i < v.Length; i++) v[i] = ((h >> (i * 3)) & 7) / 20.0 + 0.05;
            }
        }
        var norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (int i = 0; i < v.Length; i++) v[i] = Math.Round(v[i] / norm, 6);
        return new OraVector(v.Select(x => (double)(float)x).ToArray(), "FLOAT32");
    }

    public static IEnumerable<string> AxisNames => Axes.Select(a => a.Axis);
}
