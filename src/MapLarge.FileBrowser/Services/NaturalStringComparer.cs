namespace MapLarge.FileBrowser.Services;

/// <summary>
/// Case-insensitive "natural" ordering: runs of digits compare by numeric value, so
/// "file2" &lt; "file10" (a plain string sort gives "file10" &lt; "file2").
///
/// Works directly on the characters: no substrings, no number parsing (so a 50-digit run cannot
/// overflow) and no allocations, which matters because sorting n entries calls this ~n·log2(n) times.
/// </summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                // Skip leading zeros, then find the end of each digit run.
                int startX = i, startY = j;
                while (startX < x.Length && x[startX] == '0') startX++;
                while (startY < y.Length && y[startY] == '0') startY++;
                int endX = startX, endY = startY;
                while (endX < x.Length && char.IsAsciiDigit(x[endX])) endX++;
                while (endY < y.Length && char.IsAsciiDigit(y[endY])) endY++;

                // Without leading zeros, the number with more digits is larger...
                int lengthDiff = (endX - startX) - (endY - startY);
                if (lengthDiff != 0) return lengthDiff;

                // ...and equal-length digit runs compare like plain text.
                int digits = x.AsSpan(startX, endX - startX).SequenceCompareTo(y.AsSpan(startY, endY - startY));
                if (digits != 0) return digits;

                i = endX;
                j = endY;
            }
            else
            {
                if (x[i] != y[j])
                {
                    int chars = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                    if (chars != 0) return chars;
                }
                i++;
                j++;
            }
        }

        // One string is a prefix of the other: the shorter remainder sorts first.
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
