using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OracleSim.Engine;

/// <summary>AI Vector Search 用の VECTOR 演算。</summary>
public static class Vectors
{
    public static OraVector Parse(string text, string format = "FLOAT32")
    {
        var t = text.Trim();
        if (!t.StartsWith('[') || !t.EndsWith(']'))
            throw Ora.E(51805, $"Invalid vector text: '{Trunc(text)}'");
        var body = t.Substring(1, t.Length - 2).Trim();
        if (body.Length == 0) throw Ora.E(51805, $"Invalid vector text: '{Trunc(text)}'");
        var parts = body.Split(',');
        var vals = new double[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out vals[i]))
                throw Ora.E(51805, $"Invalid vector text: '{Trunc(text)}'");
            if (format == "INT8")
            {
                if (vals[i] < -128 || vals[i] > 127 || vals[i] != Math.Floor(vals[i]))
                    throw Ora.E(51806, "Vector column is not properly formatted (dimension value " + (i + 1) + " is outside the allowed precision range).");
            }
            else if (format == "FLOAT32") vals[i] = (float)vals[i];
        }
        return new OraVector(vals, format);
    }

    static string Trunc(string s) => s.Length > 40 ? s.Substring(0, 40) : s;

    public static double Distance(OraVector a, OraVector b, string metric)
    {
        if (a.Values.Length != b.Values.Length)
            throw Ora.E(51808, $"Vector dimension count must match the dimension count specified in the column definition (actual: {b.Values.Length}, required: {a.Values.Length}).");
        var x = a.Values; var y = b.Values;
        switch ((metric ?? "COSINE").ToUpperInvariant())
        {
            case "COSINE":
            {
                double dot = 0, na = 0, nb = 0;
                for (int i = 0; i < x.Length; i++) { dot += x[i] * y[i]; na += x[i] * x[i]; nb += y[i] * y[i]; }
                if (na == 0 || nb == 0) return double.NaN;
                return 1 - dot / (Math.Sqrt(na) * Math.Sqrt(nb));
            }
            case "EUCLIDEAN": case "L2":
            {
                double s = 0; for (int i = 0; i < x.Length; i++) s += (x[i] - y[i]) * (x[i] - y[i]);
                return Math.Sqrt(s);
            }
            case "EUCLIDEAN_SQUARED": case "L2_SQUARED":
            {
                double s = 0; for (int i = 0; i < x.Length; i++) s += (x[i] - y[i]) * (x[i] - y[i]);
                return s;
            }
            case "DOT": case "INNER_PRODUCT":
            {
                double s = 0; for (int i = 0; i < x.Length; i++) s += x[i] * y[i];
                return -s;
            }
            case "MANHATTAN": case "L1":
            {
                double s = 0; for (int i = 0; i < x.Length; i++) s += Math.Abs(x[i] - y[i]);
                return s;
            }
            case "HAMMING":
            {
                double s = 0; for (int i = 0; i < x.Length; i++) if (x[i] != y[i]) s++;
                return s;
            }
            case "JACCARD":
            {
                double inter = 0, uni = 0;
                for (int i = 0; i < x.Length; i++)
                {
                    bool bx = x[i] != 0, by = y[i] != 0;
                    if (bx && by) inter++;
                    if (bx || by) uni++;
                }
                return uni == 0 ? 0 : 1 - inter / uni;
            }
            default: throw Ora.E(51801, $"Invalid distance metric {metric} specified.");
        }
    }

    public static double Norm(OraVector v)
    {
        double s = 0; foreach (var d in v.Values) s += d * d;
        return Math.Sqrt(s);
    }
}

/// <summary>JSON 型の簡易処理(正規化・パス評価)。</summary>
public static class JsonUtil
{
    static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };
    static readonly JsonSerializerOptions Pretty = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public static JsonNode ParseNode(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { throw Ora.E(40441, "JSON syntax error"); }
    }

    public static string Normalize(string text)
    {
        var n = ParseNode(text);
        return n == null ? "null" : n.ToJsonString(Compact);
    }

    public static string ToText(JsonNode n, bool pretty = false) =>
        n == null ? "null" : n.ToJsonString(pretty ? Pretty : Compact);

    public static string Scalar(object v) => v switch
    {
        null => "null",
        string s => JsonValue.Create(s).ToJsonString(Compact),
        bool b => b ? "true" : "false",
        OraJson j => j.Text,
        _ when Val.IsNumber(v) => Val.ToStr(v),
        _ => JsonValue.Create(Val.ToStr(v)).ToJsonString(Compact)
    };

    public static JsonNode ToNode(object v) => v switch
    {
        null => null,
        OraJson j => ParseNode(j.Text),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        decimal d => JsonValue.Create(d),
        double db => JsonValue.Create(db),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        _ => JsonValue.Create(Val.ToStr(v))
    };

    /// <summary>$.a.b[0] 形式の単純な SQL/JSON パスを評価する。</summary>
    public static JsonNode Eval(JsonNode root, string path)
    {
        var p = path.Trim();
        if (!p.StartsWith('$')) throw Ora.E(40597, $"JSON path expression syntax error ('{path}')");
        var cur = root;
        int i = 1;
        while (i < p.Length && cur != null)
        {
            if (p[i] == '.')
            {
                i++;
                int st = i;
                if (i < p.Length && p[i] == '"')
                {
                    int e = p.IndexOf('"', i + 1);
                    var key = p.Substring(i + 1, e - i - 1);
                    i = e + 1;
                    cur = cur is JsonObject o ? o[key] : null;
                }
                else
                {
                    while (i < p.Length && p[i] != '.' && p[i] != '[') i++;
                    var key = p.Substring(st, i - st);
                    cur = cur is JsonObject o ? FindKey(o, key) : null;
                }
            }
            else if (p[i] == '[')
            {
                int e = p.IndexOf(']', i);
                var idx = p.Substring(i + 1, e - i - 1).Trim();
                i = e + 1;
                if (cur is JsonArray a)
                {
                    if (idx == "*") continue;
                    if (idx.Equals("last", StringComparison.OrdinalIgnoreCase)) cur = a.Count > 0 ? a[a.Count - 1] : null;
                    else if (int.TryParse(idx, out var k)) cur = k < a.Count ? a[k] : null;
                    else cur = null;
                }
                else if (idx == "0") { /* 非配列に [0] は自身 */ }
                else cur = null;
            }
            else i++;
        }
        return cur;
    }

    static JsonNode FindKey(JsonObject o, string key)
    {
        if (o.TryGetPropertyValue(key, out var v)) return v;
        return null;
    }

    /// <summary>JSON ノードを SQL スカラー値にする(JSON_VALUE)。</summary>
    public static object ToScalar(JsonNode n)
    {
        if (n is JsonValue v)
        {
            var el = v.GetValue<JsonElement>();
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.GetDecimal(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };
        }
        return null;
    }
}
