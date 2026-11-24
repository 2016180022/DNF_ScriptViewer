namespace DNF_ScriptViewer.Core.Loading;

/// <summary>
/// XML 원문 (뷰어 스크립트 탭 표시용). 줄 번호는 1부터 — 로더의 SourceRef.Line과 같음.
/// 요소의 끝 줄은 주석·따옴표 안의 '&gt;'를 건너뛰는 간단한 토큰 읽기로 찾음 (원문을 해석·실행하지 않음)
/// </summary>
public sealed class ScriptSource
{
    private readonly string _text;
    private readonly List<int> _lineStart = new();

    public IReadOnlyList<string> Lines { get; }

    public ScriptSource(string text)
    {
        _text = text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i <= _text.Length; i++)
        {
            if (i < _text.Length && _text[i] != '\n') continue;
            _lineStart.Add(start);
            lines.Add(_text[start..i].TrimEnd('\r'));
            start = i + 1;
        }
        Lines = lines;
    }

    /// <summary>1부터 세는 줄. 범위 밖이면 빈 문자열</summary>
    public string Line(int line) => line >= 1 && line <= Lines.Count ? Lines[line - 1] : "";

    /// <summary>startLine에서 시작하는 &lt;element&gt;의 끝 줄 (같은 이름 중첩 고려). 찾지 못하면 startLine</summary>
    public int EndLine(int startLine, string element)
    {
        if (startLine < 1 || startLine > Lines.Count || element.Length == 0) return startLine;
        var lineEnd = startLine < Lines.Count ? _lineStart[startLine] : _text.Length;
        var pos = FindOpen(_lineStart[startLine - 1], lineEnd, element);
        if (pos < 0) return startLine;

        var depth = 0;
        while (pos >= 0 && pos < _text.Length)
        {
            if (Starts(pos, "<!--")) { pos = Skip(pos, "-->"); continue; }
            if (Starts(pos, "<?") || Starts(pos, "<!")) { pos = Skip(pos, ">"); continue; }

            var closing = Starts(pos, "</");
            var nameStart = pos + (closing ? 2 : 1);
            var nameEnd = nameStart;
            while (nameEnd < _text.Length && !char.IsWhiteSpace(_text[nameEnd]) && _text[nameEnd] is not ('>' or '/')) nameEnd++;
            var name = _text[nameStart..nameEnd];

            // 태그 끝 '>' (따옴표 안은 건너뜀)
            var i = nameEnd;
            char quote = '\0';
            for (; i < _text.Length; i++)
            {
                var c = _text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c == '>') break;
            }
            if (i >= _text.Length) return startLine;
            var selfClosing = !closing && i > 0 && _text[i - 1] == '/';

            if (name == element)
            {
                if (closing) { if (--depth == 0) return LineOf(i); }
                else if (selfClosing) { if (depth == 0) return LineOf(i); }
                else depth++;
            }
            pos = _text.IndexOf('<', i + 1);
        }
        return startLine;
    }

    private int FindOpen(int from, int to, string element)
    {
        var p = from;
        while ((p = _text.IndexOf("<" + element, p, StringComparison.Ordinal)) >= 0 && p < to)
        {
            var after = p + 1 + element.Length;
            if (after >= _text.Length || char.IsWhiteSpace(_text[after]) || _text[after] is '>' or '/') return p;
            p = after;
        }
        return -1;
    }

    private bool Starts(int pos, string s) => string.CompareOrdinal(_text, pos, s, 0, s.Length) == 0;

    private int Skip(int pos, string end)
    {
        var e = _text.IndexOf(end, pos, StringComparison.Ordinal);
        return e < 0 ? -1 : _text.IndexOf('<', e + end.Length);
    }

    private int LineOf(int offset)
    {
        var i = _lineStart.BinarySearch(offset);
        return (i >= 0 ? i : ~i - 1) + 1;
    }
}
