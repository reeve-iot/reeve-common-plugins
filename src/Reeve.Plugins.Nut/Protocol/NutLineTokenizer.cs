using System.Text;

namespace Reeve.Plugins.Nut.Protocol;

internal static class NutLineTokenizer
{
    public static IReadOnlyList<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        var inQuotes = false;

        var i = 0;
        while (i < line.Length)
        {
            var c = line[i++];
            if (inQuotes)
            {
                inQuotes = ConsumeQuoted(c, line, ref i, current);
            }
            else if (c == '"')
            {
                inQuotes = true;
                inToken = true;
            }
            else if (c == ' ')
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (inQuotes)
        {
            throw new NutProtocolException("Unterminated quote in upsd reply.");
        }

        if (inToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static bool ConsumeQuoted(char c, string line, ref int i, StringBuilder current)
    {
        if (c == '\\')
        {
            if (i >= line.Length)
            {
                throw new NutProtocolException("Dangling backslash in upsd reply.");
            }

            current.Append(line[i++]);
            return true;
        }

        if (c == '"')
        {
            return false;
        }

        current.Append(c);
        return true;
    }
}
