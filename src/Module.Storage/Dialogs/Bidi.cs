namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>Keeps a size in its own order on a right-to-left page: "0 B", not "B 0".</summary>
internal static class Bidi
{
    /// <summary>
    /// The text as one run with a direction of its own, what <c>&lt;bdi&gt;</c> does (U+2068 … U+2069), for the places
    /// markup cannot reach: translated sentences, <c>&lt;option&gt;</c> text, attributes. The run takes the direction of
    /// its first letter (left to right for "5 GB", right to left for "5 بايت"); the sentence around it keeps the page's.
    /// </summary>
    public static string Isolate(string text) => $"\u2068{text}\u2069";
}
