using System;

namespace Novilune.Compiler
{
    /// <summary>
    /// Exception thrown on Lua lexical, syntax, or compilation errors with source location.
    /// </summary>
    public sealed class LuaCompileException : Exception
    {
        public string SourceName { get; }
        public int Line { get; }
        public int Column { get; }

        public LuaCompileException(string message, string sourceName, int line, int column)
            : base($"{FormatShortSource(sourceName)}:{line}: {message}")
        {
            SourceName = sourceName;
            Line = line;
            Column = column;
        }

        // Lua 5.3 luaO_chunkid 相当: 長大なソース文字列・改行・= / @ 接頭辞を安全に短縮整形
        internal static string FormatShortSource(string? source)
        {
            if (string.IsNullOrEmpty(source)) { return "[string \"\"]"; }
            if (source[0] == '=')
            {
                return source.Length > 60 ? source.Substring(1, 59) : source.Substring(1);
            }
            if (source[0] == '@')
            {
                var path = source.Substring(1);
                return path.Length > 59 ? "..." + path.Substring(path.Length - 56) : path;
            }

            var nl = source.IndexOfAny(new[] { '\r', '\n' });
            var maxLen = 45;
            if (nl >= 0)
            {
                var take = Math.Min(nl, maxLen);
                return $"[string \"{source.Substring(0, take)}...\"]";
            }
            if (source.Length > maxLen)
            {
                return $"[string \"{source.Substring(0, maxLen)}...\"]";
            }
            return $"[string \"{source}\"]";
        }
    }
}
