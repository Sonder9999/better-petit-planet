using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BetterPetitPlanet.Core.DataSources.Gameta;

/// <summary>
/// 轻量递归下降解析器：将 Vite / Nuxt 打包的静态数据 JS 模块
/// （例如 <c>var e={count:17,groups:[...],kinds:JSON.parse(`...`)};export{e as default};</c>）
/// 零依赖、高性能地解析为 <see cref="JsonNode"/> 树。
/// </summary>
internal static class JsObjectLiteralParser
{
    public static JsonNode? ParseModuleDefaultExport(string jsSource)
    {
        if (string.IsNullOrWhiteSpace(jsSource))
            return null;

        // 定位赋值起点：var e=... 或 const e=... 或 export default ...
        int startIndex = FindValueStart(jsSource);
        if (startIndex < 0)
            return null;

        var parser = new Parser(jsSource, startIndex);
        return parser.ParseValue();
    }

    private static int FindValueStart(string src)
    {
        int i = 0;
        SkipWhitespace(src, ref i);

        if (StartsWithKeyword(src, i, "export"))
        {
            i += 6;
            SkipWhitespace(src, ref i);
            if (StartsWithKeyword(src, i, "default"))
            {
                i += 7;
                SkipWhitespace(src, ref i);
                return i;
            }
        }

        // 查找 `var <id>=` / `const <id>=` / `let <id>=`
        if (StartsWithKeyword(src, i, "var") || StartsWithKeyword(src, i, "let") || StartsWithKeyword(src, i, "const"))
        {
            int eq = src.IndexOf('=', i);
            if (eq > i)
            {
                int pos = eq + 1;
                SkipWhitespace(src, ref pos);
                return pos;
            }
        }

        return i;
    }

    private static bool StartsWithKeyword(string src, int index, string kw)
    {
        if (index + kw.Length > src.Length) return false;
        if (!src.AsSpan(index, kw.Length).SequenceEqual(kw.AsSpan())) return false;
        int after = index + kw.Length;
        return after >= src.Length || !(char.IsLetterOrDigit(src[after]) || src[after] == '_' || src[after] == '$');
    }

    private static void SkipWhitespace(string src, ref int pos)
    {
        while (pos < src.Length && char.IsWhiteSpace(src[pos]))
            pos++;
    }

    private sealed class Parser(string source, int startPos)
    {
        private readonly string _src = source;
        private int _pos = startPos;
        private int _depth;
        private const int MaxDepth = 64;

        public JsonNode? ParseValue()
        {
            SkipWs();
            if (_pos >= _src.Length) return null;
            if (++_depth > MaxDepth)
                throw new JsonException("JS literal exceeds maximum nesting depth.");

            try
            {
                char c = _src[_pos];
                return c switch
                {
                    '{' => ParseObject(),
                    '[' => ParseArray(),
                    '`' or '"' or '\'' => JsonValue.Create(ParseString()),
                    '!' => ParseBangBool(),
                    '-' or '+' or '.' or >= '0' and <= '9' => ParseNumber(),
                    _ => ParseKeywordOrCall()
                };
            }
            finally
            {
                _depth--;
            }
        }

        private JsonObject ParseObject()
        {
            _pos++; // '{'
            var obj = new JsonObject();
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '}')
            {
                _pos++;
                return obj;
            }

            while (_pos < _src.Length)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == '}')
                {
                    _pos++;
                    break;
                }

