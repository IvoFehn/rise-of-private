namespace Rok.GameRules;

// Projection of UIObjectQuickUsingItemUpgreadeLevel.CalculateQuickLevelUpExpbooksItemList.
// Selects books for the next level. This does not authorize consumption or grant levels/talents.
public static class NativeHeroQuickLevelProjection
{
    private const long LuaExactIntegerLimit = 9007199254740991;

    public static NativeQuickLevelSelection Select(int level, long levelExperience, int levelLimit,
        long nextLevelExperience, IEnumerable<NativeQuickLevelItem> inventory)
    {
        if (level is < 1 or > 60 || levelLimit is < 1 or > 60 || levelExperience < 0 ||
            nextLevelExperience < 0 || levelExperience > LuaExactIntegerLimit || nextLevelExperience > LuaExactIntegerLimit)
            throw new ArgumentOutOfRangeException(nameof(level));
        var input = inventory.ToArray();
        if (input.Any(i => i.Id <= 0 || i.Count < 0 || i.Experience <= 0) ||
            input.Select(i => i.Id).Distinct().Count() != input.Length ||
            input.Select(i => i.Experience).Distinct().Count() != input.Length)
            throw new ArgumentException("Distinct original book IDs and XP values required", nameof(inventory));
        if (levelLimit <= level || levelExperience > nextLevelExperience) return Empty();
        var need = nextLevelExperience - levelExperience;
        var items = input.Where(i => i.Count > 0).OrderByDescending(i => i.Experience).ToArray();
        if (items.Length == 0) return Empty();
        long total = 0;
        foreach (var item in items) total = checked(total + checked(item.Count * item.Experience));
        if (total > LuaExactIntegerLimit) throw new ArgumentOutOfRangeException(nameof(inventory), "Outside exact original Lua integer domain");
        NativeQuickLevelSelection All() => Result(items.Select(i => i.Count).ToArray());
        NativeQuickLevelSelection Result(long[] counts)
        {
            var selected = items.Select((i, n) => new NativeQuickLevelSelectedItem(i.Id, counts[n]))
                .Where(i => i.Count > 0).OrderByDescending(i => i.Id).ToArray();
            long xp = 0;
            for (var n = 0; n < items.Length; n++) xp = checked(xp + checked(items[n].Experience * counts[n]));
            return new(xp, Array.AsReadOnly(selected));
        }
        if (total < need) return All();
        var greedy = new long[items.Length];
        var remaining = need;
        for (var n = 0; n < items.Length; n++)
        {
            greedy[n] = Math.Min(remaining / items[n].Experience, items[n].Count);
            remaining -= greedy[n] * items[n].Experience;
        }
        var chosen = greedy;
        if (remaining > 0)
        {
            long bestOverflow = long.MaxValue, bestCount = long.MaxValue;
            for (var n = 0; n < items.Length; n++)
            {
                if (greedy[n] >= items[n].Count) continue;
                var candidate = new long[items.Length];
                Array.Copy(greedy, candidate, n);
                candidate[n] = greedy[n] + 1;
                long xp = 0, count = 0;
                for (var j = 0; j <= n; j++) { xp = checked(xp + checked(candidate[j] * items[j].Experience)); count = checked(count + candidate[j]); }
                if (xp >= need && (xp - need < bestOverflow || xp - need == bestOverflow && count < bestCount))
                { bestOverflow = xp - need; bestCount = count; chosen = candidate; }
            }
        }
        var result = Result(chosen);
        return result.Experience < need ? All() : result;
    }

    private static NativeQuickLevelSelection Empty() => new(0, Array.AsReadOnly(Array.Empty<NativeQuickLevelSelectedItem>()));
}

public sealed record NativeQuickLevelItem(int Id, long Experience, long Count);
public sealed record NativeQuickLevelSelectedItem(int Id, long Count);
public sealed record NativeQuickLevelSelection(long Experience, System.Collections.ObjectModel.ReadOnlyCollection<NativeQuickLevelSelectedItem> Items);
