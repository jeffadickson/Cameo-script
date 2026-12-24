namespace Cameo.Runtime.Vm;

/// <summary>"Did you mean" suggestions for a name that does not exist.</summary>
internal static class Spelling
{
    /// <summary>The known name a misspelt one most likely stands for, or null when none is near.</summary>
    internal static string? Closest(string name, IEnumerable<string> known)
    {
        string? best = null;
        int least = Math.Max(1, name.Length / 3) + 1;
        foreach (string k in known)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return k;
            int d = Distance(name.ToLowerInvariant(), k.ToLowerInvariant(), least);
            // a name of which nothing is left is not a misspelling: 'x' does not stand for 'y'
            if (d < least && d < name.Length) { least = d; best = k; }
        }
        return best;
    }

    /// <summary>", did you mean 'x'?" for the closest name, or nothing.</summary>
    internal static string Hint(string name, IEnumerable<string> known) =>
        Closest(name, known) is { } best ? $", did you mean '{best}'?" : "";

    private static int Distance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) >= limit || a.Length > 200 || b.Length > 200) return limit;
        // Insertions, deletions, replacements and swapped neighbours.
        int[] before = [], row = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) row[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            var next = new int[b.Length + 1];
            next[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                next[j] = Math.Min(Math.Min(row[j], next[j - 1]) + 1, row[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) next[j] = Math.Min(next[j], before[j - 2] + 1);
            }
            (before, row) = (row, next);
        }
        return row[b.Length];
    }
}
