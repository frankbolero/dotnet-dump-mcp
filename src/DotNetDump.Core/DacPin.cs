using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Core;

/// <summary>
/// Keeps the DAC's native library mapped for the life of the process, whatever ClrMD does with it.
/// </summary>
/// <remarks>
/// On Unix, every thread that calls into the DAC registers a cleanup function that lives inside
/// that library and runs when the thread exits. Disposing a <see cref="ClrRuntime"/> unloads the
/// library, so a thread that outlives the dump -- any thread-pool thread, which the pool retires
/// about 20 seconds after it goes idle -- then jumps into unmapped memory and takes the process
/// down with SIGSEGV. The cost of not unloading is a few megabytes per distinct runtime version.
/// </remarks>
internal static class DacPin {
	private static readonly ConcurrentDictionary<string, IntPtr> Pinned = new();

	/// <summary>Call once <paramref name="clrInfo"/>'s runtime exists, before other threads can use it.</summary>
	/// <param name="dacPath">The path given to ClrMD, or null if it located the DAC itself.</param>
	public static void Pin(ClrInfo clrInfo, string? dacPath) {
		foreach (string path in LoadedDacPaths(clrInfo, dacPath)) {
			// Takes a reference on the library that is already loaded; deliberately never released.
			Pinned.GetOrAdd(path, static p => NativeLibrary.TryLoad(p, out IntPtr handle) ? handle : IntPtr.Zero);
		}
	}

	private static IEnumerable<string> LoadedDacPaths(ClrInfo clrInfo, string? dacPath) {
		if (!string.IsNullOrEmpty(dacPath))
			return [Path.GetFullPath(dacPath)];

		using var process = Process.GetCurrentProcess();
		var loaded = process.Modules.Cast<ProcessModule>()
			.Select(m => m.FileName)
			.Where(name => name != null && Path.GetFileName(name).Contains("mscordaccore", StringComparison.OrdinalIgnoreCase))
			.Distinct()
			.ToList();

		// macOS does not list loaded libraries, so fall back to where ClrMD looks for them.
		return loaded.Count > 0 ? loaded : clrInfo.DebuggingLibraries
			.Where(library => library.Kind == DebugLibraryKind.Dac && File.Exists(library.FileName))
			.Select(library => library.FileName)
			.Take(1);
	}
}