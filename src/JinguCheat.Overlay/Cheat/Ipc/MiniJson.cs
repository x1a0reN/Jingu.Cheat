using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace JinguCheat.Overlay.Cheat.Ipc
{
    /// <summary>
    /// 极简 JSON 序列化 / 反序列化器，专为 Cheat IPC 帧体设计。
    /// <para>
    /// 之所以不用 <c>Newtonsoft.Json</c>：本项目跑在 Unity Mono 精简版上，
    /// Newtonsoft 会牵连 <c>System.Drawing.Common</c> / <c>System.ModuleHandle</c>
    /// 等被 strip 的类型，加载即抛 <see cref="TypeLoadException"/>。
    /// 之所以不用 <c>System.Web.Script.Serialization.JavaScriptSerializer</c>：
    /// 它把所有数字都解析成 <see cref="decimal"/>，且 escape 处理对 UTF-16 不友好。
    /// </para>
    /// <para>支持的运行时类型：</para>
    /// <list type="bullet">
    /// <item>对象 ↔ <see cref="IDictionary{TKey,TValue}"/>（key 必须是 string）</item>
    /// <item>数组 ↔ <see cref="IList"/> / 任意 <see cref="IEnumerable"/>（序列化时）</item>
    /// <item>字符串 ↔ <see cref="string"/></item>
    /// <item>整数 ↔ <see cref="long"/>（解析时）</item>
    /// <item>浮点 ↔ <see cref="double"/>（解析时；序列化兼容 float / decimal）</item>
    /// <item>布尔 ↔ <see cref="bool"/></item>
    /// <item>null ↔ <c>null</c></item>
    /// <item>枚举 序列化为整数</item>
    /// </list>
    /// </summary>
    internal static class MiniJson
    {
        // ---- public api ---------------------------------------------------

        /// <summary>
        /// 把任意支持的对象树序列化成 UTF-16 JSON 字符串（无空白）。
        /// </summary>
        /// <param name="value">对象树根节点，允许 <c>null</c>。</param>
        /// <returns>JSON 文本；调用方一般继续调用 <see cref="Encoding.UTF8"/> 编码成帧体字节。</returns>
        public static string Serialize(object value)
        {
            var sb = new StringBuilder(64);
            WriteValue(sb, value);
            return sb.ToString();
        }

        /// <summary>
        /// 解析 JSON 文本到对象树。
        /// </summary>
        /// <param name="json">JSON 文本，允许前后有 whitespace。</param>
        /// <returns>
        /// <see cref="Dictionary{TKey,TValue}"/>（key=string, value=object）/
        /// <see cref="List{T}"/>（element=object）/ <see cref="string"/> /
        /// <see cref="long"/> / <see cref="double"/> / <see cref="bool"/> / <c>null</c>。
        /// </returns>
        /// <exception cref="FormatException">语法错误。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> 为 null。</exception>
        public static object Deserialize(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            var parser = new Parser(json);
            parser.SkipWhitespace();
            var value = parser.ReadValue();
            parser.SkipWhitespace();
            if (!parser.AtEnd)
            {
                throw new FormatException(
                    "MiniJson: 解析完成后还有多余字符，位置 " + parser.Position);
            }
            return value;
        }

        // ---- serializer ---------------------------------------------------

        private static void WriteValue(StringBuilder sb, object value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            switch (value)
            {
                case string s:
                    WriteString(sb, s);
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case char c:
                    WriteString(sb, c.ToString());
                    return;
                case Enum e:
                    sb.Append(Convert.ToInt64(e, CultureInfo.InvariantCulture)
                        .ToString(CultureInfo.InvariantCulture));
                    return;
                case sbyte _:
                case byte _:
                case short _:
                case ushort _:
                case int _:
                case uint _:
                case long _:
                case ulong _:
                    sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    return;
                case float f:
                    sb.Append(f.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case double d:
                    sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                    return;
                case decimal m:
                    sb.Append(m.ToString(CultureInfo.InvariantCulture));
                    return;
                case IDictionary dict:
                    WriteDictionary(sb, dict);
                    return;
                case IEnumerable list:
                    WriteArray(sb, list);
                    return;
                default:
                    // 兜底：当作字符串
                    WriteString(sb, value.ToString());
                    return;
            }
        }

        private static void WriteDictionary(StringBuilder sb, IDictionary dict)
        {
            sb.Append('{');
            bool first = true;
            foreach (DictionaryEntry entry in dict)
            {
                if (entry.Key == null) continue;
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, entry.Key.ToString());
                sb.Append(':');
                WriteValue(sb, entry.Value);
            }
            sb.Append('}');
        }

        private static void WriteArray(StringBuilder sb, IEnumerable list)
        {
            sb.Append('[');
            bool first = true;
            foreach (var item in list)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteValue(sb, item);
            }
            sb.Append(']');
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        // ---- parser -------------------------------------------------------

        private struct Parser
        {
            private readonly string _src;
            private int _pos;

            public Parser(string src)
            {
                _src = src;
                _pos = 0;
            }

            public int Position => _pos;
            public bool AtEnd => _pos >= _src.Length;

            public void SkipWhitespace()
            {
                while (_pos < _src.Length)
                {
                    char c = _src[_pos];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _pos++;
                    else break;
                }
            }

            public object ReadValue()
            {
                SkipWhitespace();
                if (_pos >= _src.Length)
                {
                    throw new FormatException("MiniJson: 期望值但到达文本末尾");
                }
                char c = _src[_pos];
                switch (c)
                {
                    case '{': return ReadObject();
                    case '[': return ReadArray();
                    case '"': return ReadString();
                    case 't':
                    case 'f': return ReadBool();
                    case 'n': return ReadNull();
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                            return ReadNumber();
                        throw new FormatException(
                            "MiniJson: 非法字符 '" + c + "'，位置 " + _pos);
                }
            }

            private Dictionary<string, object> ReadObject()
            {
                Expect('{');
                var dict = new Dictionary<string, object>();
                SkipWhitespace();
                if (Peek() == '}') { _pos++; return dict; }

                while (true)
                {
                    SkipWhitespace();
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    var val = ReadValue();
                    dict[key] = val;
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { _pos++; continue; }
                    if (next == '}') { _pos++; return dict; }
                    throw new FormatException(
                        "MiniJson: 对象内期望 ',' 或 '}'，位置 " + _pos);
                }
            }

            private List<object> ReadArray()
            {
                Expect('[');
                var list = new List<object>();
                SkipWhitespace();
                if (Peek() == ']') { _pos++; return list; }

                while (true)
                {
                    var val = ReadValue();
                    list.Add(val);
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { _pos++; continue; }
                    if (next == ']') { _pos++; return list; }
                    throw new FormatException(
                        "MiniJson: 数组内期望 ',' 或 ']'，位置 " + _pos);
                }
            }

            private string ReadString()
            {
                Expect('"');
                var sb = new StringBuilder();
                while (_pos < _src.Length)
                {
                    char c = _src[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (_pos >= _src.Length)
                        throw new FormatException("MiniJson: 字符串转义后遇到末尾");
                    char esc = _src[_pos++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (_pos + 4 > _src.Length)
                                throw new FormatException("MiniJson: \\u 后字符不足");
                            string hex = _src.Substring(_pos, 4);
                            _pos += 4;
                            sb.Append((char)int.Parse(hex,
                                NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            break;
                        default:
                            throw new FormatException(
                                "MiniJson: 不支持的转义 '\\" + esc + "'，位置 " + _pos);
                    }
                }
                throw new FormatException("MiniJson: 字符串未闭合");
            }

            private object ReadNumber()
            {
                int start = _pos;
                if (Peek() == '-') _pos++;
                while (_pos < _src.Length && _src[_pos] >= '0' && _src[_pos] <= '9') _pos++;

                bool isFloat = false;
                if (_pos < _src.Length && _src[_pos] == '.')
                {
                    isFloat = true;
                    _pos++;
                    while (_pos < _src.Length && _src[_pos] >= '0' && _src[_pos] <= '9') _pos++;
                }
                if (_pos < _src.Length && (_src[_pos] == 'e' || _src[_pos] == 'E'))
                {
                    isFloat = true;
                    _pos++;
                    if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-')) _pos++;
                    while (_pos < _src.Length && _src[_pos] >= '0' && _src[_pos] <= '9') _pos++;
                }

                string raw = _src.Substring(start, _pos - start);
                if (!isFloat &&
                    long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                {
                    return l;
                }
                return double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            private bool ReadBool()
            {
                if (_pos + 4 <= _src.Length && _src.Substring(_pos, 4) == "true")
                {
                    _pos += 4;
                    return true;
                }
                if (_pos + 5 <= _src.Length && _src.Substring(_pos, 5) == "false")
                {
                    _pos += 5;
                    return false;
                }
                throw new FormatException("MiniJson: 期望 true / false，位置 " + _pos);
            }

            private object ReadNull()
            {
                if (_pos + 4 <= _src.Length && _src.Substring(_pos, 4) == "null")
                {
                    _pos += 4;
                    return null;
                }
                throw new FormatException("MiniJson: 期望 null，位置 " + _pos);
            }

            private char Peek() => _pos < _src.Length ? _src[_pos] : '\0';

            private void Expect(char c)
            {
                if (_pos >= _src.Length || _src[_pos] != c)
                {
                    throw new FormatException(
                        "MiniJson: 期望 '" + c + "'，位置 " + _pos);
                }
                _pos++;
            }
        }
    }
}
