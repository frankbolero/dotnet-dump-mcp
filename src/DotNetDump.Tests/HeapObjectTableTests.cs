using DotNetDump.Core.Models;
using DotNetDump.Core.Walking;

namespace DotNetDump.Tests;

public class HeapObjectTableTests {
	private const ulong FiveGigabytes = 5UL << 30;

	/// <summary>
	/// Three segments, reported out of address order, with repeated sizes, a type that occurs in two
	/// of them, an unresolvable type and an object too large for the compact size column.
	/// </summary>
	private static readonly SegmentObjects[] Segments = [
		Segment(0x5000, [(1, "App.Order"), (2, "App.OrderLine[]")], (0, 24), (1, 64), (0, 24), (1, 32), (0, 24)),
		Segment(0x9000, [(2, "App.OrderLine[]"), (0, null)], (0, 64), (1, 24), (0, FiveGigabytes)),
		Segment(0x9900, []),
		Segment(0x1000, [(3, "System.String"), (1, "App.Order")], (0, 40), (0, 64), (1, 24)),
	];

	private static SegmentObjects Segment(ulong start, (ulong MethodTable, string? Name)[] types, params (int Type, ulong Size)[] objects) => new() {
		Addresses = objects.Select((_, i) => start + (ulong)i * 0x10).ToArray(),
		TypeIds = objects.Select(o => o.Type).ToArray(),
		Sizes = objects.Select(o => (uint)Math.Min(o.Size, SegmentObjects.LargeSizeMarker)).ToArray(),
		Types = types.Select((t, id) => new SegmentType(t.MethodTable, t.Name, objects.Count(o => o.Type == id))).ToArray(),
		LargeSizes = objects.Select((o, i) => (o.Size, i)).Where(o => o.Size >= SegmentObjects.LargeSizeMarker).ToDictionary(o => o.i, o => o.Size)
	};

	/// <summary>The straightforward way to get the same answer: materialize everything, then sort.</summary>
	private static List<HeapObjectItem> Expected(string? filter, string? sortBy, SortDirection direction) {
		var all = Segments.SelectMany(s => s.Addresses.Select((address, i) => new HeapObjectItem {
			Address = address,
			MethodTable = s.Types[s.TypeIds[i]].MethodTable,
			Size = s.SizeOf(i),
			TypeName = s.Types[s.TypeIds[i]].Name
		})).Where(o => filter == null || (o.TypeName?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false));

		return (sortBy, direction) switch {
			("Size", SortDirection.Asc) => all.OrderBy(o => o.Size).ToList(),
			("Size", _) => all.OrderByDescending(o => o.Size).ToList(),
			("Address", SortDirection.Asc) => all.OrderBy(o => o.Address).ToList(),
			("Address", _) => all.OrderByDescending(o => o.Address).ToList(),
			_ => all.ToList()
		};
	}

	[Theory]
	[InlineData(null)]
	[InlineData("Size")]
	[InlineData("Address")]
	public void Query_ReturnsTheSamePagesAsSortingEverything(string? sortBy) {
		var table = new HeapObjectTable(Segments);

		foreach (var direction in new[] { SortDirection.Asc, SortDirection.Desc })
			foreach (string? filter in new[] { null, "order", "STRING", "OrderLine", "", "missing" }) {
				var expected = Expected(filter, sortBy, direction);

				foreach (int offset in new[] { 0, 1, 4, 100, -3 })
					foreach (int limit in new[] { 0, 1, 3, 100, int.MaxValue, -1 }) {
						var page = table.Query(new QueryParameters { SortBy = sortBy, SortDirection = direction, Offset = offset, Limit = limit }, filter);

						Assert.Equal(expected.Count, page.TotalAvailable);
						Assert.Equal(
							expected.Skip(offset).Take(limit).Select(o => (o.Address, o.MethodTable, o.Size, o.TypeName)),
							page.Items.Select(o => (o.Address, o.MethodTable, o.Size, o.TypeName)));
					}
			}
	}

	[Fact]
	public void Query_ReportsTheRealSizeOfAnObjectOver4GB() {
		var page = new HeapObjectTable(Segments).Query(new QueryParameters { SortBy = "Size", Limit = 1 }, null);

		Assert.Equal(FiveGigabytes, Assert.Single(page.Items).Size);
	}
}