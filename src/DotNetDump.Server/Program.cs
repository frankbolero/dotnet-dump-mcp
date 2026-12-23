using DotNetDump.Core;
using DotNetDump.Core.Analyzers;
using DotNetDump.Core.Caching;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNetDump.Server;

class Program {
	static async Task Main(string[] args) {
		var builder = Host.CreateApplicationBuilder(args);

		// Configure logging to stderr to avoid interfering with stdio transport
		builder.Logging.ClearProviders();
		builder.Logging.AddConsole(options => {
			options.LogToStandardErrorThreshold = LogLevel.Trace;
		});

		// Register Core Services
		builder.Services.AddSingleton<IDumpContext>(_ => new DumpContext { KeepObjectTable = true });
		builder.Services.AddSingleton<IAnalysisCache>(
			new TieredAnalysisCache(new MemoryAnalysisCache(), new FileSystemAnalysisCache()));
		builder.Services.AddTransient<HeapAnalyzer>();
		builder.Services.AddTransient<ThreadAnalyzer>();
		builder.Services.AddTransient<ModuleAnalyzer>();
		builder.Services.AddTransient<MetadataAnalyzer>();

		// Add MCP Server
		builder.Services
			.AddMcpServer(options => {
				options.ServerInfo =
					new ModelContextProtocol.Protocol.Implementation {
						Name = "dotnet-dump-mcp-server",
						Version = "1.0.0"
					};
			})
			.WithStdioServerTransport()
			.WithToolsFromAssembly();

		var app = builder.Build();

		// Optional: If DUMP_PATH is provided, try to load it immediately for convenience
		string? dumpPath = Environment.GetEnvironmentVariable("DUMP_PATH") ?? args.FirstOrDefault();
		if (!string.IsNullOrEmpty(dumpPath)) {
			try {
				var context = app.Services.GetRequiredService<IDumpContext>();
				context.Load(dumpPath, Environment.GetEnvironmentVariable("DAC_PATH"));
				// Log to stderr so it doesn't break JSON-RPC
				Console.Error.WriteLine($"[Info] Auto-loaded dump: {dumpPath}");
			} catch (Exception ex) {
				Console.Error.WriteLine($"[Warning] Failed to auto-load dump '{dumpPath}': {ex.Message}");
			}
		}

		await app.RunAsync();
	}
}