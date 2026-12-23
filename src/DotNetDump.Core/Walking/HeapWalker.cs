using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using DotNetDump.Core.Models;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Core.Walking;

/// <summary>
/// Walks the whole heap once, segment by segment and in parallel, collecting what every
/// walk-scale command needs.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why not <see cref="ClrHeap.EnumerateObjects()"/>.</b> ClrMD resolves the type of every object
/// it enumerates, and for each array object that means a call into the DAC, which serializes all
/// callers behind one process-wide lock. Enumerating in parallel therefore burns more CPU without
/// finishing sooner. Stepping through memory here and asking ClrMD about each <em>type</em> once
/// was measured at about 12x faster on 4 cores (7.1 M objects: 0.15 s instead of 1.8 s).
/// </para>
/// <para>
/// <b>Why that is safe.</b> Objects are laid out back to back, so one wrong size makes the next
/// read land on something that is not a type, or the segment not end where the runtime says it
/// does. Either way that segment's result is thrown away and ClrMD's own enumeration is used for
/// it. The same goes for anything this does not attempt, such as 32-bit dumps.
/// </para>
/// </remarks>
internal static class HeapWalker {
	private const int PointerSize = 8;
	private const ulong MinObjectSize = 3 * PointerSize;

	// Object header (the 4 bytes before the MethodTable pointer), as defined by the runtime's
	// syncblk.h. With this bit set the header holds a hash code or sync block index, not a thin lock.
	private const uint HeaderIsHashOrSyncBlock = 0x08000000;
	private const uint HeaderPayloadMask = 0x03FFFFFF;

	/// <param name="includeObjects">Also keep a table of every object, at 16 bytes each.</param>
	public static HeapWalk Walk(ClrRuntime runtime, bool includeObjects) {
		var heap = runtime.Heap;
		var reader = runtime.DataTarget.DataReader;
		bool canWalkDirectly = heap.CanWalkHeap && reader.PointerSize == PointerSize;

		var allocationContexts = new Dictionary<ulong, ulong>();
		foreach (var context in heap.EnumerateAllocationContexts())
			allocationContexts[context.Start] = context.End;

		int fallbacks = 0;
		var segments = ForEachSegment(runtime, Environment.ProcessorCount, segment => {
			if (canWalkDirectly) {
				var direct = new SegmentCollector(includeObjects);
				if (TryWalkDirectly(heap, reader, segment, allocationContexts, direct)) {
					direct.Complete();
					return direct;
				}
			}

			Interlocked.Increment(ref fallbacks);
			var collector = new SegmentCollector(includeObjects);
			WalkWithClrMD(segment, collector);
			collector.Complete();
			return collector;
		});

		return new HeapWalk(
			Summarize(segments),
			includeObjects ? new HeapObjectTable(segments.Select(s => s.Objects!)) : null,
			fallbacks);
	}

	/// <summary>
	/// Runs <paramref name="work"/> for every segment and returns the results in segment order.
	/// </summary>
	/// <remarks>
	/// Runs one segment at a time where parallel reads would not help: when ClrMD does not allow
	/// them, or in a 32-bit process, which cannot use the lock-free reader (see
	/// <c>DumpContext.CreateOptions</c>).
	/// </remarks>
	public static TResult[] ForEachSegment<TResult>(ClrRuntime runtime, int maxParallelism, Func<ClrSegment, TResult> work) {
		var segments = runtime.Heap.Segments;
		var results = new TResult[segments.Length];

		// Largest first and handed out one by one, so no worker is left finishing a big one alone.
		var order = Enumerable.Range(0, segments.Length).OrderByDescending(i => segments[i].Length).ToArray();
		var options = new ParallelOptions {
			MaxDegreeOfParallelism = runtime.IsThreadSafe && Environment.Is64BitProcess ? maxParallelism : 1
		};

		try {
			Parallel.ForEach(Partitioner.Create(order, EnumerablePartitionerOptions.NoBuffering), options,
				i => results[i] = work(segments[i]));
		} catch (AggregateException ex) {
			// Callers report ex.Message to the user; "One or more errors occurred" would hide it.
			ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
		}

		return results;
	}

