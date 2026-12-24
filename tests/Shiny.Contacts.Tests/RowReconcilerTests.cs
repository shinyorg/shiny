using Shiny.Contacts.Internals;
using Xunit;

namespace Shiny.Contacts.Tests;


/// <summary>
/// An update writes each value back to the stored row it was read from, so what the model does not carry (phonetic
/// names, PO boxes, primary flags, exact labels) survives.
/// </summary>
public class RowReconcilerTests
{
    record Row(int Id, string Value);


    static RowReconciler.Plan<string, Row> Match(string[] items, params Row[] rows)
        => RowReconciler.Match(items, rows, x => RowReconciler.Key(x), r => RowReconciler.Key(r.Value));


    [Fact]
    public void UnchangedValuesKeepTheirRowsInAnyOrder()
    {
        var plan = Match(["b", "a"], new Row(1, "a"), new Row(2, "b"));

        Assert.Equal([("b", 2), ("a", 1)], plan.Matched.Select(x => (x.Item, x.Row.Id)));
        Assert.Empty(plan.Inserts);
        Assert.Empty(plan.Deletes);
    }


    [Fact]
    public void AnEditedValueUpdatesItsRowInPlace()
    {
        var plan = Match(["a", "c"], new Row(1, "a"), new Row(2, "b"));

        Assert.Contains(plan.Matched, x => x.Item == "c" && x.Row.Id == 2);
        Assert.Empty(plan.Inserts);
        Assert.Empty(plan.Deletes);
    }


    [Fact]
    public void NewValuesInsertAndRemovedValuesDelete()
    {
        var added = Match(["a", "b"], new Row(1, "a"));
        Assert.Equal(["b"], added.Inserts);
        Assert.Empty(added.Deletes);

        var removed = Match(["a"], new Row(1, "a"), new Row(2, "b"));
        Assert.Empty(removed.Inserts);
        Assert.Equal([2], removed.Deletes.Select(x => x.Id));
    }


    [Fact]
    public void DuplicateValuesEachTakeTheirOwnRow()
    {
        var plan = Match(["a", "a"], new Row(1, "a"), new Row(2, "a"));

        Assert.Equal([1, 2], plan.Matched.Select(x => x.Row.Id).Order());
    }


    [Fact]
    public void KeysIgnoreWhitespaceAndTreatNullAsEmpty()
    {
        Assert.Equal(RowReconciler.Key(" 555 ", null), RowReconciler.Key("555", ""));
        Assert.NotEqual(RowReconciler.Key("a", "b"), RowReconciler.Key("ab", null));
        Assert.True(RowReconciler.Same(null, "  "));
    }
}
