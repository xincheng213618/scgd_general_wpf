#pragma warning disable CA1707,CA1861
using ColorVision.UI.Sorts;
using System.Collections.ObjectModel;

namespace ColorVision.UI.Tests;

public class UniversalSortTests
{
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
}
