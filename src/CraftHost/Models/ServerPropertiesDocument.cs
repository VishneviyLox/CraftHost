using System.Text;

namespace CraftHost.Models;

/// <summary>
/// Редактор server.properties, сохраняющий порядок строк и комментарии.
/// Не-ASCII значения при записи экранируются как \uXXXX, чтобы MOTD корректно
/// читался Java-сервером независимо от кодировки файла.
/// </summary>
public sealed class ServerPropertiesDocument
{
    private readonly List<Line> _lines = new();
    private readonly string _newLine;

    private sealed class Line
    {
        public string? Key { get; set; }
        public string? Value { get; set; }
        public string? Raw { get; set; }
        public bool IsKeyValue => Key != null;
    }

    public ServerPropertiesDocument(string? content = null)
    {
        _newLine = content != null && content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (string.IsNullOrEmpty(content))
        {
            return;
        }

        foreach (string rawLine in content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            ParseLine(rawLine);
        }
    }

    public static ServerPropertiesDocument Load(string path)
    {
        return File.Exists(path) ? new ServerPropertiesDocument(File.ReadAllText(path)) : new ServerPropertiesDocument();
    }

    private void ParseLine(string rawLine)
    {
        string trimmed = rawLine.TrimStart();
        if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('!'))
        {
            _lines.Add(new Line { Raw = rawLine });
            return;
        }

        int separator = -1;
        bool escaped = false;
        for (int i = 0; i < rawLine.Length; i++)
        {
            char c = rawLine[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (c == '\\')
            {
                escaped = true;
                continue;
            }
            if (c == '=' || c == ':')
            {
                separator = i;
                break;
            }
        }

        if (separator < 0)
        {
            _lines.Add(new Line { Raw = rawLine });
            return;
        }

        string key = rawLine[..separator].Trim();
        string value = rawLine[(separator + 1)..].TrimStart();
        _lines.Add(new Line { Key = key, Value = Unescape(value) });
    }

    public string? Get(string key, string? defaultValue = null)
    {
        for (int i = _lines.Count - 1; i >= 0; i--)
        {
            if (_lines[i].IsKeyValue && string.Equals(_lines[i].Key, key, StringComparison.Ordinal))
            {
                return _lines[i].Value ?? defaultValue;
            }
        }
        return defaultValue;
    }

    public int GetInt(string key, int defaultValue)
    {
        return int.TryParse(Get(key), out int value) ? value : defaultValue;
    }

    public bool GetBool(string key, bool defaultValue)
    {
        string? raw = Get(key);
        if (bool.TryParse(raw, out bool value)) return value;
        return defaultValue;
    }

    public void Set(string key, string value)
    {
        Line? existing = null;
        for (int i = _lines.Count - 1; i >= 0; i--)
        {
            if (_lines[i].IsKeyValue && string.Equals(_lines[i].Key, key, StringComparison.Ordinal))
            {
                existing = _lines[i];
                break;
            }
        }

        if (existing != null)
        {
            existing.Value = value;
            existing.Raw = null;
        }
        else
        {
            _lines.Add(new Line { Key = key, Value = value });
        }
    }

    public void Set(string key, int value) => Set(key, value.ToString());
    public void Set(string key, bool value) => Set(key, value ? "true" : "false");

    public bool Contains(string key) => _lines.Any(l => l.IsKeyValue && string.Equals(l.Key, key, StringComparison.Ordinal));

    public string ToText()
    {
        var sb = new StringBuilder();
        foreach (Line line in _lines)
        {
            if (line.IsKeyValue)
            {
                sb.Append(line.Key).Append('=').Append(Escape(line.Value ?? "")).Append(_newLine);
            }
            else
            {
                sb.Append(line.Raw).Append(_newLine);
            }
        }
        return sb.ToString();
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, ToText(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c != '\\' || i == value.Length - 1)
            {
                sb.Append(c);
                continue;
            }

            char next = value[i + 1];
            switch (next)
            {
                case 'u' when i + 5 < value.Length && TryParseHex(value.AsSpan(i + 2, 4), out int code):
                    sb.Append((char)code);
                    i += 5;
                    break;
                case 'n': sb.Append('\n'); i++; break;
                case 'r': sb.Append('\r'); i++; break;
                case 't': sb.Append('\t'); i++; break;
                case '\\': sb.Append('\\'); i++; break;
                case ':': sb.Append(':'); i++; break;
                case '=': sb.Append('='); i++; break;
                default: sb.Append(next); i++; break;
            }
        }
        return sb.ToString();
    }

    public static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case ':': sb.Append("\\:"); break;
                case '=': sb.Append("\\="); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32 || c > 126)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    private static bool TryParseHex(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        foreach (char c in span)
        {
            value <<= 4;
            if (c >= '0' && c <= '9') value += c - '0';
            else if (c >= 'a' && c <= 'f') value += c - 'a' + 10;
            else if (c >= 'A' && c <= 'F') value += c - 'A' + 10;
            else return false;
        }
        return true;
    }
}
