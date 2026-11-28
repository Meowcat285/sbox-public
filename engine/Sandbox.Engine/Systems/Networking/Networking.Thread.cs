using System.Threading;

namespace Sandbox;

public static partial class Networking
{
	private static bool _isClosing;

	internal static void StartThread()
	{
		_isClosing = false;

		var thread = new Thread( RunThread )
		{
			Name = "Networking (managed)",
			Priority = ThreadPriority.AboveNormal
		};

		thread.Start();
	}

	internal static void StopThread()
	{
		_isClosing = true;
		_systemSet.Set();
	}

	// Set when a session starts (or the thread is told to stop): with none there's nothing to pump, so the thread sleeps on
	// this rather than waking every millisecond. No spinning before it sleeps: it waits for a session, not for the next step.
	static readonly ManualResetEventSlim _systemSet = new( false, 0 );

	internal static Lock NetworkThreadLock = new Lock();

	private static void RunThread()
	{
		try
		{
			while ( !_isClosing )
			{
				var system = System;

				if ( system is null )
				{
					// Reset first, then look again: a session set in between has set it since, so the wait returns at once
					_systemSet.Reset();
					if ( System is null && !_isClosing ) _systemSet.Wait( 1000 );
					continue;
				}

				lock ( NetworkThreadLock )
				{
					system.ProcessMessagesInThread();
				}

				Thread.Sleep( 1 );
			}
		}
		catch ( System.Exception e )
		{
			Log.Error( e, "Network Thread Error" );
		}
	}
}
