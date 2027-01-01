namespace DupScout.App.Results.Logic;

/// <summary>Meaning of a badge or evidence line, independent of WPF. <c>BadgeKindConverter</c> maps it to the design system's <c>Severity</c>.</summary>
public enum BadgeKind { Neutral, Info, Success, Caution, Danger, Accent }

/// <summary>Pair order for the compare window: the requested pair first, then every other pair of the group once.</summary>
public static class PairPlan
{
    public static List<(int A, int B)> Build(int count, int a, int b)
    {
        var pairs = new List<(int, int)> { (a, b) };
        for (int i = 0; i < count; i++)
            for (int j = i + 1; j < count; j++)
                if (!((i == a && j == b) || (i == b && j == a))) pairs.Add((i, j));
        return pairs;
    }
}
