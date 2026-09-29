using System.Globalization;
using System.Text;

namespace OracleSim.Engine;

public enum TypeKind
{
    Unknown, Number, BinaryFloat, BinaryDouble, Varchar2, NVarchar2, Char, NChar, Clob, NClob, Blob, Raw,
    Date, Timestamp, TimestampTz, TimestampLtz, IntervalDS, IntervalYM, Boolean, Vector, Json, Rowid, Long
}

/// <summary>列や式のデータ型。</summary>
public sealed class DataType
{
    public TypeKind Kind { get; init; }
    public int? Length { get; init; }      // VARCHAR2/CHAR/RAW 長
    public bool CharSemantics { get; init; }
    public int? Precision { get; init; }   // NUMBER 精度
    public int? Scale { get; init; }
    public int? FracDigits { get; init; }  // TIMESTAMP 秒小数桁
    public int? VectorDims { get; init; }  // null = 任意(*)
    public string VectorFormat { get; init; } // FLOAT32/FLOAT64/INT8/BINARY/null=任意
    public bool VectorSparse { get; init; }
    public string DomainName { get; init; }

    public static readonly DataType Number = new() { Kind = TypeKind.Number };
    public static readonly DataType Varchar = new() { Kind = TypeKind.Varchar2, Length = 4000 };
    public static readonly DataType Date = new() { Kind = TypeKind.Date };
    public static readonly DataType Timestamp = new() { Kind = TypeKind.Timestamp, FracDigits = 6 };
    public static readonly DataType TimestampTz = new() { Kind = TypeKind.TimestampTz, FracDigits = 6 };
    public static readonly DataType Boolean = new() { Kind = TypeKind.Boolean };
    public static readonly DataType Unknown = new() { Kind = TypeKind.Unknown };
    public static readonly DataType Json = new() { Kind = TypeKind.Json };
    public static readonly DataType Clob = new() { Kind = TypeKind.Clob };
    public static readonly DataType BinaryDouble = new() { Kind = TypeKind.BinaryDouble };
    public static readonly DataType Rowid = new() { Kind = TypeKind.Rowid };
    public static DataType Str(int len) => new() { Kind = TypeKind.Varchar2, Length = Math.Max(1, len) };

    public bool IsString => Kind is TypeKind.Varchar2 or TypeKind.NVarchar2 or TypeKind.Char or TypeKind.NChar
        or TypeKind.Clob or TypeKind.NClob or TypeKind.Long or TypeKind.Rowid;
    public bool IsNumeric => Kind is TypeKind.Number or TypeKind.BinaryFloat or TypeKind.BinaryDouble;
    public bool IsDate => Kind is TypeKind.Date or TypeKind.Timestamp or TypeKind.TimestampTz or TypeKind.TimestampLtz;

    /// <summary>DESC や USER_TAB_COLUMNS に出る型名。</summary>
    public string Display()
    {
        switch (Kind)
        {
            case TypeKind.Number:
                if (Precision == null && Scale == null) return "NUMBER";
                if (Precision == null) return Scale == 0 ? "NUMBER(38)" : $"NUMBER(38,{Scale})";
                return Scale is null or 0 ? $"NUMBER({Precision})" : $"NUMBER({Precision},{Scale})";
            case TypeKind.Varchar2: return $"VARCHAR2({Length}{(CharSemantics ? " CHAR" : "")})";
            case TypeKind.NVarchar2: return $"NVARCHAR2({Length})";
            case TypeKind.Char: return $"CHAR({Length}{(CharSemantics ? " CHAR" : "")})";
            case TypeKind.NChar: return $"NCHAR({Length})";
            case TypeKind.Raw: return $"RAW({Length})";
            case TypeKind.Timestamp: return $"TIMESTAMP({FracDigits ?? 6})";
            case TypeKind.TimestampTz: return $"TIMESTAMP({FracDigits ?? 6}) WITH TIME ZONE";
            case TypeKind.TimestampLtz: return $"TIMESTAMP({FracDigits ?? 6}) WITH LOCAL TIME ZONE";
            case TypeKind.BinaryFloat: return "BINARY_FLOAT";
            case TypeKind.BinaryDouble: return "BINARY_DOUBLE";
            case TypeKind.IntervalDS: return "INTERVAL DAY(2) TO SECOND(6)";
            case TypeKind.IntervalYM: return "INTERVAL YEAR(2) TO MONTH";
            case TypeKind.Vector:
                return $"VECTOR({(VectorDims?.ToString() ?? "*")}, {VectorFormat ?? "*"}{(VectorSparse ? ", SPARSE" : ", DENSE")})";
            default: return Kind.ToString().ToUpperInvariant();
        }
    }

