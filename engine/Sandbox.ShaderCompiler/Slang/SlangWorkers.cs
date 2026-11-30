using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.ShaderCompiler.Slang;

/// <summary>
/// The threads Slang compiles on: one per session (<see cref="SlangApi.MaxSessions"/>), below normal priority so a game's
/// own threads come first, made on first use. Each job is one Slang request; a job never waits for another, so callers
/// can wait for their jobs from any thread. Urgent jobs (a compile something waits for, <see cref="CompilePriority"/>)
/// run before background ones (warming), oldest first. Each thread makes the session it compiles with and keeps it
/// (<see cref="SlangApi.Rent"/>); one with nothing to do for <see cref="IdleTimeout"/> destroys its session and ends, down to
/// one thread and session, so a game's compiles don't keep every session's memory for good; the next burst makes them again.
/// </summary>
internal static class SlangWorkers
{
	static readonly List<(Action Job, CompilePriority Priority)> queue = new();
	static int threads, waiting;

	/// <summary>Whether this is a compile thread: only these make, use and destroy Slang sessions (<see cref="SlangApi.Rent"/>).</summary>
	[ThreadStatic] static bool compileThread;

	/// <summary>Whether the calling thread is a compile thread.</summary>
	internal static bool OnCompileThread => compileThread;

	/// <summary>How long a compile thread waits for a job before it ends (all but the last).</summary>
	internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds( 30 );

	/// <summary>Compile threads alive now, for tests.</summary>
	internal static int Threads
	{
		get
		{
			lock ( queue ) return threads;
		}
	}

	/// <summary>Run <paramref name="job"/> on a compile thread, in the order <paramref name="priority"/> (null: urgent) puts it.</summary>
	public static Task<T> Run<T>( Func<T> job, CompilePriority priority )
	{
		var done = new TaskCompletionSource<T>( TaskCreationOptions.RunContinuationsAsynchronously );
		Enqueue( () =>
		{
			try
			{
				done.SetResult( job() );
			}
			catch ( Exception e )
			{
				done.SetException( e );
			}
		}, priority );
		return done.Task;
	}

	static void Enqueue( Action job, CompilePriority priority )
	{
		var start = false;
		lock ( queue )
		{
			queue.Add( (job, priority) );
			if ( waiting > 0 ) Monitor.Pulse( queue );

			// More jobs queued than threads waiting for them (a burst after the threads went down to one): another thread
			if ( queue.Count > waiting && threads < SlangApi.MaxSessions )
			{
				threads++;
				start = true;
			}
		}

		if ( start ) new Thread( Work ) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Slang compile" }.Start();
	}

	static void Work()
	{
		compileThread = true;
		LowerPriorityOnLinux();

		while ( true )
		{
			Action job;
			lock ( queue )
			{
				while ( queue.Count == 0 )
				{
					waiting++;
					var woken = Monitor.Wait( queue, IdleTimeout );
					waiting--;
					if ( woken || queue.Count > 0 ) continue;

					// Nothing to do for a while: this thread's session goes, destroyed on this thread (the one that made it) so
					// its memory is this thread's to give back as it ends. Not while anything compiles; the last session stays
					if ( threads > 1 && SlangApi.DestroyOwn( keep: 1 ) )
					{
						threads--;
						return;
					}
				}

				var next = queue.FindIndex( q => q.Priority is null || q.Priority.Urgent );
				if ( next < 0 ) next = 0;
				job = queue[next].Job;
				queue.RemoveAt( next );
			}

			job();
		}
	}

	/// <summary>
	/// BelowNormal does nothing on Linux, where .NET leaves every thread at the process's nice value: raise this thread's
	/// own instead (no privilege needed; it never has to go back). 10 gives about a tenth of a normal thread's share of a busy
	/// processor.
	/// </summary>
	static void LowerPriorityOnLinux()
	{
		if ( !OperatingSystem.IsLinux() ) return;

		try
		{
			// PRIO_PROCESS with who = 0: the calling thread
			setpriority( 0, 0, 10 );
		}
		catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException )
		{
		}
	}

	[System.Runtime.InteropServices.DllImport( "libc", EntryPoint = "setpriority" )]
	static extern int setpriority( int which, int who, int prio );
}
