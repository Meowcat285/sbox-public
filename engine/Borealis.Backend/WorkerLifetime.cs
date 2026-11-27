using Borealis.Gpu;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// The shutdown lifetime of workers that make resources on a device off the frame: the meshlet and LOD stores' builds and a
/// backend device's work items (views' visibility and ids targets, content reads, a map's lightmaps). <see cref="Close"/>
/// admits no more (<see cref="Cancellation"/> drops builds still queued; an item that starts after it does nothing), and
/// each admitted worker holds a lease on the device (<see cref="Device.TryLease"/>) until <see cref="End"/>, so the device
/// outlives it even when it outlasts Close's wait. Close reports such a worker; its owner then leaves what that worker may
/// use to the device's teardown rather than destroying it under it.
/// </summary>
internal sealed class WorkerLifetime( Device gpu, string what )
{
	readonly object gate = new();
	readonly CancellationTokenSource cancel = new();
	int queued, running;
	volatile bool closed;

	/// <summary>How long <see cref="Close"/> waits for workers still running (10 s); tests shorten it.</summary>
	public int WaitMilliseconds { get; set; } = 10_000;

	/// <summary>For tests: called on each worker once it's admitted, with its lease held, before it does anything.</summary>
	public Action Started { get; set; }

	/// <summary>Cancelled by <see cref="Close"/>: builds queued with it that haven't started never run.</summary>
	public CancellationToken Cancellation => cancel.Token;

	/// <summary>Whether <see cref="Close"/> has begun: nothing new is admitted.</summary>
	public bool IsClosed => closed;

	/// <summary>Workers admitted and not ended, for tests.</summary>
	public int Running
	{
		get
		{
			lock ( gate ) return running;
		}
	}

	/// <summary>
	/// An item queued where it will certainly run soon (the thread pool): <see cref="Close"/> waits for it too, and it calls
	/// <see cref="Start"/> with <c>queued</c>.
	/// </summary>
	public void Queue()
	{
		lock ( gate ) queued++;
	}

	/// <summary>
	/// At a worker's start: true, with a device lease held until <see cref="End"/>, when it may make resources; false once
	/// <see cref="Close"/> has begun or the device is going, and it must not call into the device. <paramref name="queued"/>
	/// for an item counted by <see cref="Queue"/>. Every call is matched by an <see cref="End"/> with what it returned.
	/// </summary>
	public bool Start( bool queued = false )
	{
		lock ( gate )
		{
			if ( queued ) this.queued--;
			var admitted = !closed && gpu.TryLease();
			if ( admitted ) running++;
			else if ( queued ) Monitor.PulseAll( gate );
			if ( !admitted ) return false;
		}

		Started?.Invoke();
		return true;
	}

	/// <summary>A worker is done: its lease goes when <paramref name="started"/> (what <see cref="Start"/> returned).</summary>
	public void End( bool started )
	{
		if ( !started ) return;
		lock ( gate )
		{
			if ( --running == 0 && queued == 0 ) Monitor.PulseAll( gate );
		}

		gpu.EndLease();
	}

	/// <summary>
	/// Admit no more workers and drop queued builds, then wait up to <see cref="WaitMilliseconds"/> for those running (and
	/// items queued with <see cref="Queue"/>): true when none is left; false, reported, when one still runs. That one keeps
	/// the device alive until it ends, but its owner must not destroy anything it may use.
	/// </summary>
	public bool Close()
	{
		int left;
		lock ( gate ) closed = true;
		cancel.Cancel();
		lock ( gate )
		{
			var until = Environment.TickCount64 + Math.Max( WaitMilliseconds, 0 );
			while ( running + queued > 0 && Environment.TickCount64 < until ) Monitor.Wait( gate, (int)Math.Clamp( until - Environment.TickCount64, 1, 100 ) );
			left = running + queued;
		}

		if ( left == 0 ) return true;
		Console.Error.WriteLine( $"Borealis: {left} {what} worker(s) still running {WaitMilliseconds} ms after shutdown began; the device stays alive until they finish" );
		return false;
	}
}
