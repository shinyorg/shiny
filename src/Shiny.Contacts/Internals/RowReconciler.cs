namespace Shiny.Contacts.Internals;


/// <summary>
/// Pairs the values of an updated <see cref="Contact"/> with the platform rows / labeled values they were read from.
/// </summary>
/// <remarks>
/// <para>The model carries only some of what a platform stores (Android rows hold phonetic names, PO boxes, primary
/// flags and types outside the enums; Apple addresses hold a sub-locality and an ISO country code). Rebuilding every
/// value from the model on update silently drops all of that, so an update instead keeps each value's original row and
/// writes only what changed.</para>
/// <para>Values are matched by key first, so unchanged values (in any order) keep their rows untouched. What is left is
/// paired in order - an edited value updates its row in place rather than replacing it. Anything still left over is an
/// insert (a new value) or a delete (a removed one).</para>
/// </remarks>
static class RowReconciler
{
    public sealed record Plan<TItem, TRow>(
        IReadOnlyList<(TItem Item, TRow Row)> Matched,
        IReadOnlyList<TItem> Inserts,
        IReadOnlyList<TRow> Deletes
    );


    public static Plan<TItem, TRow> Match<TItem, TRow>(
        IEnumerable<TItem> items,
        IEnumerable<TRow> rows,
        Func<TItem, string> itemKey,
        Func<TRow, string> rowKey
    )
    {
        var remainingRows = rows.ToList();
        var matched = new List<(TItem, TRow)>();
        var unmatched = new List<TItem>();

        foreach (var item in items)
        {
            var key = itemKey(item);
            var index = remainingRows.FindIndex(r => String.Equals(rowKey(r), key, StringComparison.Ordinal));
            if (index < 0)
            {
                unmatched.Add(item);
            }
            else
            {
                matched.Add((item, remainingRows[index]));
                remainingRows.RemoveAt(index);
            }
        }

        var pairs = Math.Min(unmatched.Count, remainingRows.Count);
        for (var i = 0; i < pairs; i++)
            matched.Add((unmatched[i], remainingRows[i]));

        return new Plan<TItem, TRow>(
            matched,
            unmatched.Skip(pairs).ToList(),
            remainingRows.Skip(pairs).ToList()
        );
    }


    /// <summary>Joins value parts into one key, treating null, empty and surrounding whitespace alike.</summary>
    public static string Key(params string?[] parts)
        => String.Join("\u001F", parts.Select(Normalize));


    /// <summary>Null, empty and whitespace are the same value; anything else is compared as trimmed text.</summary>
    public static string Normalize(string? value)
        => String.IsNullOrWhiteSpace(value) ? String.Empty : value.Trim();


    public static bool Same(string? a, string? b)
        => String.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);
}