                string key = ParsePropertyKey();
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ':')
                    _pos++;

                var value = ParseValue();
                obj[key] = value;

                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ',')
                {
                    _pos++;
                    continue;
                }
                if (_pos < _src.Length && _src[_pos] == '}')
                {
                    _pos++;
                    break;
                }
                break;
            }

            return obj;
        }

        private JsonArray ParseArray()
        {
            _pos++; // '['
            var arr = new JsonArray();
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == ']')
            {
                _pos++;
                return arr;
            }

            while (_pos < _src.Length)
            {
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ']')
                {
                    _pos++;
                    break;
                }

                arr.Add(ParseValue());
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ',')
                {
                    _pos++;
                    continue;
                }
                if (_pos < _src.Length && _src[_pos] == ']')
                {
                    _pos++;
                    break;
                }
                break;
            }

            return arr;
        }

        private string ParsePropertyKey()
        {
            SkipWs();
            if (_pos >= _src.Length) return string.Empty;
            char c = _src[_pos];
            if (c is '"' or '\'' or '`')
                return ParseString();

            int start = _pos;
            while (_pos < _src.Length)
            {
                char ch = _src[_pos];
                if (ch == ':' || ch == '}' || ch == ',' || char.IsWhiteSpace(ch))
                    break;
                _pos++;
            }
            return _src[start.._pos];
        }

        private string ParseString()
        {
            char quote = _src[_pos++];
            var sb = new StringBuilder();
            while (_pos < _src.Length)
            {
                char c = _src[_pos++];
                if (c == quote)
                    return sb.ToString();

                if (c == '\\' && _pos < _src.Length)
                {
                    char esc = _src[_pos++];
                    switch (esc)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case '\'': sb.Append('\''); break;
                        case '`': sb.Append('`'); break;
                        case '$': sb.Append('$'); break;
                        case 'u':
                            if (_pos + 4 <= _src.Length &&
                                ushort.TryParse(_src.AsSpan(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code))
                            {
                                sb.Append((char)code);
                                _pos += 4;
                            }
                            break;
                        case 'x':
                            if (_pos + 2 <= _src.Length &&
                                byte.TryParse(_src.AsSpan(_pos, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte hexByte))
                            {
                                sb.Append((char)hexByte);
                                _pos += 2;
                            }
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                    continue;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

        private JsonNode ParseBangBool()
        {
            _pos++; // '!'
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '0')
            {
                _pos++;
                return JsonValue.Create(true);
            }
            if (_pos < _src.Length && _src[_pos] == '1')
            {
                _pos++;
                return JsonValue.Create(false);
            }
            return JsonValue.Create(false);
        }

        private JsonNode? ParseNumber()
        {
            int start = _pos;
            if (_src[_pos] is '-' or '+') _pos++;
            while (_pos < _src.Length)
            {
                char ch = _src[_pos];
                if (char.IsDigit(ch) || ch is '.' or 'e' or 'E' or '+' or '-')
                {
                    if ((ch is '+' or '-') && _pos > start && _src[_pos - 1] is not ('e' or 'E'))
                        break;
                    _pos++;
                }
                else
                {
                    break;
                }
            }

            string token = _src[start.._pos];
            if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                return JsonValue.Create(l);
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                return JsonValue.Create(d);
            return JsonValue.Create(token);
        }

        private JsonNode? ParseKeywordOrCall()
        {
            if (MatchLiteral("JSON.parse("))
            {
                SkipWs();
                string jsonText = ParseString();
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ')')
                    _pos++;
                return string.IsNullOrWhiteSpace(jsonText) ? null : JsonNode.Parse(jsonText);
            }
            if (MatchLiteral("true")) return JsonValue.Create(true);
            if (MatchLiteral("false")) return JsonValue.Create(false);
            if (MatchLiteral("null")) return null;
            if (MatchLiteral("undefined")) return null;
            if (MatchLiteral("void"))
            {
                SkipWs();
                if (_pos < _src.Length && char.IsDigit(_src[_pos])) _pos++;
                return null;
            }

            // 未知标识符，消费至分隔符防止死循环
            int start = _pos;
            while (_pos < _src.Length && _src[_pos] is not (',' or '}' or ']' or ';' or '\n'))
                _pos++;
            return JsonValue.Create(_src[start.._pos].Trim());
        }

        private bool MatchLiteral(string literal)
        {
            if (_pos + literal.Length > _src.Length) return false;
            if (!_src.AsSpan(_pos, literal.Length).SequenceEqual(literal.AsSpan())) return false;
            _pos += literal.Length;
            return true;
        }

        private void SkipWs()
        {
            while (_pos < _src.Length)
            {
                char c = _src[_pos];
                if (char.IsWhiteSpace(c))
                {
                    _pos++;
                    continue;
                }
                if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '/')
                {
                    _pos += 2;
                    while (_pos < _src.Length && _src[_pos] != '\n') _pos++;
                    continue;
                }
                if (c == '/' && _pos + 1 < _src.Length && _src[_pos + 1] == '*')
                {
                    _pos += 2;
                    while (_pos + 1 < _src.Length && !(_src[_pos] == '*' && _src[_pos + 1] == '/')) _pos++;
                    _pos = Math.Min(_src.Length, _pos + 2);
                    continue;
                }
                break;
            }
        }
    }
}
