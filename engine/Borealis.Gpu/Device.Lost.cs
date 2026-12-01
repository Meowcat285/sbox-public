using Borealis.Gpu.Vulkan;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Gpu;

public sealed partial class Device
{
	int lost;

	// Whether the driver lost the device: a call returned VK_ERROR_DEVICE_LOST, or it signalled everything pending
	volatile bool driverLost;

	// Whether a call returned VK_ERROR_DEVICE_LOST: the driver has said the device is lost, so its fault report may be read
	volatile bool lostReturned;

	// Whether a queue's timeline was read past everything submitted: the driver lost the device and signalled what was
	// pending, before any call said so. Its fault report is read then too
	volatile bool timelinePast;

	/// <summary>
	/// Whether the device is lost: a queue call returned <c>VK_ERROR_DEVICE_LOST</c>, or the GPU stopped reaching what was
	/// waited for (<see cref="HangSeconds"/>, which keeps what's in flight until the GPU is seen to finish it). Nothing submitted finishes after it; waits return at once and submissions
	/// throw a <see cref="GpuException"/> whose <see cref="GpuException.IsDeviceLost"/> is set.
	/// </summary>
	public bool IsLost => Volatile.Read( ref lost ) != 0;

	/// <summary>
	/// Whether the device was taken as lost on the host's word alone: a wait or an acquire ran past <see cref="HangSeconds"/>
	/// while the driver only said it timed out. Nothing more is submitted, as for any loss, but what was submitted may still be
	/// running: its command lists and destroyed resources are kept until the GPU reaches them or the device is disposed.
	/// </summary>
	internal bool IsHung => IsLost && !driverLost;

	/// <summary>
	/// After a timeline query failed with <paramref name="result"/> while the device is already lost: true when the driver
	/// says it's lost (everything submitted is done then), false for anything else.
	/// </summary>
	internal bool DriverSaysLost( VkResult result, string call )
	{
		if ( result != VkResult.ErrorDeviceLost ) return false;
		lostReturned = true;
		MarkLost( $"{call} returned VK_ERROR_DEVICE_LOST", byDriver: true, call: call );
		return true;
	}

	/// <summary>
	/// What the device said when it was lost, taken at that moment: the call that saw it, the driver's fault report and the
	/// last lists submitted (<see cref="DescribeRecentSubmissions"/>). Null while it isn't lost, and for a moment after
	/// <see cref="IsLost"/> turns true, while the thread that saw the loss writes it (<see cref="WaitForLostReport"/>).
	/// </summary>
	public string LostReport => Volatile.Read( ref lostReport );

	// Published last, after what the crash report reads of the loss (lostCall and the rest): seen, those are too
	string lostReport;
	long lostTicks;

	/// <summary>How long after the loss <see cref="WaitForLostReport"/> waits for its report at most.</summary>
	public const double LostReportWaitSeconds = 5;

	/// <summary>
	/// Once the device is lost, wait until the thread that saw it has written its report (<see cref="LostReport"/>), or
	/// until <see cref="LostReportWaitSeconds"/> after the loss: one deadline for every caller. Whether the report is there.
	/// </summary>
	public bool WaitForLostReport()
	{
		if ( !IsLost ) return false;
		while ( Volatile.Read( ref lostReport ) is null )
		{
			var ticks = Interlocked.Read( ref lostTicks );
			if ( ticks != 0 && System.Diagnostics.Stopwatch.GetElapsedTime( ticks ).TotalSeconds >= LostReportWaitSeconds ) return false;
			Thread.Sleep( 1 );
		}

		return true;
	}

	/// <summary>For the tests: run once the device is marked lost, before the report is written.</summary>
	internal Action LostMarkedForTests { get; set; }

	/// <summary>
	/// How long a wait for the GPU may go without it reaching the value before the device is taken as lost. A Windows GPU
	/// timeout resets the device after about 2 s and Linux's after about 10 s; a wait still going well after that is waiting
	/// for something that will never be signalled. A software rasteriser (Lavapipe) has no GPU timeout, and its queue compiles
	/// each shader variant the first time it draws with it, sharing the CPU with everything else (a test runner's other
	/// processes): one submission can take tens of seconds there, so it waits <see cref="SoftwareHangSeconds"/> by default.
	/// </summary>
	public double HangSeconds
	{
		get => hangSeconds ?? (Adapter?.Software == true ? SoftwareHangSeconds : 20);
		set => hangSeconds = value;
	}

	double? hangSeconds;

	/// <summary><see cref="HangSeconds"/> on a software rasteriser unless set.</summary>
	const double SoftwareHangSeconds = 120;

	/// <summary>How long a wait goes before it's said once in the device's messages, with what was in flight.</summary>
	const double SlowWaitSeconds = 5;

	/// <summary>
	/// Take the device as lost (once): note what it was doing, tell the message callback, and from now on stop waiting for
	/// the GPU. <paramref name="call"/> is the call that saw it (the report's failing call and <c>gpu_crash_call</c> tag),
	/// <paramref name="result"/> what it returned (VK_ERROR_DEVICE_LOST by default), and <paramref name="queue"/> the queue
	/// it was about.
	/// </summary>
	internal void MarkLost( string reason, bool byDriver = false, string call = null, string result = null, QueueType queue = QueueType.Graphics )
	{
		if ( byDriver ) driverLost = true;
		if ( Interlocked.Exchange( ref lost, 1 ) != 0 ) return;
		Interlocked.Exchange( ref lostTicks, System.Diagnostics.Stopwatch.GetTimestamp() );
		LostMarkedForTests?.Invoke();
		lostCall = call;
		lostResult = result ?? (byDriver ? "VK_ERROR_DEVICE_LOST" : null);
		lostQueue = queue;
		lostFrame = FrameNumber;

		string report;
		try { report = DescribeRecentSubmissions(); }
		catch ( Exception e ) { report = $"(couldn't describe the recent submissions: {e.Message})"; }

		Volatile.Write( ref lostReport, $"{reason}\n{report}" );
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.DeviceLost", $"Device lost: {reason}" ) );
	}

