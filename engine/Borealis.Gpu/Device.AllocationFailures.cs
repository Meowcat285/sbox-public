using Borealis.Gpu.Memory;
using Borealis.Gpu.Vulkan;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// A resource's memory that couldn't be had, in the crash reports as native's renderer put it (ReportAllocationFailure): the
/// tags <c>vk_alloc_call</c>, <c>_result</c>, <c>_size</c>, <c>_pool</c>, <c>_vram</c>, <c>_commit</c>, <c>_dedicated</c>,
/// <c>_fallback</c>, <c>_frame_age</c>, <c>_frames_behind</c> and <c>_staging</c>, which tell a leak or streaming over
/// its budget from a system memory retry that can't work, and a <c>gpu_alloc</c> breadcrumb with each heap's driver and
/// allocator numbers (zero driver budgets as such) and, on Windows, the process's commit. Native's failure ended the
/// process; Borealis.Gpu's throws to its caller, which may go on with less, so the tags stay for whatever comes next and
/// the first is sent as a report of its own.
/// </summary>
public sealed unsafe partial class Device
{
	int allocationFailures;

	/// <summary>Out-of-memory allocation failures reported so far.</summary>
	public int AllocationFailures => Volatile.Read( ref allocationFailures );

	/// <summary>
	/// Report an allocation for <paramref name="name"/> that ran out of memory (<see cref="MemoryAllocator.LastFailure"/>):
	/// a buffer of <paramref name="usage"/> in <paramref name="location"/>, or an image (a target when
	/// <paramref name="target"/>). Returns the report's text.
	/// </summary>
	internal string ReportAllocationFailure( string name, in VkMemoryRequirements requirements, bool image, bool target, BufferUsage usage, MemoryLocation location )
	{
		if ( MemoryAllocator.LastFailure is not { } failure ) return null;
		MemoryAllocator.LastFailure = null;
		var count = Interlocked.Increment( ref allocationFailures );

		var pool = image ? (target ? "render_target" : "texture")
			: location != MemoryLocation.Device ? "staging"
			: (usage & BufferUsage.Vertex) != 0 ? "vb"
			: (usage & BufferUsage.Index) != 0 ? "ib"
			: (usage & BufferUsage.Uniform) != 0 ? "cb"
			: (usage & BufferUsage.Storage) != 0 ? "storage"
			: "none";
		var deviceResult = VkName( failure.DeviceResult.ToString() );
		var fallbackResult = failure.FallbackResult is { } retried ? VkName( retried.ToString() ) : "not_tried";

		// The driver's numbers (which count other processes and the swap chains) beside the allocator's own
		RefreshMemoryBudget();
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var heapCount = Allocator.GetHeaps( heaps );
		var vram = memoryBudget ? "ok" : "unknown";
		var text = new StringBuilder();
		foreach ( var heap in heaps[..heapCount] )
		{
			// Zero driver budgets are classified apart; a heap really over its budget still wins
			if ( memoryBudget && heap.DeviceLocal && heap.Budget > 0 && heap.Usage > heap.Budget ) vram = "over";
			else if ( memoryBudget && heap.DeviceLocal && heap.Budget == 0 ) { if ( vram != "over" ) vram = "no_budget"; }
			else if ( memoryBudget && heap.DeviceLocal && heap.Usage * 20 >= heap.Budget * 19 && vram == "ok" ) vram = "near";

			text.Append( $"  heap {heap.Index} ({(heap.DeviceLocal ? "device local" : "host")}): driver {heap.Usage / 1048576.0:F0} MiB used of {heap.Budget / 1048576.0:F0} MiB budget, {heap.Size / 1048576.0:F0} MiB heap; Borealis.Gpu {heap.Reserved / 1048576.0:F0} MiB reserved holding {heap.Used / 1048576.0:F0} MiB\n" );
		}

		text.Append( $"  allocator: {Allocator.DriverAllocations} driver allocations, {Allocator.DriverFrees} frees, {Allocator.SystemFallbackBytes >> 20} MiB in system memory after video memory ran out, upload pages {Interlocked.Read( ref UploadPageBytes ) >> 20} MiB\n" );

		// Frames' memory is recycled only once the GPU has finished them
		var behind = 0;
		for ( var frame = FrameNumber; frame > 0 && behind < 64 && !IsFrameComplete( frame - 1 ); frame-- ) behind++;
		var began = FrameStarts[(int)(FrameNumber & (FrameHistory - 1))];
		var age = began == 0 ? -1 : Stopwatch.GetElapsedTime( began ).TotalSeconds;
		text.Append( $"  frames: {behind} submitted but not completed, last frame began {age:F1}s ago\n" );

		var commit = "unknown";
		if ( OperatingSystem.IsWindows() && SystemCommit( out var available, out var limit, out var physicalAvailable, out var physical ) )
		{
			text.Append( $"  system: commit available to process {available >> 20} MiB of {limit >> 20} MiB limit, physical available {physicalAvailable >> 20} MiB of {physical >> 20} MiB" );
			commit = (available >> 20) < 1024 ? "<1GB" : (available >> 20) < 4096 ? "1-4GB" : ">=4GB";
			using var process = Process.GetCurrentProcess();
			text.Append( $", process commit {process.PrivateMemorySize64 >> 20} MiB, working set {process.WorkingSet64 >> 20} MiB\n" );
		}

		var staging = Interlocked.Read( ref UploadPageBytes ) >> 20;
		var report = $"vkAllocateMemory failed for '{name ?? "unnamed"}' ({pool} pool): {requirements.size / 1048576.0:F2} MiB, alignment {requirements.alignment}, memoryTypeBits 0x{requirements.memoryTypeBits:x}, dedicated {YesNo( failure.Dedicated )}; video memory {deviceResult}, system memory retry {fallbackResult}\n{text}";

		// Every failure's tags, for whatever report follows; a breadcrumb for the first few, so a storm of them doesn't
		// push everything else out
		if ( crashReporter is { } reporter )
		{
			reporter.SetTag( "vk_alloc_commit", commit );
			reporter.SetTag( "vk_alloc_staging", staging < 256 ? "<256MB" : staging < 1024 ? "256MB-1GB" : ">=1GB" );
			reporter.SetTag( "vk_alloc_frame_age", age < 0 ? "never" : age < 1 ? "<1s" : age < 10 ? "1-10s" : ">=10s" );
			reporter.SetTag( "vk_alloc_frames_behind", behind < 8 ? "<8" : behind < 64 ? "8-64" : ">=64" );
			reporter.SetTag( "vk_alloc_call", "vkAllocateMemory" );
			reporter.SetTag( "vk_alloc_pool", pool );
			reporter.SetTag( "vk_alloc_result", deviceResult );
			reporter.SetTag( "vk_alloc_fallback", fallbackResult );
			reporter.SetTag( "vk_alloc_size", SizeBucket( requirements.size ) );
			reporter.SetTag( "vk_alloc_vram", vram );
			reporter.SetTag( "vk_alloc_dedicated", YesNo( failure.Dedicated ) );
			if ( count <= 8 ) reporter.Breadcrumb( "gpu_alloc", report );

			// Native's ended the process here; the first is sent as its own report, grouped by native's fatal message
			if ( count == 1 ) reporter.Send( failure.FallbackResult is null && location == MemoryLocation.Device ? "vkAllocateMemory failed - out of video memory" : "vkAllocateMemory failed - out of video and system memory", exiting: false );
		}

		message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.AllocationFailed", report ) );
		return report;
	}

	static string SizeBucket( ulong size )
	{
		var mebibytes = size >> 20;
		return mebibytes < 1 ? "<1MB" : mebibytes < 16 ? "1-16MB" : mebibytes < 64 ? "16-64MB" : mebibytes < 256 ? "64-256MB" : ">=256MB";
	}

	[StructLayout( LayoutKind.Sequential )]
	struct MemoryStatusEx
	{
		public uint Length;
		public uint MemoryLoad;
		public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
	}

	[DllImport( "kernel32.dll", EntryPoint = "GlobalMemoryStatusEx" )]
	static extern int GlobalMemoryStatusEx( MemoryStatusEx* status );

	/// <summary>Windows' commit the process can still make and its limit, and physical memory available and in all.</summary>
	static bool SystemCommit( out ulong available, out ulong limit, out ulong physicalAvailable, out ulong physical )
	{
		var status = new MemoryStatusEx { Length = (uint)sizeof( MemoryStatusEx ) };
		var ok = GlobalMemoryStatusEx( &status ) != 0;
		(available, limit, physicalAvailable, physical) = (status.AvailPageFile, status.TotalPageFile, status.AvailPhys, status.TotalPhys);
		return ok;
	}
}
