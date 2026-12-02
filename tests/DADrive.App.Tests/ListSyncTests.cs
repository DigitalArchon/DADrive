// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using System.Collections.Specialized;
using DADrive.App.ViewModels;

namespace DADrive.App.Tests;

/// <summary>A list on screen is brought up to date by touching only the rows that changed.</summary>
public sealed class ListSyncTests
{
    private sealed record Row(string Source);

    private static (ObservableCollection<Row> Rows, List<NotifyCollectionChangedAction> Changes) Rows(params string[] sources)
    {
        var rows = new ObservableCollection<Row>(sources.Select(s => new Row(s)));
        var changes = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, e) => changes.Add(e.Action);

        return (rows, changes);
    }

    private static void Update(ObservableCollection<Row> rows, params string[] wanted) => ListSync.Update(rows, wanted, row => row.Source, source => new Row(source));

    [Fact]
    public void Nothing_changed_touches_nothing_and_keeps_every_row()
    {
        var (rows, changes) = Rows("a", "b", "c");
        var before = rows.ToList();

        Update(rows, "a", "b", "c");

        Assert.Empty(changes);
        Assert.True(before.SequenceEqual(rows, ReferenceEqualityComparer.Instance));
    }

    [Fact]
    public void One_changed_row_is_replaced_where_it_stands_and_the_others_are_the_same_rows()
    {
        var (rows, changes) = Rows("a", "b 10%", "c");
        var (a, c) = (rows[0], rows[2]);

        Update(rows, "a", "b 20%", "c");

        Assert.Equal([NotifyCollectionChangedAction.Replace], changes);
        Assert.Equal(["a", "b 20%", "c"], rows.Select(r => r.Source));
        Assert.Same(a, rows[0]);
        Assert.Same(c, rows[2]);
    }

    [Fact]
    public void A_new_row_at_the_top_of_a_full_list_is_one_row_in_and_one_out()
    {
        var (rows, changes) = Rows("a", "b", "c");
        var (a, b) = (rows[0], rows[1]);

        Update(rows, "new", "a", "b");

        Assert.Equal([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Remove], changes);
        Assert.Equal(["new", "a", "b"], rows.Select(r => r.Source));
        Assert.Same(a, rows[1]);
        Assert.Same(b, rows[2]);
    }

    [Fact]
    public void Rows_that_went_are_taken_out_and_what_follows_stays()
    {
        var (rows, changes) = Rows("a", "b", "c", "d");
        var d = rows[3];

        Update(rows, "a", "d");

        Assert.All(changes, change => Assert.Equal(NotifyCollectionChangedAction.Remove, change));
        Assert.Equal(["a", "d"], rows.Select(r => r.Source));
        Assert.Same(d, rows[1]);
    }

    [Theory]
    [InlineData("", "a,b,c")]
    [InlineData("a,b,c", "")]
    [InlineData("a,b,c", "c,b,a")]
    [InlineData("a,b,c,d,e", "e,x,a,y,c")]
    [InlineData("a,a,b", "a,b,a,a")]
    [InlineData("a,b", "b,b,a,a,c")]
    public void Whatever_the_change_the_list_ends_as_wanted(string from, string to)
    {
        static string[] Split(string text) => text.Length == 0 ? [] : text.Split(',');
        var (rows, _) = Rows(Split(from));

        Update(rows, Split(to));

        Assert.Equal(Split(to), rows.Select(r => r.Source));
    }
}
