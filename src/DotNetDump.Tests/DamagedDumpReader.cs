using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Microsoft.Diagnostics.Runtime;

namespace DotNetDump.Tests;

/// <summary>Presents a dump as if one pointer-sized value in it had been overwritten.</summary>
internal sealed class DamagedDumpReader(IDataReader inner, ulong address, ulong value) : IDataReader {
	private readonly byte[] _value = BitConverter.GetBytes(value);

	public string DisplayName => inner.DisplayName;
	public bool IsThreadSafe => inner.IsThreadSafe;
	public OSPlatform TargetPlatform => inner.TargetPlatform;
	public Architecture Architecture => inner.Architecture;
	public int ProcessId => inner.ProcessId;
	public int PointerSize => inner.PointerSize;

	public IEnumerable<ModuleInfo> EnumerateModules() => inner.EnumerateModules();
	public bool GetThreadContext(uint threadID, uint contextFlags, Span<byte> context) => inner.GetThreadContext(threadID, contextFlags, context);
	public void FlushCachedData() => inner.FlushCachedData();

	public int Read(ulong start, Span<byte> buffer) {
		int read = inner.Read(start, buffer);
		for (int i = 0; i < _value.Length; i++) {
			ulong target = address + (ulong)i;
			if (target >= start && target - start < (ulong)read)
				buffer[(int)(target - start)] = _value[i];
		}
		return read;
	}

	public bool Read<T>(ulong start, out T result) where T : unmanaged {
		Span<byte> buffer = stackalloc byte[Unsafe.SizeOf<T>()];
		bool complete = Read(start, buffer) == buffer.Length;
		result = complete ? MemoryMarshal.Read<T>(buffer) : default;
		return complete;
	}

	public T Read<T>(ulong start) where T : unmanaged => Read(start, out T result) ? result : default;

	public bool ReadPointer(ulong start, out ulong result) {
		if (PointerSize == 8)
			return Read(start, out result);

		bool complete = Read(start, out uint narrow);
		result = narrow;
		return complete;
	}

	public ulong ReadPointer(ulong start) => ReadPointer(start, out ulong result) ? result : 0;
}