	/// <summary>
	/// A queue's timeline read <paramref name="value"/>, past the <paramref name="submitted"/> submitted to it: the driver
	/// lost the device and signalled everything pending before any call returned VK_ERROR_DEVICE_LOST (AMD's reads
	/// UINT64_MAX then, and a wait for the device still succeeds). It's the driver's loss: the device is taken as lost by the
	/// driver and its fault report read (<see cref="ReadFault"/>) as the loss's report is written.
	/// </summary>
	internal void TimelinePastSubmitted( QueueType queue, ulong value, ulong submitted )
	{
		timelinePast = true;
		var max = value == ulong.MaxValue ? " (UINT64_MAX)" : "";
		MarkLost( $"The {queue} timeline jumped to {value}{max} past the {submitted} submitted: the driver lost the device", byDriver: true, call: "vkGetSemaphoreCounterValue", result: $"the timeline signalled past what was submitted{max}", queue: queue );
	}

	/// <summary>A warning in the device's messages.</summary>
	internal void Warn( string id, string text ) => message?.Invoke( new DeviceMessage( MessageSeverity.Warning, id, text ) );

	/// <summary>Throw for a failed Vulkan call, taking the device as lost first when that's why it failed.</summary>
	internal void Check( VkResult result, string call )
	{
		if ( result == VkResult.ErrorDeviceLost )
		{
			lostReturned = true;
			MarkLost( $"{call} returned VK_ERROR_DEVICE_LOST", byDriver: true, call: call );
		}

		result.Check( call );
	}

	/// <summary>Throw if the device is lost, before work that would go to it.</summary>
	internal void ThrowIfLost( string call )
	{
		if ( IsLost ) throw new GpuException( call, VkResult.ErrorDeviceLost );
	}

	/// <summary>
	/// Wait on the CPU for a queue's timeline to reach <paramref name="value"/>, in slices: said once in the messages after
	/// <see cref="SlowWaitSeconds"/>, and the device taken as lost after <see cref="HangSeconds"/>. Returns at once when the
	/// device is lost. Once reached, the timeline is read (<see cref="DeviceQueue.Completed"/>).
	/// </summary>
	internal unsafe void WaitForTimeline( DeviceQueue queue, ulong value )
	{
		var semaphore = queue.Timeline;
		var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
		var start = Stopwatch.GetTimestamp();
		var said = false;
		using var _ = Enter( "vkWaitSemaphores" );

		while ( !IsLost )
		{
			var result = Vk.vkWaitSemaphores( Vk.Device, &info, 500_000_000 );
			if ( result == VkResult.Success )
			{
				// Read what it reached: a driver that lost the device signalled everything, which the read finds (past what was
				// submitted), and what's read before the loss is what a loss report takes as seen finished
				queue.HasReached( value );
				return;
			}
			if ( result != VkResult.Timeout )
			{
				Check( result, "vkWaitSemaphores" );
				return;
			}

			var waited = Stopwatch.GetElapsedTime( start ).TotalSeconds;
			if ( waited >= HangSeconds )
			{
				MarkLost( $"The GPU didn't reach {queue.Type} {value} in {waited:F0} s (completed {queue.CompletedSeen})", call: "host_timeout", result: $"no progress in {waited:F0} s (vkWaitSemaphores)", queue: queue.Type );
				return;
			}

			if ( !said && waited >= SlowWaitSeconds )
			{
				said = true;
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.SlowWait", $"Waited {waited:F0} s for {queue.Type} {value} (completed {queue.CompletedSeen}): {DescribeRecentSubmissions()}" ) );
			}
		}
	}

	/// <summary>
	/// Before teardown on a device taken as lost on a host timeout alone (<see cref="IsHung"/>), wait once more, up to
	/// <see cref="HangSeconds"/>, for each queue to finish what was flushed to it: the GPU may still be running it, and on a
	/// software rasteriser, whose queue is threads of this process, destroying what it runs ended the process. A GPU that still
	/// doesn't get there is left to its driver.
	/// </summary>
	unsafe void WaitHungQueues()
	{
		if ( !IsHung ) return;
		var deadline = Stopwatch.GetTimestamp() + (long)(HangSeconds * Stopwatch.Frequency);
		foreach ( var queue in computeQueue == graphicsQueue ? [graphicsQueue] : (ReadOnlySpan<DeviceQueue>)[graphicsQueue, computeQueue] )
		{
			var semaphore = queue.Timeline;
			var value = Volatile.Read( ref queue.Flushed );
			var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
			var left = Math.Max( 0, deadline - Stopwatch.GetTimestamp() ) * 1_000_000_000.0 / Stopwatch.Frequency;
			if ( Vk.vkWaitSemaphores( Vk.Device, &info, (ulong)left ) != VkResult.Success ) return;
		}
	}
}
