using System.Text.Json;

namespace Facepunch.Steps;

internal partial class Test
{
	/// <summary>Where Linux test hosts that crash write .NET's crash reports (<c>&lt;project&gt;.&lt;pid&gt;.crashreport.json</c>).</summary>
	private static string CrashFolder( string engineDir ) => Path.Combine( engineDir, "TestResults", "sboxbuild", "crashes" );

	/// <summary>
	/// .NET's crash report (<c>DOTNET_EnableCrashReportOnly</c>), read back for the log: the crashed thread's frames, innermost
	/// first, native ones as <c>module!export+offset</c> and managed ones by method.
	/// </summary>
	private static class CrashReport
	{
		const int Frames = 40;

		public static List<string> Describe( string path )
		{
			var lines = new List<string>();
			try
			{
				using var json = JsonDocument.Parse( File.ReadAllText( path ) );
				var root = json.RootElement;
				if ( root.TryGetProperty( "parameters", out var parameters ) && parameters.TryGetProperty( "ExceptionType", out var type ) )
					lines.Add( $"Exception type {type.GetString()}" );

				var threads = root.GetProperty( "payload" ).GetProperty( "threads" ).EnumerateArray().ToList();
				var crashed = threads.FirstOrDefault( t => Text( t, "crashed" ) == "true" );
				if ( crashed.ValueKind != JsonValueKind.Object )
				{
					lines.Add( $"{threads.Count} threads, none marked as the one that crashed" );
					return lines;
				}

				// The handler's own frames come first (createdump's wait, the runtime's signal handler); the crash is below them
				var frames = crashed.GetProperty( "stack_frames" ).EnumerateArray().ToList();
				lines.Add( $"Crashed thread {Text( crashed, "native_thread_id" )} of {threads.Count}, {frames.Count} frames:" );
				foreach ( var frame in frames.Take( Frames ) ) lines.Add( $"  {Frame( frame )}" );
				if ( frames.Count > Frames ) lines.Add( $"  ... {frames.Count - Frames} more" );
			}
			catch ( Exception e ) when ( e is IOException or JsonException or KeyNotFoundException or InvalidOperationException )
			{
				lines.Add( $"Unreadable: {e.Message}" );
			}

			return lines;
		}

		static string Frame( JsonElement frame )
		{
			if ( Text( frame, "method_name" ) is { } method ) return $"{method} ({Text( frame, "filename" )} +{Text( frame, "il_offset" )})";
			var module = Text( frame, "native_module" ) ?? "?";
			var name = Text( frame, "unmanaged_name" );
			return $"{module}!{name}+{Text( frame, "native_image_offset" )}";
		}

		static string Text( JsonElement element, string name ) => element.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	/// <summary>
	/// This process's memory cgroup while the tests run (Linux, cgroup v2: a CI job's container): the most it held, its limit, and
	/// how many processes the kernel's OOM killer ended meanwhile. A test host the OOM killer ends leaves no crash report, and the
	/// test run only says the host crashed.
	/// </summary>
	private sealed class TestMemory : IDisposable
	{
		const string Group = "/sys/fs/cgroup";
		readonly Timer timer;
		readonly long? killsBefore;
		long peak;

		TestMemory()
		{
			killsBefore = OomKills();
			timer = new Timer( _ => Sample(), null, TimeSpan.Zero, TimeSpan.FromSeconds( 1 ) );
		}

		public static TestMemory Start() => new();

		void Sample()
		{
			if ( Read( "memory.current" ) is long current )
			{
				lock ( timer ) peak = Math.Max( peak, current );
			}
		}

		/// <summary>One line for the summary; null where there's no memory cgroup to read.</summary>
		public string Describe()
		{
			var kills = OomKills();
			if ( kills is null || killsBefore is null ) return null;
			Sample();
			long most;
			lock ( timer ) most = peak;
			var limit = Read( "memory.max" ) is long max ? $"{max / (double)(1L << 30):F1} GiB" : "none";
			return $"Memory (this cgroup): at most {most / (double)(1L << 30):F1} GiB while the tests ran, limit {limit}; the OOM killer ended {kills - killsBefore} processes meanwhile";
		}

		static long? OomKills()
		{
			try
			{
				foreach ( var line in File.ReadLines( Path.Combine( Group, "memory.events" ) ) )
				{
					if ( line.StartsWith( "oom_kill ", StringComparison.Ordinal ) && long.TryParse( line.AsSpan( "oom_kill ".Length ), out var kills ) ) return kills;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			return null;
		}

		/// <summary>A cgroup file holding one number; null when it's missing or "max".</summary>
		static long? Read( string file )
		{
			try
			{
				return long.TryParse( File.ReadAllText( Path.Combine( Group, file ) ).Trim(), out var value ) ? value : null;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				return null;
			}
		}

		public void Dispose() => timer.Dispose();
	}
}
