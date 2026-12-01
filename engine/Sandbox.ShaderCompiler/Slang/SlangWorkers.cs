using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.ShaderCompiler.Slang;

/// <summary>
/// The threads Slang compiles on: one per session (<see cref="SlangApi.MaxSessions"/>), below normal priority so a game's
/// own threads come first (not behind a loading screen: <see cref="Yield"/>), made on first use. Each job is one Slang
/// request; a job never waits for another, so callers can wait for their jobs from any thread. Urgent jobs (a compile
/// something waits for, <see cref="CompilePriority"/>) run before background ones (warming), oldest first. Each thread makes
/// the session it compiles with and keeps it (<see cref="SlangApi.Rent"/>); one with nothing to do for <see cref="IdleTimeout"/>
/// destroys its session and ends, down to one thread and session, so a game's compiles don't keep every session's memory
/// for good; the next burst makes them again. As the process exits, no job starts and those running finish first
/// (<see cref="Close"/>).
/// </summary>
internal static class SlangWorkers
{
	static readonly List<(Action Job, Action Cancel, CompilePriority Priority)> queue = new();
	static readonly List<Thread> live = new();
	static int threads, waiting, running;
	static bool yields = true, closed;

	static SlangWorkers() => AppDomain.CurrentDomain.ProcessExit += ( _, _ ) => Close( ExitWait );

	/// <summary>How long an exiting process waits for the compiles still running (<see cref="Close"/>).</summary>
	static readonly TimeSpan ExitWait = TimeSpan.FromSeconds( 30 );

	/// <summary>
	/// Whether the compile threads run below normal priority (on, the default), so a game's frames take a processor from them
	/// first. A host turns it off while a loading screen hides the frames, as it does the pipeline builders'
	/// (<c>Device.BuildersYield</c>): a load waits for the compiles its draws asked for (a package's shaders made from their
	/// embedded source), and below normal they lost their processors to the load's own threads and the builders (Construct
	/// with no shader cache on 12 threads: its package's 8 stages took 34 s of the load, 3.6 s alone). Background jobs nothing
	/// waits for yet (<see cref="CompilePriority"/>: a package's stages compiled as it mounts, before any draw asks) stay below
	/// normal even then, so they take no processor from what the load waits for (cold Flatgrass on 12 threads: a mount's 34
	/// stages no draw had asked for took 84 s of the processors, at normal priority, while the load waited for its pipelines);
	/// one that something comes to wait for raises its thread (<see cref="Raised"/>). Outside Windows a thread's lowered
	/// priority can't be raised again, so it stays lowered.
	/// </summary>
	internal static bool Yield
	{
		get
		{
			lock ( queue ) return yields;
		}
		set
		{
			lock ( queue )
			{
				if ( yields == value ) return;
				yields = value;
				foreach ( var thread in live ) thread.Priority = runningJobs.TryGetValue( thread, out var job ) ? PriorityFor( job ) : Priority;
			}
		}
	}

	static ThreadPriority Priority => yields ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

	/// <summary>A thread's priority while it runs a job of <paramref name="job"/>'s: below normal for a background one, else <see cref="Priority"/>. Under the queue's lock.</summary>
	static ThreadPriority PriorityFor( CompilePriority job ) => job is { Urgent: false } ? ThreadPriority.BelowNormal : Priority;

	// The priority of the job each compile thread is running, by thread (null: urgent). Under the queue's lock
	static readonly Dictionary<Thread, CompilePriority> runningJobs = new();

	/// <summary>
	/// <paramref name="priority"/> became urgent (<see cref="CompilePriority.Urgent"/>): a thread running one of its jobs as a
	/// background one is raised to <see cref="Priority"/>. Its jobs still queued already go first.
	/// </summary>
	internal static void Raised( CompilePriority priority )
	{
		lock ( queue )
		{
			foreach ( var (thread, job) in runningJobs )
			{
				if ( ReferenceEquals( job, priority ) ) thread.Priority = Priority;
			}
		}
	}

	/// <summary>Whether this is a compile thread: only these make, use and destroy Slang sessions (<see cref="SlangApi.Rent"/>).</summary>
	[ThreadStatic] static bool compileThread;

	/// <summary>Whether the calling thread is a compile thread.</summary>
	internal static bool OnCompileThread => compileThread;

	/// <summary>
	/// How long a compile thread waits for a job before it ends (all but the last). Set, it applies to the threads already
	/// waiting too: they wait again from then for the new time.
	/// </summary>
	internal static TimeSpan IdleTimeout
	{
		get
		{
			lock ( queue ) return idleTimeout;
		}
		set
		{
			lock ( queue )
			{
				idleTimeout = value;
				Monitor.PulseAll( queue );
			}
		}
	}

