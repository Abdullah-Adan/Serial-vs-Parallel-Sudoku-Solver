using System.Text;

namespace ParallelSudoku;

/// <summary>Board parsing, formatting and given-conflict detection (report Section 4.2 and 4.3).</summary>
public static class Board
{
    public const string Symbols = "0123456789ABCDEFG";

    public static int BoxSize(int n) => (int)Math.Round(Math.Sqrt(n));

    public static char Sym(int v) => Symbols[v];

    /// <summary>
    /// Reads a puzzle written as one string of 81 or 256 symbols, row by row.
    /// Spaces and line breaks are ignored; '0' or '.' is an empty cell; A-G (any case) are 10-16.
    /// Returns null and an error message if the input is malformed.
    /// </summary>
    public static int[,]? Parse(string text, out string error)
    {
        var chars = text.Where(ch => !char.IsWhiteSpace(ch)).ToArray();
        int n = chars.Length == 81 ? 9 : chars.Length == 256 ? 16 : 0;
        if (n == 0)
        {
            error = $"Expected 81 (9x9) or 256 (16x16) symbols but found {chars.Length}.";
            return null;
        }

        var g = new int[n, n];
        for (int i = 0; i < chars.Length; i++)
        {
            char ch = chars[i];
            int v;
            if (ch == '.' || ch == '0') v = 0;
            else if (ch >= '1' && ch <= '9') v = ch - '0';
            else if ((ch >= 'A' && ch <= 'G') || (ch >= 'a' && ch <= 'g')) v = char.ToUpperInvariant(ch) - 'A' + 10;
            else
            {
                error = $"Unknown symbol '{ch}' at position {i + 1}.";
                return null;
            }

            if (v > n)
            {
                error = $"Symbol '{ch}' at position {i + 1} is not allowed in a {n}x{n} puzzle.";
                return null;
            }
            g[i / n, i % n] = v;
        }

        error = "";
        return g;
    }

    /// <summary>Single-line form (81 or 256 symbols, '0' for empty), used in the CSV dataset.</summary>
    public static string ToLine(int[,] g)
    {
        int n = g.GetLength(0);
        var sb = new StringBuilder(n * n);
        for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
                sb.Append(Sym(g[r, c]));
        return sb.ToString();
    }

    /// <summary>Human-readable grid with box separators.</summary>
    public static string Format(int[,] g)
    {
        int n = g.GetLength(0), b = BoxSize(n);
        var sb = new StringBuilder();
        string sep = "+" + string.Concat(Enumerable.Repeat(new string('-', b * 2 + 1) + "+", b));
        for (int r = 0; r < n; r++)
        {
            if (r % b == 0) sb.AppendLine(sep);
            for (int c = 0; c < n; c++)
            {
                if (c % b == 0) sb.Append("| ");
                sb.Append(g[r, c] == 0 ? '.' : Sym(g[r, c])).Append(' ');
            }
            sb.AppendLine("|");
        }
        sb.AppendLine(sep);
        return sb.ToString();
    }

    public static int Clues(int[,] g)
    {
        int k = 0;
        foreach (int v in g) if (v != 0) k++;
        return k;
    }

    /// <summary>
    /// Checks every given against its peers. The search only looks at empty cells, so two equal
    /// givens in one unit would never be noticed by the solver itself. Returns null if there is no conflict.
    /// </summary>
    public static string? FindConflict(int[,] g)
    {
        int n = g.GetLength(0), b = BoxSize(n);
        for (int r = 0; r < n; r++)
            for (int c = 0; c < n; c++)
            {
                int v = g[r, c];
                if (v == 0) continue;
                for (int i = 0; i < n; i++)
                {
                    if (i != c && g[r, i] == v) return $"Value {Sym(v)} is repeated in row {r + 1} (columns {c + 1} and {i + 1}).";
                    if (i != r && g[i, c] == v) return $"Value {Sym(v)} is repeated in column {c + 1} (rows {r + 1} and {i + 1}).";
                }
                int r0 = r - r % b, c0 = c - c % b;
                for (int i = 0; i < b; i++)
                    for (int j = 0; j < b; j++)
                    {
                        int rr = r0 + i, cc = c0 + j;
                        if ((rr != r || cc != c) && g[rr, cc] == v)
                            return $"Value {Sym(v)} is repeated in the box of cell ({r + 1},{c + 1}) and ({rr + 1},{cc + 1}).";
                    }
            }
        return null;
    }
}
