namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>How the quota screens write sizes and pick a colour for a level.</summary>
internal static class QuotaFormat
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    public static string Size(long bytes)
    {
        var value = (double)bytes;
        var i = 0;
        while (value >= 1024 && i < Units.Length - 1) { value /= 1024; i++; }
        return Bidi.Isolate(i == 0 ? $"{bytes} B" : $"{value:0.#} {Units[i]}");
    }

    /// <summary>"0 B / 5 GB", as one left-to-right run too: else a right-to-left page puts the limit first.</summary>
    public static string UsedOfLimit(long used, long limit) => Bidi.Isolate($"{Size(used)} / {Size(limit)}");

    /// <summary>The bar's tone for a warning level (0: none, 101: over the limit).</summary>
    public static string Tone(int level) => level switch { >= 101 => "over", >= 95 => "high", > 0 => "warn", _ => "ok" };

    public static long ToBytes(double amount, string unit) => (long)Math.Round(amount * (unit == "GB" ? 1024d * 1024 * 1024 : 1024d * 1024));
}