    /// <summary>USER_TAB_COLUMNS.DATA_TYPE 相当(長さを含まない名前)。</summary>
    public string BaseName() => Kind switch
    {
        TypeKind.Varchar2 => "VARCHAR2", TypeKind.NVarchar2 => "NVARCHAR2", TypeKind.Char => "CHAR",
        TypeKind.NChar => "NCHAR", TypeKind.Timestamp => $"TIMESTAMP({FracDigits ?? 6})",
        TypeKind.TimestampTz => $"TIMESTAMP({FracDigits ?? 6}) WITH TIME ZONE",
        TypeKind.BinaryDouble => "BINARY_DOUBLE", TypeKind.BinaryFloat => "BINARY_FLOAT",
        _ => Kind.ToString().ToUpperInvariant()
    };

    /// <summary>DATA_LENGTH 相当。</summary>
    public int DataLength() => Kind switch
    {
        TypeKind.Number => 22, TypeKind.Date => 7, TypeKind.Timestamp => 11, TypeKind.TimestampTz => 13,
        TypeKind.Varchar2 or TypeKind.Char or TypeKind.Raw => (Length ?? 1) * (CharSemantics ? 4 : 1),
        TypeKind.NVarchar2 or TypeKind.NChar => (Length ?? 1) * 2,
        TypeKind.Boolean => 1, TypeKind.BinaryDouble => 8, TypeKind.BinaryFloat => 4,
        TypeKind.Clob or TypeKind.Blob or TypeKind.Json or TypeKind.Vector => 4000,
        _ => 0
    };

    public override string ToString() => Display();
}

/// <summary>TIMESTAMP 値(DATE と区別するため)。</summary>
public sealed record OraTimestamp(DateTime Value, TimeSpan? Offset = null) : IComparable<OraTimestamp>
{
    public int CompareTo(OraTimestamp other) => Value.CompareTo(other.Value);
}

/// <summary>INTERVAL DAY TO SECOND。</summary>
public sealed record OraInterval(TimeSpan Value);

/// <summary>VECTOR 値。</summary>
public sealed class OraVector
{
    public double[] Values { get; }
    public string Format { get; }
    public OraVector(double[] values, string format = "FLOAT32") { Values = values; Format = format; }
    public override string ToString()
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < Values.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Format is "INT8" or "BINARY"
                ? ((long)Values[i]).ToString(CultureInfo.InvariantCulture)
                : Values[i].ToString("0.0#######E+000", CultureInfo.InvariantCulture));
        }
        return sb.Append(']').ToString();
    }
}

/// <summary>JSON 型の値(テキストで保持)。</summary>
public sealed class OraJson
{
    public string Text { get; }
    public OraJson(string text) { Text = text; }
    public override string ToString() => Text;
}

/// <summary>値の比較・変換・表示の共通処理。Oracle の暗黙変換規則に近づけている。</summary>
public static class Val
{
    public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Oracle では長さ 0 の文字列は NULL。</summary>
    public static object Norm(object v) => v is string s && s.Length == 0 ? null : v;

    public static bool IsNull(object v) => v == null || (v is string s && s.Length == 0);

    public static decimal ToDecimal(object v)
    {
        switch (v)
        {
            case decimal d: return d;
            case int i: return i;
            case long l: return l;
            case double db:
                if (double.IsNaN(db) || double.IsInfinity(db)) throw Ora.E(1426, "numeric overflow");
                return (decimal)db;
            case float f: return (decimal)f;
            case bool b: return b ? 1 : 0;
            case string s:
                var t = s.Trim();
                if (decimal.TryParse(t, NumberStyles.Float, Inv, out var r)) return r;
                throw Ora.InvalidNumber(s);
            default: throw Ora.InconsistentTypes("NUMBER", TypeName(v));
        }
    }

