namespace Borealis.Gpu;

/// <summary>
/// Where a device's crash diagnostics go (<see cref="DeviceOptions.CrashReporter"/>): the process's crash reporter, which
/// keeps tags, breadcrumbs and a fingerprint in its scope for the next report and sends one when asked. The device sets
/// them under the names native's Vulkan renderer used (<c>gpu_crash_*</c>, <c>vk_alloc_*</c>, <c>gpu_vendor</c>), so its
/// reports group with and are found by the same fingerprints and queries.
/// </summary>
public interface ICrashReporter
{
	/// <summary>Set a tag on every report from now on; null removes it.</summary>
	void SetTag( string key, string value );

	/// <summary>Add a breadcrumb: <paramref name="text"/> under <paramref name="category"/>.</summary>
	void Breadcrumb( string category, string text );

	/// <summary>Group the next report by these parts rather than its stack; null parts are left out.</summary>
	void SetFingerprint( string part1, string part2 = null, string part3 = null );

	/// <summary>
	/// Send a report now with everything set so far; with <paramref name="exiting"/> (the process is about to exit), wait for
	/// it to go.
	/// </summary>
	void Send( string message, bool exiting = true );

	/// <summary>
	/// The native crash context of the calling thread (a <c>GraphicsCrashContext_t</c>: the driver call it's in and the
	/// shader that call makes), which a native crash on this thread is tagged with; 0 for none. Asked once per thread.
	/// </summary>
	nint ThreadCrashContext();

	/// <summary>The native count of pipeline layouts being made (an int), for the crash tag; 0 for none.</summary>
	nint PipelineLayoutCreates();
}
