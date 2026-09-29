using System.Globalization;
using System.Text;

namespace OracleSim.Engine;

/// <summary>Oracle の日付書式モデル(DD-MON-RR など)による整形と解析。NLS_DATE_LANGUAGE=AMERICAN 相当。</summary>
public static class DateFmt
{
    static readonly string[] Months = { "JANUARY", "FEBRUARY", "MARCH", "APRIL", "MAY", "JUNE", "JULY", "AUGUST", "SEPTEMBER", "OCTOBER", "NOVEMBER", "DECEMBER" };
    static readonly string[] Days = { "SUNDAY", "MONDAY", "TUESDAY", "WEDNESDAY", "THURSDAY", "FRIDAY", "SATURDAY" };

    static readonly string[] Elements =
    {
        "YYYY", "RRRR", "YYY", "YY", "RR", "Y", "MONTH", "MON", "MM", "DDD", "DAY", "DD", "DY", "D",
        "HH24", "HH12", "HH", "MI", "SSSSS", "SS", "FF9", "FF8", "FF7", "FF6", "FF5", "FF4", "FF3", "FF2", "FF1", "FF", "X",
        "AM", "PM", "A.M.", "P.M.", "TZR", "TZH", "TZM", "Q", "WW", "IW", "J", "FM", "TH", "SP"
    };

    static List<string> Tokenize(string fmt)
    {
        var list = new List<string>();
        int i = 0;
        while (i < fmt.Length)
        {
            if (fmt[i] == '"')
            {
                int j = fmt.IndexOf('"', i + 1);
                if (j < 0) j = fmt.Length - 1;
                list.Add("\"" + fmt.Substring(i + 1, Math.Max(0, j - i - 1)));
                i = j + 1;
                continue;
            }
            string match = null;
            foreach (var e in Elements)
                if (i + e.Length <= fmt.Length && string.Compare(fmt, i, e, 0, e.Length, StringComparison.OrdinalIgnoreCase) == 0)
                { match = fmt.Substring(i, e.Length); break; }
            if (match != null) { list.Add(match); i += match.Length; }
            else { list.Add("\"" + fmt[i]); i++; }
        }
        return list;
    }

    static string Cased(string word, string pattern)
    {
        // MON→JAN, Mon→Jan, mon→jan
        if (pattern.Length >= 2 && char.IsUpper(pattern[0]) && char.IsLower(pattern[1]))
            return word.Substring(0, 1) + word.Substring(1).ToLowerInvariant();
        if (char.IsLower(pattern[0])) return word.ToLowerInvariant();
        return word;
    }

