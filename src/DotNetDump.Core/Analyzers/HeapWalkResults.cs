using System;
using System.Collections.Generic;

using DotNetDump.Core.Caching;
using DotNetDump.Core.Models;
using DotNetDump.Core.Utilities;
using DotNetDump.Core.Walking;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Core.Analyzers;

/// <summary>
/// Cached results derived from the shared heap walk that more than one analyzer needs. Going
/// through here is what makes <c>dumpheap</c>, <c>syncblk</c> and <c>printexception</c> share one
/// walk, across processes too.
/// </summary>
internal static class HeapWalkResults {
	/// <summary>Bumped whenever a model cached here changes shape (CLI_DESIGN.md &#0167;6.1).</summary>
	private const int CacheSchemaVersion = 1;

	public static HeapSummary GetSummary(IDumpContext context, IAnalysisCache cache) {
		var key = new CacheKey(context.Identity, "heap-summary", "", CacheSchemaVersion);
		return cache.GetOrCompute(key, () => context.GetHeapWalk().Summary);
	}

	/// <summary>
	/// Exception objects living on the heap. In a collected dump most exceptions have already been
	/// caught, so they are not in flight on any thread and are only findable this way.
	/// </summary>
	public static List<ExceptionDetails> GetExceptions(IDumpContext context, IAnalysisCache cache) {
		var key = new CacheKey(context.Identity, "heap-exceptions", "", CacheSchemaVersion);
		return cache.GetOrCompute(key, () => {
			var heap = context.Heap!;
			var found = new List<ExceptionDetails>();

			foreach (ulong address in GetSummary(context, cache).ExceptionAddresses) {
				ClrException? exception;
				try {
					exception = heap.GetObject(address).AsException();
				} catch (Exception) {
					continue;
				}

				if (exception != null)
					found.Add(ExceptionMapper.Map(exception));
			}

			return found;
		});
	}
}