using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Leases workers off the frame hold on the device (meshlet and LOD builds, a backend's reads and the views' resources it
/// makes ahead): <see cref="Dispose"/> takes no new ones, waits a while for those held, and when one is still held after
/// <see cref="WorkerWaitMilliseconds"/> leaves the device's teardown to the last <see cref="EndLease"/>, so a worker that
/// resumes late still calls into a live device rather than one that's gone.
/// </summary>
public sealed partial class Device
{
	// Guards the leases; pulsed as the last goes, for Dispose's wait
	readonly object leaseLock = new();
	int leases;
	bool leasesClosed, teardownDeferred;
	volatile bool tornDown;

	/// <summary>
	/// How long <see cref="Dispose"/> waits for leases still held (<see cref="TryLease"/>) before it leaves the teardown to the
	/// last one let go (10 s).
	/// </summary>
	public int WorkerWaitMilliseconds { get; set; } = 10_000;

	/// <summary>Leases held now (<see cref="TryLease"/>), for reports and tests.</summary>
	public int Leases
	{
		get
		{
			lock ( leaseLock ) return leases;
		}
	}

	/// <summary>Whether the device and its instance have been destroyed: by <see cref="Dispose"/>, or later by the last <see cref="EndLease"/>.</summary>
	public bool IsTornDown => tornDown;

	/// <summary>
	/// A lease on the device for a worker about to call into it: true, and the device stays alive until the matching
	/// <see cref="EndLease"/>; false once <see cref="Dispose"/> has begun, and the worker must not call into it.
	/// </summary>
	public bool TryLease()
	{
		lock ( leaseLock )
		{
			if ( leasesClosed ) return false;
			leases++;
			return true;
		}
	}

	/// <summary>
	/// Let a lease from <see cref="TryLease"/> go. The last one let go after <see cref="Dispose"/> gave up waiting tears the
	/// device down, on this thread.
	/// </summary>
	public void EndLease()
	{
		lock ( leaseLock )
		{
			if ( leases <= 0 ) throw new InvalidOperationException( "Device.EndLease without a lease" );
			if ( --leases > 0 ) return;
			Monitor.PulseAll( leaseLock );
			if ( !teardownDeferred ) return;
			teardownDeferred = false;
		}

		Teardown();
	}

	/// <summary>
	/// At the start of <see cref="Dispose"/>: no new leases, and the held ones waited for at most
	/// <see cref="WorkerWaitMilliseconds"/>; true to tear down now, false when the last one let go does it.
	/// </summary>
	bool CloseLeases()
	{
		lock ( leaseLock )
		{
			leasesClosed = true;
			var until = Environment.TickCount64 + Math.Max( WorkerWaitMilliseconds, 0 );
			while ( leases > 0 && Environment.TickCount64 < until ) Monitor.Wait( leaseLock, (int)Math.Clamp( until - Environment.TickCount64, 1, 100 ) );
			if ( leases == 0 ) return true;
			teardownDeferred = true;
		}

		Warn( "Borealis.Gpu.WorkersHeld", $"Workers still hold the device {WorkerWaitMilliseconds} ms after Dispose: it is torn down when the last lets go" );
		return false;
	}
}
