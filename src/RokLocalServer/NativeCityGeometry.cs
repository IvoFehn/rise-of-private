public static class NativeCityGeometry
{
    public static (int X, int Y) TownCenterPosition()
    {
        var value = Environment.GetEnvironmentVariable("ROK_TOWN_CENTER_POS");
        if (string.IsNullOrWhiteSpace(value)) return (0, 0);
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var x) ||
            !int.TryParse(parts[1], out var y) || x < 0 || x > 40 || y < 0 || y > 40)
            throw new InvalidOperationException("ROK_TOWN_CENTER_POS must be two coordinates from 0 to 40.");
        return (x, y);
    }
}
