using System.Collections.Generic;

using DotNetDump.Core.Models;

namespace DotNetDump.Core.Walking;

/// <summary>
/// What one pass over the heap yields for every command that needs one, so a session pays for a
/// single walk instead of one per command.
/// </summary>
/// <param name="Summary">The part that stays small on any heap, and is persisted by the analysis cache.</param>
/// <param name="Objects">Every object on the heap, if the walk was asked to keep them. In-memory only.</param>
/// <param name="FallbackSegmentCount">Segments that ClrMD's own enumeration had to handle; see <see cref="HeapWalker"/>.</param>
public sealed record HeapWalk(HeapSummary Summary, HeapObjectTable? Objects, int FallbackSegmentCount);

/// <summary>
/// Walk results that do not grow with the number of ordinary objects. Lists are in heap order.
/// Exceptions and thin locks are kept as addresses because reading their details costs far more
/// than finding them, and most sessions never ask.
/// </summary>
public sealed class HeapSummary {
	public List<HeapStatItem> Statistics { get; set; } = new();
	public List<ulong> ExceptionAddresses { get; set; } = new();
	public List<ulong> ThinLockAddresses { get; set; } = new();
}