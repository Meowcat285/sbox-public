using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using Sandbox.ShaderCompiler.Slang;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisGpuTests;

/// <summary>
/// The threads Slang compiles on (<see cref="SlangWorkers"/>): after a burst of work they end once they've waited
/// <see cref="SlangWorkers.IdleTimeout"/> for more, down to one, each destroying an idle session as it goes, so a game's
/// compiles don't keep a session's memory per thread for good. The next burst makes them again.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SlangWorkerTests
{
	[TestMethod]
	public void IdleCompileThreadsEndWithTheirSessions()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is null ) Missing.Content( "No game content" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangApi.MaxSessions;
		try
		{
			SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 300 );
			SlangApi.MaxSessions = Math.Max( max, 3 );

			// A burst: jobs that each hold a session at once, so three threads and three sessions are made
			int Burst()
			{
				using var together = new Barrier( 3 );
				var clock = System.Diagnostics.Stopwatch.StartNew();
				var jobs = Enumerable.Range( 0, 3 ).Select( _ => SlangWorkers.Run( () =>
				{
					var session = SlangApi.Rent( native );
					together.SignalAndWait( TimeSpan.FromSeconds( 30 ) );
					SlangApi.Return( session );
					return 0;
				}, null ) ).ToArray();
				Task.WaitAll( jobs, TimeSpan.FromSeconds( 60 ) );
				Console.WriteLine( $"burst with {SlangApi.Sessions} sessions took {clock.Elapsed.TotalMilliseconds:F0} ms" );
				return Math.Max( SlangWorkers.Threads, SlangApi.Sessions );
			}

			Assert.IsTrue( Burst() >= 3, "a thread and a session per job at once" );
			Assert.IsTrue( Wait( () => SlangWorkers.Threads == 1 && SlangApi.Sessions == 1 ), $"down to one thread and session once idle ({SlangWorkers.Threads} threads, {SlangApi.Sessions} sessions)" );

			// The next burst makes them again, and works
			Assert.IsTrue( Burst() >= 3, "made again for the next burst" );
			Assert.IsTrue( Wait( () => SlangWorkers.Threads == 1 && SlangApi.Sessions == 1 ), "and given back again" );
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangApi.MaxSessions = max;
		}
	}

	/// <summary>
	/// Compile bursts with the threads going idle between them, so threads end and destroy sessions while the one left keeps
	/// compiling. Slang keeps the session a thread made as that thread's current one (its thread-local AST builder, which
	/// reflection reads), so a session destroyed by any other thread left its maker reflecting through freed memory: the
	/// test host crashed in <c>spReflection_ToJson</c>. Each thread now makes, keeps and destroys a session of its own.
	/// </summary>
	[TestMethod]
	public void BurstsBetweenIdleThreadsReflectThroughLiveSessions()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "morph_composite.shader" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );

		var shaders = Path.Combine( core, "shaders" );
		var compiler = new SlangCompiler( native, [shaders] );
		var module = PassModule.Read( Path.Combine( shaders, "morph_composite.shader" ), [shaders] );
		var timeout = SlangWorkers.IdleTimeout;
		var max = SlangApi.MaxSessions;
		try
		{
			SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 50 );
			SlangApi.MaxSessions = Math.Max( max, 4 );
			for ( int burst = 0; burst < 20; burst++ )
			{
				// Values no other compile has, so each one compiles (and reflects) rather than coming from a cache
				var jobs = Enumerable.Range( 0, 8 ).Select( i => compiler.CompilePassAsync( module, i % 2 == 0 ? StageKind.Vertex : StageKind.Pixel,
					new Dictionary<string, int> { ["D_COMPOSITETYPE"] = i / 2 % 2, ["BOREALIS_TEST_BURST"] = burst * 8 + i } ) ).ToArray();
				Assert.IsTrue( Task.WaitAll( jobs, TimeSpan.FromSeconds( 120 ) ), $"burst {burst} compiled" );
				Assert.IsTrue( Wait( () => SlangWorkers.Threads == 1 && SlangApi.Sessions == 1 ), $"burst {burst}: down to one thread and session ({SlangWorkers.Threads} threads, {SlangApi.Sessions} sessions)" );
			}
		}
		finally
		{
			SlangWorkers.IdleTimeout = timeout;
			SlangApi.MaxSessions = max;
		}
	}

	static bool Wait( Func<bool> done )
	{
		var until = DateTime.UtcNow + TimeSpan.FromSeconds( 20 );
		while ( !done() )
		{
			if ( DateTime.UtcNow > until ) return false;
			Thread.Sleep( 50 );
		}

		return true;
	}
}