	/// <returns><c>false</c> if anything looked wrong, in which case <paramref name="collector"/> must be discarded.</returns>
	private static bool TryWalkDirectly(
		ClrHeap heap,
		IDataReader reader,
		ClrSegment segment,
		Dictionary<ulong, ulong> allocationContexts,
		SegmentCollector collector) {

		// Objects on the large and pinned heaps can be far bigger than any buffer, so reading ahead
		// there would mostly copy array contents nobody looks at.
		bool mayHoldLargeObjects = segment.Kind is GCSegmentKind.Large or GCSegmentKind.Pinned;
		int readSize = mayHoldLargeObjects ? 256 : 64 * 1024;

		var types = new Dictionary<ulong, (ClrType Type, int Id, ulong FixedSize)>();
		ulong address = segment.FirstObjectAddress;
		ulong end = segment.ObjectRange.End;
		ulong bufferStart = 0;
		int buffered = 0;
		byte[] buffer = ArrayPool<byte>.Shared.Rent(readSize);

		try {
			while (address < end) {
				if (allocationContexts.TryGetValue(address, out ulong contextEnd)) {
					// Memory reserved by a thread but not yet used; ends in space for a minimal object.
					if (contextEnd < address)
						return false;
					address = contextEnd + MinObjectSize;
					continue;
				}

				// Needs the header before the object and the MethodTable pointer at its start.
				if (address - PointerSize < bufferStart || address + PointerSize > bufferStart + (ulong)buffered) {
					bufferStart = address - PointerSize;
					buffered = reader.Read(bufferStart, buffer.AsSpan(0, (int)Math.Min((ulong)readSize, end - bufferStart)));
					if (buffered < 2 * PointerSize)
						return false;
				}

				int position = (int)(address - bufferStart);
				ulong methodTable = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(position));

				if (!types.TryGetValue(methodTable, out var known)) {
					// The GC borrows the low bits while it runs; leave that to ClrMD.
					if (methodTable % PointerSize != 0)
						return false;

					var type = heap.GetObjectType(address);
					if (type == null || type.MethodTable != methodTable)
						return false;

					ulong fixedSize = type.ComponentSize == 0 ? heap.GetObject(address, type).Size : 0;
					known = (type, collector.AddType(type), fixedSize);
					types[methodTable] = known;
				}

				ulong size = known.FixedSize != 0 ? known.FixedSize : heap.GetObject(address, known.Type).Size;
				if (size < MinObjectSize || size > end - address)
					return false;

				uint header = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(position - sizeof(uint)));
				bool isThinLock = (header & HeaderIsHashOrSyncBlock) == 0
					&& (header & HeaderPayloadMask) != 0
					&& HasThinLock(heap.GetObject(address, known.Type));

				collector.AddObject(address, known.Id, size, isThinLock);
				address += (size + PointerSize - 1) & ~(ulong)(PointerSize - 1);
			}
		} finally {
			ArrayPool<byte>.Shared.Return(buffer);
		}

		return address == end;
	}

	private static void WalkWithClrMD(ClrSegment segment, SegmentCollector collector) {
		// Keyed by 0 for an object whose type cannot be resolved; no real type lives there.
		var types = new Dictionary<ulong, int>();

		foreach (var obj in segment.EnumerateObjects()) {
			ulong methodTable = obj.Type?.MethodTable ?? 0;
			if (!types.TryGetValue(methodTable, out int typeId)) {
				typeId = collector.AddType(obj.Type);
				types[methodTable] = typeId;
			}

			// Asking a damaged object for its size throws. Listing it with none is more useful than
			// failing the command, since damaged dumps are exactly the ones people need to look into.
			ulong size = obj.Type == null ? 0 : obj.Size;
			collector.AddObject(obj.Address, typeId, size, HasThinLock(obj));
		}
	}

	private static bool HasThinLock(ClrObject obj) {
		try {
			return obj.GetThinLock() != null;
		} catch (Exception) {
			// An unreadable header on one object must not cost the caller the whole walk.
			return false;
		}
	}

	private static HeapSummary Summarize(IEnumerable<SegmentCollector> segments) {
		var summary = new HeapSummary();
		var byMethodTable = new Dictionary<ulong, HeapStatItem>();

		foreach (var segment in segments) {
			foreach (var type in segment.Types) {
				if (!type.IsResolved)
					continue;

				if (!byMethodTable.TryGetValue(type.MethodTable, out var item)) {
					item = new HeapStatItem { TypeName = type.Name, MethodTable = type.MethodTable };
					byMethodTable[type.MethodTable] = item;
					summary.Statistics.Add(item);
				}

				item.Count += type.Count;
				item.TotalSize += type.TotalSize;
			}

			summary.ExceptionAddresses.AddRange(segment.Exceptions);
			summary.ThinLockAddresses.AddRange(segment.ThinLocks);
		}

		return summary;
	}

	/// <summary>Accumulates one segment's results. Used by a single worker, so nothing here is synchronized.</summary>
	private sealed class SegmentCollector(bool includeObjects) {
		private List<ulong> _addresses = new();
		private List<int> _typeIds = new();
		private List<uint> _sizes = new();
		private Dictionary<int, ulong>? _largeSizes;

		public List<TypeTally> Types { get; } = new();
		public List<ulong> Exceptions { get; } = new();
		public List<ulong> ThinLocks { get; } = new();

		/// <summary>Set by <see cref="Complete"/> when objects were asked for.</summary>
		public SegmentObjects? Objects { get; private set; }

		public int AddType(ClrType? type) {
			Types.Add(new TypeTally(type));
			return Types.Count - 1;
		}

		public void AddObject(ulong address, int typeId, ulong size, bool isThinLock) {
			var type = Types[typeId];
			type.Count++;
			type.TotalSize += (long)size;

			if (type.IsException)
				Exceptions.Add(address);
			if (isThinLock)
				ThinLocks.Add(address);
			if (!includeObjects)
				return;

			if (size >= SegmentObjects.LargeSizeMarker)
				(_largeSizes ??= new())[_addresses.Count] = size;

			_addresses.Add(address);
			_typeIds.Add(typeId);
			_sizes.Add((uint)Math.Min(size, SegmentObjects.LargeSizeMarker));
		}

		/// <summary>
		/// Trims the object lists to size as each segment finishes, rather than holding the spare
		/// capacity of all of them until the walk ends.
		/// </summary>
		public void Complete() {
			if (!includeObjects)
				return;

			Objects = new SegmentObjects {
				Addresses = _addresses.ToArray(),
				TypeIds = _typeIds.ToArray(),
				Sizes = _sizes.ToArray(),
				Types = Types.Select(t => new SegmentType(t.MethodTable, t.Name, t.Count)).ToArray(),
				LargeSizes = _largeSizes
			};
			_addresses = new();
			_typeIds = new();
			_sizes = new();
		}
	}

	private sealed class TypeTally(ClrType? type) {
		public bool IsResolved { get; } = type != null;
		public ulong MethodTable { get; } = type?.MethodTable ?? 0;
		public string? Name { get; } = type?.Name;
		public bool IsException { get; } = type?.IsException ?? false;
		public int Count { get; set; }
		public long TotalSize { get; set; }
	}
}