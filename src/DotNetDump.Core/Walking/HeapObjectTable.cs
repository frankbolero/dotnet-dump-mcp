using System;
using System.Collections.Generic;
using System.Linq;

using DotNetDump.Core.Models;

namespace DotNetDump.Core.Walking;

/// <summary>A type as seen within one segment, with the number of its objects there.</summary>
public readonly record struct SegmentType(ulong MethodTable, string? Name, int Count);

/// <summary>The objects of one segment, in address order. The three arrays are parallel.</summary>
public sealed class SegmentObjects {
	/// <summary>Stands in for a size that does not fit; the real one is in <see cref="LargeSizes"/>.</summary>
	public const uint LargeSizeMarker = uint.MaxValue;

	public required ulong[] Addresses { get; init; }

	/// <summary>Indexes into <see cref="Types"/>.</summary>
	public required int[] TypeIds { get; init; }

	public required uint[] Sizes { get; init; }

	public required SegmentType[] Types { get; init; }

	/// <summary>Object index to size, for objects of 4 GB and up.</summary>
	public IReadOnlyDictionary<int, ulong>? LargeSizes { get; init; }

	public ulong SizeOf(int index) {
		uint size = Sizes[index];
		return size == LargeSizeMarker ? LargeSizes![index] : size;
	}
}

/// <summary>
/// Every object on the heap at 16 bytes each, queryable by type, size and address without another
/// walk. Pages are picked out without materializing or sorting the rest.
/// </summary>
public sealed class HeapObjectTable {
	private readonly IReadOnlyList<SegmentObjects> _heapOrder;
	private readonly IReadOnlyList<SegmentObjects> _addressOrder;

	/// <param name="segments">Segments in the order the heap reports them.</param>
	public HeapObjectTable(IEnumerable<SegmentObjects> segments) {
		_heapOrder = segments.Where(s => s.Addresses.Length > 0).ToList();
		// Segments never overlap, so ordering them orders every object.
		_addressOrder = _heapOrder.OrderBy(s => s.Addresses[0]).ToList();
	}

	/// <summary>
	/// Returns one page of the objects whose type name contains <paramref name="typeFilter"/>
	/// (ignoring case), or of all objects when it is null. Sorts by <c>size</c> or <c>address</c>;
	/// anything else means heap order. Equal sizes stay in heap order.
	/// </summary>
	public PagedResult<HeapObjectItem> Query(QueryParameters parameters, string? typeFilter) {
		string? sortBy = parameters.SortBy?.ToLowerInvariant();
		bool descending = parameters.SortDirection == SortDirection.Desc;

		var segments = (sortBy == "address" ? _addressOrder : _heapOrder)
			.Select(s => new Matches(s, typeFilter))
			.Where(m => m.Count > 0)
			.ToList();

		long total = segments.Sum(m => (long)m.Count);
		long offset = Math.Max(0, parameters.Offset);
		long end = Math.Min(total, offset + Math.Max(0, parameters.Limit));

		var items = offset >= end ? new List<HeapObjectItem>()
			: sortBy == "size" ? PageBySize(segments, offset, end, descending)
			: PageInOrder(segments, offset, end, reverse: sortBy == "address" && descending);

		return new PagedResult<HeapObjectItem>(items, checked((int)total), parameters.Offset, parameters.Limit);
	}

	private static List<HeapObjectItem> PageInOrder(List<Matches> segments, long offset, long end, bool reverse) {
		var items = new List<HeapObjectItem>();
		long skip = offset;
		long take = end - offset;

		foreach (var matches in reverse ? Enumerable.Reverse(segments) : segments) {
			if (skip >= matches.Count) {
				skip -= matches.Count;
				continue;
			}

			int length = matches.Segment.Addresses.Length;
			for (int i = 0; i < length; i++) {
				int index = reverse ? length - 1 - i : i;
				if (!matches.Includes(index))
					continue;

				if (skip > 0) {
					skip--;
					continue;
				}

				items.Add(matches.Item(index));
				if (--take == 0)
					return items;
			}
		}

		return items;
	}

	private static List<HeapObjectItem> PageBySize(List<Matches> segments, long offset, long end, bool descending) {
		// Holds the best `end` objects seen so far, worst on top, so the rest never need sorting.
		// The rank is negated where needed to make "smaller is worse" true for both directions.
		var best = new PriorityQueue<(Matches Matches, int Index), (long Rank, long Sequence)>();
		long sequence = 0;

		foreach (var matches in segments) {
			for (int i = 0; i < matches.Segment.Addresses.Length; i++) {
				if (!matches.Includes(i))
					continue;

				long size = (long)matches.Segment.SizeOf(i);
				// Of two equal sizes the later one is worse.
				var priority = (descending ? size : -size, -sequence++);

				if (best.Count < end)
					best.Enqueue((matches, i), priority);
				else
					best.EnqueueDequeue((matches, i), priority);
			}
		}

		var items = new HeapObjectItem[end - offset];
		for (long position = end - 1; position >= offset; position--) {
			var (matches, index) = best.Dequeue();
			items[position - offset] = matches.Item(index);
		}
		return items.ToList();
	}

	/// <summary>One segment with the type filter resolved, so that testing an object is an array lookup.</summary>
	private sealed class Matches {
		private readonly bool[] _typeMatches;

		public SegmentObjects Segment { get; }

		/// <summary>Matching objects, known from the per-type counts without looking at any object.</summary>
		public int Count { get; }

		public Matches(SegmentObjects segment, string? typeFilter) {
			Segment = segment;
			_typeMatches = new bool[segment.Types.Length];

			for (int i = 0; i < _typeMatches.Length; i++) {
				var type = segment.Types[i];
				_typeMatches[i] = typeFilter == null || (type.Name?.Contains(typeFilter, StringComparison.OrdinalIgnoreCase) ?? false);
				if (_typeMatches[i])
					Count += type.Count;
			}
		}

		public bool Includes(int index) => _typeMatches[Segment.TypeIds[index]];

		public HeapObjectItem Item(int index) {
			var type = Segment.Types[Segment.TypeIds[index]];
			return new HeapObjectItem {
				Address = Segment.Addresses[index],
				MethodTable = type.MethodTable,
				Size = Segment.SizeOf(index),
				TypeName = type.Name
			};
		}
	}
}