    public static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        decimal m => (double)m,
        _ => (double)ToDecimal(v)
    };

    public static bool IsNumber(object v) => v is decimal or int or long or double or float;

    public static string TypeName(object v) => v switch
    {
        null => "NULL",
        decimal or int or long => "NUMBER",
        double => "BINARY_DOUBLE",
        string => "CHAR",
        DateTime => "DATE",
        OraTimestamp => "TIMESTAMP",
        bool => "BOOLEAN",
        OraVector => "VECTOR",
        OraJson => "JSON",
        _ => v.GetType().Name.ToUpperInvariant()
    };

    public static DataType TypeOf(object v) => v switch
    {
        null => DataType.Unknown,
        decimal or int or long => DataType.Number,
        double => DataType.BinaryDouble,
        string s => DataType.Str(Encoding.UTF8.GetByteCount(s)),
        DateTime => DataType.Date,
        OraTimestamp t => t.Offset != null ? DataType.TimestampTz : DataType.Timestamp,
        bool => DataType.Boolean,
        OraVector ov => new DataType { Kind = TypeKind.Vector, VectorDims = ov.Values.Length, VectorFormat = ov.Format },
        OraJson => DataType.Json,
        _ => DataType.Unknown
    };

    /// <summary>NULL を含まない 2 値の比較。NLS_SORT=BINARY 相当。</summary>
    public static int Compare(object a, object b, Session s = null)
    {
        if (IsNumber(a) && IsNumber(b))
        {
            if (a is double || b is double) return ToDouble(a).CompareTo(ToDouble(b));
            return ToDecimal(a).CompareTo(ToDecimal(b));
        }
        if (a is string sa && b is string sb) return CompareStrings(sa, sb);
        if (IsNumber(a) && b is string) return ToDecimal(a).CompareTo(ToDecimal(b));
        if (a is string && IsNumber(b)) return ToDecimal(a).CompareTo(ToDecimal(b));
        if (IsDateLike(a) || IsDateLike(b))
            return ToDateTime(a, s).CompareTo(ToDateTime(b, s));
        if (a is bool ba && b is bool bb) return ba.CompareTo(bb);
        if (a is OraVector || b is OraVector) throw Ora.E(22848, "cannot use VECTOR type as comparison key");
        if (a is OraJson ja && b is OraJson jb) return string.CompareOrdinal(ja.Text, jb.Text);
        return string.CompareOrdinal(ToStr(a, s), ToStr(b, s));
    }

    static int CompareStrings(string a, string b)
    {
        // バイナリ比較(UTF-8 のバイト順と同じになるようにコードポイント順で比較)
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            int ca = char.ConvertToUtf32(a, i), cb = char.ConvertToUtf32(b, j);
            if (ca != cb) return ca < cb ? -1 : 1;
            i += char.IsSurrogatePair(a, i) ? 2 : 1;
            j += char.IsSurrogatePair(b, j) ? 2 : 1;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    public static bool IsDateLike(object v) => v is DateTime or OraTimestamp;

    public static bool Equal(object a, object b, Session s = null) =>
        !IsNull(a) && !IsNull(b) && Compare(a, b, s) == 0;

    public static DateTime ToDateTime(object v, Session s = null) => v switch
    {
        DateTime d => d,
        OraTimestamp t => t.Value,
        string str => DateFmt.Parse(str, s?.NlsDateFormat ?? "DD-MON-RR", s),
        _ => throw Ora.InconsistentTypes("DATE", TypeName(v))
    };

    /// <summary>暗黙の文字列変換(NLS 設定を使用)。</summary>
    public static string ToStr(object v, Session s = null)
    {
        switch (v)
        {
            case null: return null;
            case string str: return str;
            case decimal d: return NumToString(d);
            case int i: return i.ToString(Inv);
            case long l: return l.ToString(Inv);
            case double db: return DoubleToString(db);
            case DateTime dt: return DateFmt.Format(dt, s?.NlsDateFormat ?? "DD-MON-RR");
            case OraTimestamp ts:
                return ts.Offset != null
                    ? DateFmt.Format(ts.Value, s?.NlsTimestampTzFormat ?? "DD-MON-RR HH.MI.SSXFF AM TZR", ts.Offset)
                    : DateFmt.Format(ts.Value, s?.NlsTimestampFormat ?? "DD-MON-RR HH.MI.SSXFF AM");
            case bool b: return b ? "TRUE" : "FALSE";
            case OraVector vec: return vec.ToString();
            case OraJson j: return j.Text;
            case OraInterval iv:
                return $"{(iv.Value < TimeSpan.Zero ? "-" : "+")}{Math.Abs(iv.Value.Days):D2} {Math.Abs(iv.Value.Hours):D2}:{Math.Abs(iv.Value.Minutes):D2}:{Math.Abs(iv.Value.Seconds):D2}.{Math.Abs(iv.Value.Milliseconds) * 1000:D6}";
            default: return v.ToString();
        }
    }

    /// <summary>NUMBER を TO_CHAR 既定と同じ形(0.5 → .5)で文字列化。</summary>
    public static string NumToString(decimal d)
    {
        if (d == 0) return "0";
        var s = d.ToString(Inv);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        if (s.StartsWith("0.")) s = s.Substring(1);
        else if (s.StartsWith("-0.")) s = "-" + s.Substring(2);
        return s;
    }

    public static string DoubleToString(double d)
    {
        if (double.IsPositiveInfinity(d)) return "Inf";
        if (double.IsNegativeInfinity(d)) return "-Inf";
        if (double.IsNaN(d)) return "Nan";
        return d.ToString("0.0###############E+000", Inv);
    }

    /// <summary>条件式の真偽(NULL は UNKNOWN = null)。</summary>
    public static bool? ToBool(object v)
    {
        switch (v)
        {
            case null: return null;
            case bool b: return b;
            case string s:
                var u = s.Trim().ToUpperInvariant();
                if (u is "TRUE" or "YES" or "ON" or "1" or "T" or "Y") return true;
                if (u is "FALSE" or "NO" or "OFF" or "0" or "F" or "N") return false;
                throw Ora.E(61800, "invalid boolean value");
            default:
                if (IsNumber(v)) return ToDecimal(v) != 0;
                throw Ora.InconsistentTypes("BOOLEAN", TypeName(v));
        }
    }

    public static int ByteLen(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>列の型に合わせて値を変換・検証する(INSERT/UPDATE 時)。</summary>
    public static object Coerce(object v, DataType t, Session s, string schema, string table, string col)
    {
        v = Norm(v);
        if (v == null) return null;
        switch (t.Kind)
        {
            case TypeKind.Number:
            {
                var d = ToDecimal(v);
                if (t.Scale != null) d = Math.Round(d, Math.Max(0, t.Scale.Value), MidpointRounding.AwayFromZero);
                if (t.Precision != null)
                {
                    int intDigits = t.Precision.Value - (t.Scale ?? 0);
                    var abs = Math.Abs(Math.Truncate(d));
                    if (abs >= Pow10(intDigits)) throw Ora.PrecisionTooLarge();
                }
                return d;
            }
            case TypeKind.BinaryDouble: case TypeKind.BinaryFloat: return ToDouble(v);
            case TypeKind.Varchar2: case TypeKind.NVarchar2: case TypeKind.Char: case TypeKind.NChar:
            case TypeKind.Clob: case TypeKind.NClob: case TypeKind.Long:
            {
                var str = v is string ss ? ss : ToStr(v, s);
                if (t.Kind is TypeKind.Char or TypeKind.NChar && t.Length != null && str.Length < t.Length)
                    str = str.PadRight(t.Length.Value);
                if (t.Length != null && t.Kind is not (TypeKind.Clob or TypeKind.NClob or TypeKind.Long))
                {
                    int actual = (t.CharSemantics || t.Kind is TypeKind.NVarchar2 or TypeKind.NChar) ? str.Length : ByteLen(str);
                    if (actual > t.Length) throw Ora.ValueTooLarge(schema, table, col, actual, t.Length.Value);
                }
                return str;
            }
            case TypeKind.Date:
                return v switch { DateTime d => d, OraTimestamp ts => ts.Value, _ => ToDateTime(v, s) };
            case TypeKind.Timestamp: case TypeKind.TimestampLtz:
                return v switch
                {
                    OraTimestamp ts => new OraTimestamp(ts.Value),
                    DateTime d => new OraTimestamp(d),
                    string str => new OraTimestamp(DateFmt.Parse(str, s?.NlsTimestampFormat ?? "DD-MON-RR HH.MI.SSXFF AM", s)),
                    _ => throw Ora.InconsistentTypes("TIMESTAMP", TypeName(v))
                };
            case TypeKind.TimestampTz:
                return v switch
                {
                    OraTimestamp ts => ts.Offset != null ? ts : new OraTimestamp(ts.Value, TimeZoneInfo.Local.GetUtcOffset(ts.Value)),
                    DateTime d => new OraTimestamp(d, TimeZoneInfo.Local.GetUtcOffset(d)),
                    _ => throw Ora.InconsistentTypes("TIMESTAMP WITH TIME ZONE", TypeName(v))
                };
            case TypeKind.Boolean:
                return ToBool(v);
            case TypeKind.Vector:
            {
                var vec = v switch
                {
                    OraVector ov => ov,
                    string str => Vectors.Parse(str, t.VectorFormat ?? "FLOAT32"),
                    _ => throw Ora.InconsistentTypes("VECTOR", TypeName(v))
                };
                if (t.VectorDims != null && vec.Values.Length != t.VectorDims)
                    throw Ora.E(51803, $"Vector dimension count must match the dimension count specified in the column definition (expected {t.VectorDims} dimensions, specified {vec.Values.Length} dimensions).");
                return t.VectorFormat != null && vec.Format != t.VectorFormat ? new OraVector(vec.Values, t.VectorFormat) : vec;
            }
            case TypeKind.Json:
                return v switch
                {
                    OraJson j => j,
                    string str => new OraJson(JsonUtil.Normalize(str)),
                    _ => new OraJson(JsonUtil.Scalar(v))
                };
            case TypeKind.Raw: case TypeKind.Blob:
                return v is string rs ? rs.ToUpperInvariant() : ToStr(v, s);
            default:
                return v;
        }
    }

    static decimal Pow10(int n)
    {
        decimal r = 1;
        for (int i = 0; i < n && i < 28; i++) r *= 10;
        return n >= 28 ? decimal.MaxValue : r;
    }
}
