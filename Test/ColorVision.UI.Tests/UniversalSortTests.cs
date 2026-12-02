#pragma warning disable CA1707,CA1861
using ColorVision.UI.Sorts;
using System.Collections.ObjectModel;

namespace ColorVision.UI.Tests;

public class UniversalSortTests
{
	[Fact]
	public void SortByProperty_UsesLogicalStringOrder()
	{
		var items = new ObservableCollection<SortSample>
		{
			new() { Name = "file10" },
			new() { Name = "file2" },
			new() { Name = "file1" }
		};

		items.SortByProperty(nameof(SortSample.Name));

		Assert.Equal(new[] { "file1", "file2", "file10" }, items.Select(item => item.Name));
	}

	[Fact]
	public void SortByProperty_SortsNullableValues()
	{
		var items = new ObservableCollection<SortSample>
		{
			new() { NullableNumber = 2 },
			new() { NullableNumber = null },
			new() { NullableNumber = 1 }
		};

		items.SortByProperty(nameof(SortSample.NullableNumber));

		Assert.Equal(new int?[] { null, 1, 2 }, items.Select(item => item.NullableNumber));
	}

	[Fact]
	public void SortByProperty_SortsNestedPropertyPathDescending()
	{
		var items = new ObservableCollection<SortSample>
		{
			new() { Child = new SortChild { Rank = 2 } },
			new() { Child = null },
			new() { Child = new SortChild { Rank = 3 } }
		};

		items.SortByProperty("Child.Rank", descending: true);

		Assert.Equal(new int?[] { 3, 2, null }, items.Select(item => item.Child?.Rank));
	}

	[Fact]
	public void SortByProperty_MovesExactRowsAndKeepsRepeatReferencesStable()
	{
		var repeated = new EqualSortSample(1);
		var sameRank = new EqualSortSample(1);
		var later = new EqualSortSample(2);
		var earlier = new EqualSortSample(0);
		var items = new ObservableCollection<EqualSortSample> { repeated, sameRank, later, repeated, earlier };
		int notifications = 0;
		items.CollectionChanged += (_, args) =>
		{
			Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Move, args.Action);
			notifications++;
		};

		items.SortByProperty(nameof(EqualSortSample.Rank));

		Assert.Collection(items, item => Assert.Same(earlier, item), item => Assert.Same(repeated, item),
			item => Assert.Same(sameRank, item), item => Assert.Same(repeated, item), item => Assert.Same(later, item));
		Assert.True(notifications > 0);
		notifications = 0;
		items.SortByProperty(nameof(EqualSortSample.Rank));
		Assert.Equal(0, notifications);
	}

	private sealed class EqualSortSample(int rank)
	{
		public int Rank { get; } = rank;
		public override bool Equals(object? obj) => obj is EqualSortSample;
		public override int GetHashCode() => 0;
	}

	private sealed class SortSample
	{
		public string Name { get; set; } = string.Empty;

		public int? NullableNumber { get; set; }

		public SortChild? Child { get; set; }
	}

	private sealed class SortChild
	{
		public int Rank { get; set; }
	}
}
