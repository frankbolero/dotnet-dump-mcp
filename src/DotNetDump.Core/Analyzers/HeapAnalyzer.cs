using System;
using System.Collections.Generic;
using System.Linq;

using DotNetDump.Core.Caching;
using DotNetDump.Core.Models;
using DotNetDump.Core.Utilities;
using DotNetDump.Core.Walking;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Core.Analyzers {
	public class HeapAnalyzer {
		private const int MaxStringPreviewLength = 200;
		private const int MaxArrayPreviewSize = 10;

		/// <summary>
		/// Bumped whenever one of the cached models below changes shape, so a stale on-disk entry
		/// from an older build cannot be deserialized and served as if it matched the current
		/// contract (CLI_DESIGN.md §6.1).
		/// </summary>
		private const int CacheSchemaVersion = 1;

		/// <summary>
		/// ClrMD's integrity checks spend much of their time behind a process-wide lock, so threads
		/// beyond a few only add contention.
		/// </summary>
		private const int MaxVerifyParallelism = 4;

		/// <summary>
		/// Overrides <see cref="RootPathFinder.DefaultMaxNodesVisited"/> when <c>gcroot</c> is not
		/// given an explicit <c>maxNodesVisited</c>. Set to <c>"0"</c> for unlimited (see the memory
		/// caveat on <see cref="GetGCRoots"/>).
		/// </summary>
		public const string GCRootMaxNodesVariable = "DNDUMP_GCROOT_MAX_NODES";

		private readonly IDumpContext _context;
		private readonly IAnalysisCache _cache;

		public HeapAnalyzer(IDumpContext context, IAnalysisCache? cache = null) {
			_context = context;
			_cache = cache ?? NullAnalysisCache.Instance;
		}

		private ClrHeap GetHeap() {
			if (!_context.IsLoaded || _context.Heap == null)
				throw new InvalidOperationException("No dump loaded. Please use 'load_dump' tool first.");
			return _context.Heap;
		}

		private void RequireLoadedDump() => GetHeap();

		public PagedResult<HeapStatItem> GetHeapStatistics(QueryParameters parameters) {
			// Sorting and paging happen after the cache lookup, so one entry serves every variant.
			RequireLoadedDump();
			List<HeapStatItem> stats = HeapWalkResults.GetSummary(_context, _cache).Statistics;

			IEnumerable<HeapStatItem> sorted = stats;
			if (parameters.SortBy?.ToLower() == "count") {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(s => s.Count) : sorted.OrderByDescending(s => s.Count);
			} else if (parameters.SortBy?.ToLower() == "typename") {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(s => s.TypeName) : sorted.OrderByDescending(s => s.TypeName);
			} else {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(s => s.TotalSize) : sorted.OrderByDescending(s => s.TotalSize);
			}

			var page = sorted.Skip(parameters.Offset).Take(parameters.Limit).ToList();
			return new PagedResult<HeapStatItem>(page, stats.Count, parameters.Offset, parameters.Limit);
		}

		/// <summary>
		/// Lists objects whose type name contains <paramref name="typeFilter"/>. Deliberately not
		/// cached on disk: serialized, the objects of a large heap run to gigabytes and take longer to
		/// read back than to collect again.
		/// </summary>
		public PagedResult<HeapObjectItem> GetObjects(QueryParameters parameters, string? typeFilter = null) {
			RequireLoadedDump();
			return _context.GetHeapWalk(includeObjects: true).Objects!.Query(parameters, typeFilter);
		}

		/// <summary>
		/// Finds retention paths from GC roots to <paramref name="targetAddress"/>.
		/// <para>
		/// Note that <c>ClrHeap.EnumerateRoots()</c> already includes stack roots and static/thread-static
		/// roots, so it is the single source here — enumerating per-thread stack roots as well would
		/// report every stack root twice.
		/// </para>
		/// <para>
		/// <paramref name="maxNodesVisited"/> bounds each BFS pass (see the per-pass-vs-total discussion
		/// on <see cref="RootPathFinder.FindPaths"/>). When omitted, the budget comes from the
		/// <see cref="GCRootMaxNodesVariable"/> environment variable, else
		/// <see cref="RootPathFinder.DefaultMaxNodesVisited"/>. <c>0</c> means unlimited, which is
		/// conclusive but not free: peak memory scales with nodes visited, roughly 40 bytes/node
		/// (~4 GB at 100M). Check <see cref="GCRootSearchInfo.Truncated"/> before treating an empty
		/// result as proof the object is unrooted.
		/// </para>
		/// </summary>
		public GCRootSearchInfo GetGCRoots(ulong targetAddress, QueryParameters parameters, int maxPaths = 4, int? maxNodesVisited = null) {
			var runtime = _context.Runtime;
			if (runtime == null) return new GCRootSearchInfo { TargetAddress = targetAddress };

			var heap = GetHeap();

			// Map thread stack-slot addresses back to their owning thread so a stack root can say
			// which thread it belongs to.
			// Slot address 0 shows up for roots the runtime cannot place, so it identifies nothing.
			var stackRootOwners = new Dictionary<ulong, ClrThread>();
			foreach (var thread in runtime.Threads) {
				foreach (var stackRoot in thread.EnumerateStackRoots()) {
					if (stackRoot.Address != 0)
						stackRootOwners[stackRoot.Address] = thread;
				}
			}

			var candidates = heap.EnumerateRoots()
				.Where(r => r.Object.Address != 0)
				.Select(r => {
					stackRootOwners.TryGetValue(r.Address, out var owner);
					return new RootCandidate(
						ObjectAddress: r.Object.Address,
						Kind: r.RootKind.ToString(),
						RootAddress: r.Address,
						ManagedThreadId: owner?.ManagedThreadId,
						OSThreadId: owner?.OSThreadId,
						IsPinned: r.IsPinned,
						IsInterior: r.IsInterior);
				});

			int effectiveMaxNodes = ResolveMaxNodesVisited(maxNodesVisited);

			var search = RootPathFinder.FindPaths(
				targetAddress,
				candidates,
				address => heap.GetObject(address)
					.EnumerateReferenceAddresses(carefully: true, considerDependantHandles: true),
				maxPaths,
				effectiveMaxNodes);

			var pathInfos = search.Paths.Select(p => new GCRootPathInfo {
				RootAddress = p.Root.RootAddress,
				RootKind = p.Root.Kind,
				ManagedThreadId = p.Root.ManagedThreadId,
				OSThreadId = p.Root.OSThreadId,
				IsPinned = p.Root.IsPinned,
				IsInterior = p.Root.IsInterior,
				TargetAddress = targetAddress,
				Path = p.Path.Select(address => {
					var obj = heap.GetObject(address);
					return new GCRootPathNode {
						Address = address,
						TypeName = obj.Type?.Name,
						Size = obj.IsNull ? 0 : obj.Size
					};
				}).ToList()
			});

			return new GCRootSearchInfo {
				TargetAddress = targetAddress,
				Paths = pathInfos.Skip(parameters.Offset).Take(parameters.Limit).ToList(),
				NodesVisited = search.NodesVisited,
				Truncated = search.Truncated,
			};
		}

		/// <summary>Resolves the <c>gcroot</c> traversal budget: an explicit argument wins, then
		/// <see cref="GCRootMaxNodesVariable"/>, then <see cref="RootPathFinder.DefaultMaxNodesVisited"/>.
		/// A malformed environment variable is ignored rather than thrown, consistent with this class
		/// not validating its other environment inputs strictly.</summary>
		private static int ResolveMaxNodesVisited(int? requested) {
			if (requested.HasValue)
				return requested.Value;

			string? env = Environment.GetEnvironmentVariable(GCRootMaxNodesVariable);
			if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env, out int parsed))
				return parsed;

			return RootPathFinder.DefaultMaxNodesVisited;
		}

		public ObjectDetails GetObjectDetails(ulong address) {
			var heap = GetHeap();
			var obj = heap.GetObject(address);
			if (obj.IsNull)
				throw new ArgumentException($"Object at {address:X} is null or invalid.");
			var details = new ObjectDetails {
				Address = obj.Address,
				TypeName = obj.Type?.Name ?? "<unknown>",
				Size = obj.Size,
				MethodTable = obj.Type?.MethodTable ?? 0
			};
			// Handle strings
			if (obj.Type?.Name == "System.String") {
				details.Value = GetObjectValue(obj);
			}
			// Handle collections
			if (obj.Type != null && obj.Type.IsArray) {
				details.Value = $"Array of {obj.Type.ComponentType?.Name}, Count: {obj.AsArray().Length}";
				var array = obj.AsArray();
				var limit = Math.Min(array.Length, MaxArrayPreviewSize);
				for (int i = 0; i < limit; i++) {
					var element = array.GetObjectValue(i);
					details.Fields.Add(new ObjectField {
						Name = $"[{i}]",
						TypeName = element.Type?.Name ?? "<unknown>",
						Value = GetObjectValue(element),
						Address = element.Address,
						IsReference = element.Type?.IsObjectReference ?? false,
						Offset = -1
					});
				}
				if (array.Length > MaxArrayPreviewSize) {
					details.Fields.Add(new ObjectField { Name = $"... ({array.Length - MaxArrayPreviewSize} more items)" });
				}
				return details;
			}
			// Handle regular objects
			if (obj.Type != null) {
				foreach (var field in obj.Type.Fields) {
					string fieldName = field.Name ?? $"<field_{field.Offset:X}>";
					var fieldModel = new ObjectField {
						Name = fieldName,
						TypeName = field.Type?.Name ?? "Unknown",
						Offset = field.Offset,
						IsReference = field.IsObjectReference
					};
					try {
						if (field.IsObjectReference) {
							var refObj = obj.ReadObjectField(field);
							fieldModel.Address = refObj.Address;
							fieldModel.Value = GetObjectValue(refObj);
						} else {
							fieldModel.Value = ReadPrimitiveValue(obj, field)?.ToString() ?? "{error}";
						}
					} catch (Exception) {
						fieldModel.Value = "{error reading}";
					}
					details.Fields.Add(fieldModel);
				}
			}
			return details;
		}

		private string GetObjectValue(ClrObject obj) {
			if (obj.IsNull) return "null";

			// For strings, show truncated value
			if (obj.Type?.Name == "System.String") {
				var s = obj.AsString(MaxStringPreviewLength + 1);
				if (s?.Length > MaxStringPreviewLength) {
					return $"\"{s.Substring(0, MaxStringPreviewLength)}...\" (truncated)";
				}
				return $"\"{s}\"";
			}

			// For other objects, show type
			return $"<{obj.Type?.Name}>";
		}

		/// <summary>
		/// Reads a primitive field value. Uses the field-object overloads rather than the name-based
		/// ones: the name lookup costs a round-trip per field per object, and returns nothing at all
		/// for a field the metadata leaves unnamed.
		/// </summary>
		private object? ReadPrimitiveValue(ClrObject obj, ClrInstanceField field) {
			switch (field.ElementType) {
				case ClrElementType.Boolean: return obj.ReadField<bool>(field);
				case ClrElementType.UInt8: return obj.ReadField<byte>(field);
				case ClrElementType.Int8: return obj.ReadField<sbyte>(field);
				case ClrElementType.Char: return obj.ReadField<char>(field);
				case ClrElementType.Int16: return obj.ReadField<short>(field);
				case ClrElementType.UInt16: return obj.ReadField<ushort>(field);
				case ClrElementType.Int32: return obj.ReadField<int>(field);
				case ClrElementType.UInt32: return obj.ReadField<uint>(field);
				case ClrElementType.Int64: return obj.ReadField<long>(field);
				case ClrElementType.UInt64: return obj.ReadField<ulong>(field);
				case ClrElementType.Float: return obj.ReadField<float>(field);
				case ClrElementType.Double: return obj.ReadField<double>(field);
				case ClrElementType.Pointer:
				case ClrElementType.NativeInt: return obj.ReadField<IntPtr>(field);
				case ClrElementType.NativeUInt: return obj.ReadField<UIntPtr>(field);
				case ClrElementType.Struct: return $"<struct {field.Type?.Name}>";
				default: return null;
			}
		}

		public HeapSummaryInfo GetHeapSegments() {
			var heap = GetHeap();

			return new HeapSummaryInfo {
				IsServerGC = heap.IsServer,
				SubHeapCount = heap.SubHeaps.Length,
				CanWalkHeap = heap.CanWalkHeap,
				DynamicAdaptationMode = heap.DynamicAdaptationMode,
				Segments = heap.Segments.Select(s => new HeapSegmentInfo {
					Start = s.Start,
					End = s.End,
					Size = s.Length,
					Kind = SegmentClassifier.Label(s.Kind),
					Generation = SegmentClassifier.Generation(s.Kind),
					IsLargeObjectHeap = SegmentClassifier.IsLargeObjectHeap(s.Kind),
					IsPinnedObjectHeap = SegmentClassifier.IsPinnedObjectHeap(s.Kind),
					CommittedSize = s.CommittedMemory.Length,
					ReservedSize = s.ReservedMemory.Length,
					Gen0Size = s.Generation0.Length,
					Gen1Size = s.Generation1.Length,
					Gen2Size = s.Generation2.Length,
					SubHeapIndex = s.SubHeap.Index
				}).ToList()
			};
		}

		/// <summary>
		/// Lists monitors. An uncontended <c>lock</c> is stored as a thin lock in the object header and
		/// never allocates a sync block, so sync-block enumeration alone reports an empty table for a
		/// process that plainly holds a lock. <paramref name="includeThinLocks"/> finds those through the
		/// shared heap walk, which is only paid for once per dump.
		/// <para>
		/// Sync blocks are cheap to enumerate; thin locks are not, so <paramref name="includeThinLocks"/>
		/// changes what is computed and is part of the cache key.
		/// </para>
		/// </summary>
		private List<SyncBlockInfo> ComputeSyncBlocks(bool includeThinLocks) {
			var heap = GetHeap();
			var runtime = _context.Runtime;

			var threadMap = runtime?.Threads.ToDictionary(t => t.Address, t => t) ?? new Dictionary<ulong, ClrThread>();

			var blocks = heap.EnumerateSyncBlocks().Select(b => {
				threadMap.TryGetValue(b.HoldingThreadAddress, out var holder);
				return new SyncBlockInfo {
					ObjectAddress = b.Object,
					TypeName = heap.GetObject(b.Object).Type?.Name,
					IsMonitorHeld = b.IsMonitorHeld,
					HoldingThreadAddress = b.HoldingThreadAddress,
					RecursionCount = b.RecursionCount,
					WaitingThreadCount = b.WaitingThreadCount,
					ManagedThreadId = holder?.ManagedThreadId,
					OSThreadId = holder?.OSThreadId,
					IsThinLock = false
				};
			}).ToList();

			if (includeThinLocks) {
				foreach (ulong address in HeapWalkResults.GetSummary(_context, _cache).ThinLockAddresses) {
					var obj = heap.GetObject(address);
					var thinLock = obj.GetThinLock();
					if (thinLock == null)
						continue;

					blocks.Add(new SyncBlockInfo {
						ObjectAddress = obj.Address,
						TypeName = obj.Type?.Name,
						IsMonitorHeld = true,
						HoldingThreadAddress = thinLock.Thread?.Address ?? 0,
						RecursionCount = thinLock.Recursion,
						WaitingThreadCount = 0,
						ManagedThreadId = thinLock.Thread?.ManagedThreadId,
						OSThreadId = thinLock.Thread?.OSThreadId,
						IsThinLock = true
					});
				}
			}

			return blocks;
		}

		public PagedResult<SyncBlockInfo> GetSyncBlocks(QueryParameters parameters, bool includeThinLocks = true) {
			string argumentsHash = CacheKey.HashArguments(includeThinLocks);
			var key = new CacheKey(_context.Identity, "sync-blocks", argumentsHash, CacheSchemaVersion);
			List<SyncBlockInfo> blocks = _cache.GetOrCompute(key, () => ComputeSyncBlocks(includeThinLocks));

			IEnumerable<SyncBlockInfo> sorted = blocks;
			if (parameters.SortBy?.ToLower() == "recursion") {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(b => b.RecursionCount) : sorted.OrderByDescending(b => b.RecursionCount);
			} else if (parameters.SortBy?.ToLower() == "waiting") {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(b => b.WaitingThreadCount) : sorted.OrderByDescending(b => b.WaitingThreadCount);
			} else {
				sorted = parameters.SortDirection == SortDirection.Asc ? sorted.OrderBy(b => b.ObjectAddress) : sorted.OrderByDescending(b => b.ObjectAddress);
			}

			var page = sorted.Skip(parameters.Offset).Take(parameters.Limit).ToList();
			return new PagedResult<SyncBlockInfo>(page, blocks.Count, parameters.Offset, parameters.Limit);
		}

		public IEnumerable<GCHandleInfo> GetGCHandles(QueryParameters parameters) {
			var runtime = _context.Runtime;
			if (runtime == null) return Enumerable.Empty<GCHandleInfo>();

			var handles = runtime.EnumerateHandles().Select(h => new GCHandleInfo {
				Address = h.Address,
				Object = h.Object.Address,
				Kind = h.HandleKind.ToString(),
				TypeName = h.Object.Type?.Name ?? "<unknown>",
				IsStrong = h.IsStrong,
				ReferenceCount = h.ReferenceCount,
				DependentTarget = h.Dependent.Address,
				AppDomainName = h.AppDomain?.Name,
				Size = h.Object.IsNull ? 0 : h.Object.Size
			});

			if (parameters.SortBy?.ToLower() == "kind") {
				handles = parameters.SortDirection == SortDirection.Asc ? handles.OrderBy(h => h.Kind) : handles.OrderByDescending(h => h.Kind);
			} else if (parameters.SortBy?.ToLower() == "typename") {
				handles = parameters.SortDirection == SortDirection.Asc ? handles.OrderBy(h => h.TypeName) : handles.OrderByDescending(h => h.TypeName);
			} else {
				handles = parameters.SortDirection == SortDirection.Asc ? handles.OrderBy(h => h.Address) : handles.OrderByDescending(h => h.Address);
			}

			return handles.Skip(parameters.Offset).Take(parameters.Limit);
		}

		public IEnumerable<HeapCorruptionInfo> VerifyHeap() {
			var heap = GetHeap();
			var key = new CacheKey(_context.Identity, "heap-verification", "", CacheSchemaVersion);

			// Uses ClrMD's own enumeration rather than HeapWalker: this has to step over damage the
			// same way ClrHeap.VerifyHeap() does, and the checks dominate the cost anyway.
			return _cache.GetOrCompute(key, () => HeapWalker
				.ForEachSegment(_context.Runtime!, Math.Min(MaxVerifyParallelism, Environment.ProcessorCount), segment =>
					heap.VerifyHeap(segment.EnumerateObjects(carefully: true)).Select(MapCorruption).ToList())
				.SelectMany(found => found)
				.ToList());
		}

		private static HeapCorruptionInfo MapCorruption(ObjectCorruption corruption) => new() {
			Address = corruption.Object.Address + (ulong)(corruption.Offset > 0 ? corruption.Offset : 0),
			Object = corruption.Object.Address,
			Kind = corruption.Kind.ToString(),
			Message = corruption.ToString(),
			Offset = corruption.Offset,
			TypeName = corruption.Object.Type?.Name
		};

		/// <summary>Verifies a single object, for following up on a suspect address.</summary>
		public IEnumerable<HeapCorruptionInfo> VerifyObject(ulong address) {
			var heap = GetHeap();

			if (!heap.FullyVerifyObject(address, out var corruptions))
				return Enumerable.Empty<HeapCorruptionInfo>();

			return corruptions.Select(MapCorruption).ToList();
		}

		public PagedResult<ExceptionDetails> GetHeapExceptions(QueryParameters parameters) {
			RequireLoadedDump();
			List<ExceptionDetails> found = HeapWalkResults.GetExceptions(_context, _cache);

			var page = found.Skip(parameters.Offset).Take(parameters.Limit).ToList();
			return new PagedResult<ExceptionDetails>(page, found.Count, parameters.Offset, parameters.Limit);
		}
	}
}