	static TimeSpan idleTimeout = TimeSpan.FromSeconds( 30 );

	/// <summary>Compile threads alive now, for tests.</summary>
	internal static int Threads
	{
		get
		{
			lock ( queue ) return threads;
		}
	}

	/// <summary>Whether a compile is queued or running.</summary>
	internal static bool Busy
	{
		get
		{
			lock ( queue ) return queue.Count > 0 || running > 0;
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
		}, () => done.TrySetCanceled(), priority );
		return done.Task;
	}

	static void Enqueue( Action job, Action cancel, CompilePriority priority )
	{
		Thread start = null;
		lock ( queue )
		{
			if ( closed )
			{
				cancel();
				return;
			}

			queue.Add( (job, cancel, priority) );
			if ( waiting > 0 ) Monitor.Pulse( queue );

			// More jobs queued than threads waiting for them (a burst after the threads went down to one): another thread
			if ( queue.Count > waiting && threads < SlangApi.MaxSessions )
			{
				threads++;
				start = new Thread( Work ) { IsBackground = true, Priority = Priority, Name = "Slang compile" };
				live.Add( start );
			}
		}

		start?.Start();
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
				while ( queue.Count == 0 || closed )
				{
					// Closed: this thread starts nothing more, and stays (its session too) until the process ends
					if ( closed )
					{
						Monitor.Wait( queue );
						continue;
					}

					waiting++;
					var woken = Monitor.Wait( queue, idleTimeout );
					waiting--;
					if ( woken || queue.Count > 0 || closed ) continue;

					// Nothing to do for a while: this thread's session goes, destroyed on this thread (the one that made it) so
					// its memory is this thread's to give back as it ends. Not while anything compiles; the last session stays
					if ( threads > 1 && SlangApi.DestroyOwn( keep: 1 ) )
					{
						threads--;
						live.Remove( Thread.CurrentThread );
						return;
					}
				}

				var next = Next( queue );
				job = queue[next].Job;
				var priority = queue[next].Priority;
				queue.RemoveAt( next );
				running++;
				runningJobs[Thread.CurrentThread] = priority;
				var wanted = PriorityFor( priority );
				if ( Thread.CurrentThread.Priority != wanted ) Thread.CurrentThread.Priority = wanted;
			}

			try
			{
				job();
			}
			finally
			{
				lock ( queue )
				{
					running--;
					runningJobs.Remove( Thread.CurrentThread );
					if ( closed ) Monitor.PulseAll( queue );
				}
			}
		}
	}

	/// <summary>
	/// Which of the jobs queued (at least one) a thread takes next: the oldest urgent one, else the oldest background one that
	/// leads (<see cref="CompilePriority.Leads"/>), else the oldest.
	/// </summary>
	internal static int Next( IReadOnlyList<(Action Job, Action Cancel, CompilePriority Priority)> jobs )
	{
		var leading = -1;
		for ( int i = 0; i < jobs.Count; i++ )
		{
			if ( jobs[i].Priority is not { } priority || priority.Urgent ) return i;
			if ( leading < 0 && priority.Leads ) leading = i;
		}

		return Math.Max( leading, 0 );
	}

	/// <summary>
	/// Start no more jobs (those queued and any asked for later are cancelled) and wait up to <paramref name="wait"/> for the
	/// running ones to finish; whether they did. As the process exits: outside Windows, other threads keep running while
	/// <c>exit</c> destroys Slang's own globals (its capability tables), and a compile still running read them freed. Windows
	/// ends every other thread first.
	/// </summary>
	internal static bool Close( TimeSpan wait )
	{
		List<Action> cancelled;
		var finished = true;
		lock ( queue )
		{
			closed = true;
			cancelled = queue.Select( q => q.Cancel ).ToList();
			queue.Clear();
			Monitor.PulseAll( queue );

			var until = DateTime.UtcNow + wait;
			while ( running > 0 )
			{
				var left = until - DateTime.UtcNow;
				if ( left <= TimeSpan.Zero || !Monitor.Wait( queue, left ) && running > 0 )
				{
					finished = false;
					break;
				}
			}
		}

		foreach ( var cancel in cancelled ) cancel();
		return finished;
	}

	/// <summary>Jobs running now, for tests.</summary>
	internal static int Running
	{
		get
		{
			lock ( queue ) return running;
		}
	}

	/// <summary>Take jobs again after <see cref="Close"/>, for tests.</summary>
	internal static void Reopen()
	{
		lock ( queue )
		{
			closed = false;
			Monitor.PulseAll( queue );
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
