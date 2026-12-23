using DotNetDump.Core;

namespace DotNetDump.Tests;

/// <summary>The query gate, which needs no dump: a load blocks before it looks at the file.</summary>
public class DumpContextTests {
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
	private const string MissingDump = "/no/such/dump.core";

	[Fact]
	public async Task Load_WaitsForEveryRunningQuery() {
		using var context = new DumpContext();
		using var first = new HeldQuery(context);
		using var second = new HeldQuery(context);

		// Both running at once also proves that queries do not block each other.
		await first.Started.WaitAsync(Timeout);
		await second.Started.WaitAsync(Timeout);

		var load = Task.Run(() => Record.Exception(() => context.Load(MissingDump)));
		Assert.NotSame(load, await Task.WhenAny(load, Task.Delay(200)));

		await first.Finish();
		Assert.NotSame(load, await Task.WhenAny(load, Task.Delay(200)));

		await second.Finish();
		Assert.IsType<FileNotFoundException>(await load.WaitAsync(Timeout));
	}

	[Fact]
	public async Task BeginQuery_WorksAgainAfterAFailedLoad() {
		using var context = new DumpContext();

		Assert.Throws<FileNotFoundException>(() => context.Load(MissingDump));

		using var query = new HeldQuery(context);
		await query.Started.WaitAsync(Timeout);
		await query.Finish();
	}

	[Fact]
	public async Task Dispose_GivesUpOnAQueryThatOutlivesShutdown() {
		var context = new DumpContext();
		using var query = new HeldQuery(context);
		await query.Started.WaitAsync(Timeout);

		await Task.Run(context.Dispose).WaitAsync(Timeout);
		await query.Finish();
	}

	/// <summary>A query held open on its own thread, because the gate must be left on the thread that entered it.</summary>
	private sealed class HeldQuery : IDisposable {
		private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly ManualResetEventSlim _finish = new();
		private readonly Task _running;

		public HeldQuery(DumpContext context) {
			_running = Task.Run(() => {
				using (context.BeginQuery()) {
					_started.SetResult();
					_finish.Wait();
				}
			});
		}

		public Task Started => _started.Task;

		public Task Finish() {
			_finish.Set();
			return _running.WaitAsync(Timeout);
		}

		public void Dispose() => _finish.Set();
	}
}