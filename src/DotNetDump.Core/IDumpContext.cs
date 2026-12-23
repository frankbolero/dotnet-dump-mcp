using System;

using DotNetDump.Core.Caching;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Core;

public interface IDumpContext : IDisposable {
	DataTarget? DataTarget { get; }
	ClrRuntime? Runtime { get; }
	ClrHeap? Heap { get; }
	bool IsLoaded { get; }

	/// <summary>
	/// Identity of the currently loaded dump and its resolved DAC, for use as an
	/// <see cref="IAnalysisCache"/> key component. <see cref="DumpIdentity.None"/> when
	/// <see cref="IsLoaded"/> is <c>false</c>.
	/// </summary>
	DumpIdentity Identity { get; }

	/// <summary>
	/// Marks the start of work that reads the loaded dump; dispose the result, on the same thread,
	/// when done. Any number of queries may run at once, but <see cref="Load"/> and
	/// <see cref="Unload"/> wait for all of them, because freeing a dump that is still being read
	/// takes the whole process down. Lazily evaluated results must be fully consumed before
	/// disposing. Not reentrant, and a query must not call <see cref="Load"/>.
	/// <para>
	/// Required wherever another thread might load a dump -- i.e. the MCP server. The CLI runs one
	/// command against one context and does not need it.
	/// </para>
	/// </summary>
	IDisposable BeginQuery();

	/// <summary>
	/// Loads a memory dump. If a dump is already loaded, it will be unloaded first. Waits for
	/// running queries (see <see cref="BeginQuery"/>) to finish.
	/// </summary>
	void Load(string dumpPath, string? dacPath = null);

	/// <summary>
	/// Unloads the current dump and releases resources. Waits for running queries (see
	/// <see cref="BeginQuery"/>) to finish.
	/// </summary>
	void Unload();
}