    public static string Format(DateTime d, string fmt, TimeSpan? offset = null, int fracDigits = 6)
    {
        var sb = new StringBuilder();
        bool fm = false;
        foreach (var tok in Tokenize(fmt))
        {
            if (tok[0] == '"') { sb.Append(tok, 1, tok.Length - 1); continue; }
            var u = tok.ToUpperInvariant();
            switch (u)
            {
                case "FM": fm = !fm; break;
                case "YYYY": case "RRRR": sb.Append(d.Year.ToString("D4")); break;
                case "YYY": sb.Append((d.Year % 1000).ToString("D3")); break;
                case "YY": case "RR": sb.Append((d.Year % 100).ToString("D2")); break;
                case "Y": sb.Append(d.Year % 10); break;
                case "MM": sb.Append(fm ? d.Month.ToString() : d.Month.ToString("D2")); break;
                case "MON": sb.Append(Cased(Months[d.Month - 1].Substring(0, 3), tok)); break;
                case "MONTH":
                {
                    var m = Months[d.Month - 1];
                    sb.Append(Cased(fm ? m : m.PadRight(9), tok));
                    break;
                }
                case "DD": sb.Append(fm ? d.Day.ToString() : d.Day.ToString("D2")); break;
                case "DDD": sb.Append(d.DayOfYear.ToString("D3")); break;
                case "D": sb.Append((int)d.DayOfWeek + 1); break;
                case "DY": sb.Append(Cased(Days[(int)d.DayOfWeek].Substring(0, 3), tok)); break;
                case "DAY":
                {
                    var w = Days[(int)d.DayOfWeek];
                    sb.Append(Cased(fm ? w : w.PadRight(9), tok));
                    break;
                }
                case "HH": case "HH12":
                {
                    int h = d.Hour % 12; if (h == 0) h = 12;
                    sb.Append(fm ? h.ToString() : h.ToString("D2"));
                    break;
                }
                case "HH24": sb.Append(fm ? d.Hour.ToString() : d.Hour.ToString("D2")); break;
                case "MI": sb.Append(d.Minute.ToString("D2")); break;
                case "SS": sb.Append(d.Second.ToString("D2")); break;
                case "SSSSS": sb.Append(((int)d.TimeOfDay.TotalSeconds).ToString("D5")); break;
                case "X": sb.Append('.'); break;
                case "AM": case "PM": sb.Append(d.Hour < 12 ? Cased("AM", tok) : Cased("PM", tok)); break;
                case "A.M.": case "P.M.": sb.Append(d.Hour < 12 ? "A.M." : "P.M."); break;
                case "Q": sb.Append((d.Month - 1) / 3 + 1); break;
                case "WW": sb.Append(((d.DayOfYear - 1) / 7 + 1).ToString("D2")); break;
                case "IW": sb.Append(ISOWeek.GetWeekOfYear(d).ToString("D2")); break;
                case "J": sb.Append((int)(d - new DateTime(1, 1, 1)).TotalDays + 1721426); break;
                case "TZR": case "TZH":
                {
                    var o = offset ?? TimeZoneInfo.Local.GetUtcOffset(d);
                    var sign = o < TimeSpan.Zero ? "-" : "+";
                    if (u == "TZR") sb.Append($"{sign}{Math.Abs(o.Hours):D2}:{Math.Abs(o.Minutes):D2}");
                    else sb.Append($"{sign}{Math.Abs(o.Hours):D2}");
                    break;
                }
                case "TZM":
                {
                    var o = offset ?? TimeZoneInfo.Local.GetUtcOffset(d);
                    sb.Append(Math.Abs(o.Minutes).ToString("D2"));
                    break;
                }
                case "TH": case "SP": break;
                default:
                    if (u.StartsWith("FF"))
                    {
                        int n = u.Length > 2 ? u[2] - '0' : fracDigits;
                        long ticks = d.Ticks % TimeSpan.TicksPerSecond; // 100ns 単位 7桁
                        var frac = ticks.ToString("D7") + "00";
                        sb.Append(frac.Substring(0, n));
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>書式に従って文字列を DATE に解析する。</summary>
    public static DateTime Parse(string s, string fmt, Session session = null)
    {
        if (s == null) throw Ora.LiteralFormat();
        var toks = Tokenize(fmt);
        int pos = 0;
        var now = session?.Server?.Now() ?? DateTime.Now;
        int year = now.Year, month = now.Month, day = 1, hour = 0, min = 0, sec = 0;
        long frac = 0;
        bool pm = false, hasAmPm = false;
        s = s.Trim();

        void SkipSpaces() { while (pos < s.Length && s[pos] == ' ') pos++; }
        int ReadInt(int maxLen)
        {
            SkipSpaces();
            int start = pos;
            if (pos < s.Length && (s[pos] == '-' || s[pos] == '+')) pos++;
            while (pos < s.Length && pos - start < maxLen && char.IsDigit(s[pos])) pos++;
            if (pos == start) throw Ora.LiteralFormat();
            return int.Parse(s.AsSpan(start, pos - start), CultureInfo.InvariantCulture);
        }

        foreach (var tok in toks)
        {
            var u = tok.ToUpperInvariant();
            if (tok[0] == '"')
            {
                // 区切り文字は多少ゆるく扱う(Oracle も記号の違いは許容する)
                var lit = tok.Substring(1);
                foreach (var ch in lit)
                {
                    if (pos < s.Length && (s[pos] == ch || (!char.IsLetterOrDigit(ch) && !char.IsLetterOrDigit(s[pos])))) pos++;
                    else if (ch == ' ') continue;
                    else if (pos >= s.Length) break;
                    else throw Ora.LiteralFormat();
                }
                continue;
            }
            if (pos >= s.Length) break;
            switch (u)
            {
                case "FM": case "TH": case "SP": break;
                case "YYYY": case "RRRR":
                {
                    int st = pos; int y = ReadInt(4);
                    if (u == "RRRR" && pos - st <= 2) y = RR(y, now.Year);
                    year = y; break;
                }
                case "YY": year = now.Year / 100 * 100 + ReadInt(2); break;
                case "RR":
                {
                    int st = pos; int y = ReadInt(4);
                    year = pos - st <= 2 ? RR(y, now.Year) : y;
                    break;
                }
                case "MM": month = ReadInt(2); break;
                case "MON": case "MONTH":
                {
                    SkipSpaces();
                    int idx = -1;
                    for (int m = 0; m < 12; m++)
                    {
                        var full = Months[m];
                        if (pos + full.Length <= s.Length && string.Compare(s, pos, full, 0, full.Length, true) == 0) { idx = m; pos += full.Length; break; }
                    }
                    if (idx < 0)
                        for (int m = 0; m < 12; m++)
                            if (pos + 3 <= s.Length && string.Compare(s, pos, Months[m], 0, 3, true) == 0) { idx = m; pos += 3; break; }
                    if (idx < 0) throw Ora.E(1843, "An invalid month was specified.");
                    month = idx + 1; break;
                }
                case "DD": day = ReadInt(2); break;
                case "DY": case "DAY":
                    SkipSpaces(); while (pos < s.Length && char.IsLetter(s[pos])) pos++; break;
                case "HH": case "HH12": hour = ReadInt(2); if (hour < 1 || hour > 12) throw Ora.E(1849, "hour must be between 1 and 12"); break;
                case "HH24": hour = ReadInt(2); if (hour > 23) throw Ora.E(1850, "hour must be between 0 and 23"); break;
                case "MI": min = ReadInt(2); if (min > 59) throw Ora.E(1851, "minutes must be between 0 and 59"); break;
                case "SS": sec = ReadInt(2); if (sec > 59) throw Ora.E(1852, "seconds must be between 0 and 59"); break;
                case "X": if (pos < s.Length && (s[pos] == '.' || s[pos] == ',')) pos++; break;
                case "AM": case "PM": case "A.M.": case "P.M.":
                {
                    SkipSpaces(); hasAmPm = true;
                    if (pos + 2 <= s.Length)
                    {
                        var ap = s.Substring(pos, 2).ToUpperInvariant();
                        pm = ap == "PM" || ap == "P.";
                        pos += s.Length >= pos + 4 && s[pos + 1] == '.' ? 4 : 2;
                    }
                    break;
                }
                case "TZR": case "TZH": case "TZM":
                    while (pos < s.Length && s[pos] != ' ') pos++; break;
                default:
                    if (u.StartsWith("FF"))
                    {
                        int st = pos;
                        while (pos < s.Length && char.IsDigit(s[pos])) pos++;
                        var digits = (s.Substring(st, pos - st) + "0000000").Substring(0, 7);
                        frac = long.Parse(digits, CultureInfo.InvariantCulture);
                    }
                    else ReadInt(9);
                    break;
            }
        }
        SkipSpaces();
        if (pos < s.Length) throw Ora.E(1830, "date format picture ends before converting entire input string");
        if (hasAmPm) { if (pm && hour < 12) hour += 12; if (!pm && hour == 12) hour = 0; }
        if (month < 1 || month > 12) throw Ora.E(1843, "An invalid month was specified.");
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) throw Ora.E(1847, "day of month must be between 1 and last day of month");
        return new DateTime(year, month, day, hour, min, sec).AddTicks(frac);
    }

    static int RR(int yy, int currentYear)
    {
        int cc = currentYear / 100, cy = currentYear % 100;
        if (yy < 50) return (cy < 50 ? cc : cc + 1) * 100 + yy;
        return (cy < 50 ? cc - 1 : cc) * 100 + yy;
    }
}
