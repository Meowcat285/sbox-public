using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// What a thread is doing in the driver, for a native crash on it: the crash reporter's per-thread context
/// (<see cref="ICrashReporter.ThreadCrashContext"/>) holds the driver call and the shader it makes, which the report is
/// tagged with (<c>vk_call</c>, <c>vk_shader</c>, <c>vk_layout_creating</c>) and, for a crash in the driver itself, grouped
/// by, as native's renderer did around the same calls. Setting it is a few writes to memory: nothing is called per call.
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>Native's <c>ErrorReports::GraphicsCrashContext_t</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct GraphicsCrashContext
	{
		public byte* Call;
		public fixed byte Shader[128];
	}

	[ThreadStatic] static GraphicsCrashContext* threadCrashContext;
	[ThreadStatic] static ICrashReporter threadCrashReporter;

	// The native count of pipeline layouts being made, or null
	int* layoutCreates;
	bool layoutCreatesAsked;

	/// <summary>The calling thread's crash context, asked of the crash reporter once per thread; null without one.</summary>
	GraphicsCrashContext* ThreadCrashContext()
	{
		if ( crashReporter is null ) return null;
		if ( !ReferenceEquals( threadCrashReporter, crashReporter ) )
		{
			threadCrashReporter = crashReporter;
			threadCrashContext = (GraphicsCrashContext*)crashReporter.ThreadCrashContext();
		}

		return threadCrashContext;
	}

	/// <summary>While a driver call runs: a native crash report on this thread names it and what it makes.</summary>
	internal readonly ref struct CrashScope( GraphicsCrashContext* context, byte* outer )
	{
		public void Dispose()
		{
			if ( context == null ) return;
			context->Call = outer;
			context->Shader[0] = 0;
		}
	}

	/// <summary>
	/// Note this thread is in driver call <paramref name="call"/> (a UTF-8 literal, which lives as long as the process),
	/// making <paramref name="shader"/>, until the scope ends.
	/// </summary>
	internal CrashScope InCall( ReadOnlySpan<byte> call, string shader = null )
	{
		var context = ThreadCrashContext();
		if ( context == null ) return default;
		var outer = context->Call;
		context->Call = (byte*)Unsafe.AsPointer( ref MemoryMarshal.GetReference( call ) );
		var written = 0;
		if ( shader is not null ) System.Text.Unicode.Utf8.FromUtf16( shader, new Span<byte>( context->Shader, 127 ), out _, out written );
		context->Shader[written] = 0;
		return new CrashScope( context, outer );
	}

	/// <summary>While a pipeline layout is made, on any thread: counted for <c>vk_layout_creating</c> (some drivers crash making pipelines alongside one).</summary>
	internal readonly ref struct LayoutScope( int* count )
	{
		public void Dispose()
		{
			if ( count != null ) Interlocked.Decrement( ref *count );
		}
	}

	internal LayoutScope MakingLayout()
	{
		if ( crashReporter is null ) return default;
		if ( !layoutCreatesAsked )
		{
			layoutCreates = (int*)crashReporter.PipelineLayoutCreates();
			layoutCreatesAsked = true;
		}

		if ( layoutCreates == null ) return default;
		Interlocked.Increment( ref *layoutCreates );
		return new LayoutScope( layoutCreates );
	}

	/// <summary>The adapter in the crash reports: <c>gpu_vendor</c> as native named vendors.</summary>
	void ReportAdapter()
	{
		crashReporter?.SetTag( "gpu_vendor", VendorTag( Adapter.VendorId ) );
	}

	/// <summary>Native's <c>gpu_vendor</c> tag for a PCI vendor ID.</summary>
	public static string VendorTag( uint vendorId ) => vendorId switch
	{
		0x10DE => "nvidia",
		0x1002 or 0x1022 => "amd",
		0x8086 => "intel",
		0x5143 => "qualcomm",
		0x106B => "apple",
		_ => "other",
	};

	/// <summary>
	/// Send a startup failure's report: the tags <c>gpu_startup_failure</c> (the stage), <c>gpu_vendor</c>,
	/// <c>gpu_device_id</c> and <c>gpu_driver</c> of the first GPU looked at, every GPU and what it lacked as a
	/// <c>gpu_startup</c> breadcrumb, and, unless <paramref name="send"/> is off, the fingerprint <c>gpu_startup</c>, stage,
	/// what the first lacked, and the report itself.
	/// </summary>
	public static void ReportStartupFailure( string stage, string message, IReadOnlyList<GpuAdapterProblem> adapters, ICrashReporter reporter, bool send = true )
	{
		var first = adapters.Count > 0 ? adapters[0] : null;
		var text = new System.Text.StringBuilder( $"Borealis.Gpu couldn't start ({stage}): {message}\n" );
		foreach ( var a in adapters ) text.Append( $"Adapter: {a.Name} (vendor 0x{a.VendorId:X4} device 0x{a.DeviceId:X4}), driver {a.DriverVersion}, Vulkan {a.ApiVersion}: {a.Missing}\n" );

		reporter.Breadcrumb( "gpu_startup", text.ToString() );
		reporter.SetTag( "gpu_startup_failure", stage );
		reporter.SetTag( "gpu_vendor", first is null ? null : VendorTag( first.VendorId ) );
		reporter.SetTag( "gpu_device_id", first is null ? null : $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}" );
		reporter.SetTag( "gpu_driver", first?.DriverVersion );

		// Grouped by what was missing, not by each GPU's name and driver
		if ( !send ) return;
		reporter.SetFingerprint( "gpu_startup", stage, MissingKey( first?.Missing ?? message ) );
		reporter.Send( $"Borealis.Gpu couldn't start ({stage}): {(first is null ? message : $"{first.Name}: {first.Missing}")}" );
	}

	/// <summary>What was missing without the numbers that vary between GPUs and drivers: "binds 16 storage buffers" as "binds N storage buffers".</summary>
	static string MissingKey( string missing ) => System.Text.RegularExpressions.Regex.Replace( missing ?? "", @"\b\d+\b", "N" );

	/// <summary>
	/// Every handle pool tells the crash reports of a destroyed resource used, as native's fatal for a stale render
	/// resource did: the tag <c>render_resource_stale</c> (the resource's kind) and a <c>render_resource</c> breadcrumb. The
	/// call still throws, as before.
	/// </summary>
	void WatchStaleHandles()
	{
		if ( crashReporter is null ) return;
		Buffers.Stale = Textures.Stale = Views.Stale = Samplers.Stale = Shaders.Stale = Layouts.Stale = Pipelines.Stale = BindingSets.Stale = StaleHandle;
	}

	void StaleHandle( string kind, string text )
	{
		crashReporter.SetTag( "render_resource_stale", kind );
		crashReporter.Breadcrumb( "render_resource", text );
	}

	/// <summary>
	/// A command list used when it isn't recording (<paramref name="state"/>: submitted, or freed when it was discarded): the
	/// tag <c>vk_cmdbuf_corrupt</c> and a <c>vk_cmdbuf</c> breadcrumb, as native's command buffer canary set them.
	/// </summary>
	internal void CommandListMisused( string name, string state )
	{
		if ( crashReporter is null ) return;
		crashReporter.SetTag( "vk_cmdbuf_corrupt", state );
		crashReporter.Breadcrumb( "vk_cmdbuf", $"{state} command list '{name ?? "unnamed"}' used: it isn't recording" );
	}

	int texturesOutOfSpace;

	/// <summary>
	/// The bindless table has no texture slot left, which native met as its texture manager out of texture IDs: once, a
	/// report grouped as native's (<c>texture_manager_out_of_space</c>) naming the largest groups of textures alive by the
	/// folder of their names, so what filled it shows. The texture still fails to be made, as before.
	/// </summary>
	internal string TexturesOutOfSpace( string problem )
	{
		var groups = new Dictionary<string, int>();
		foreach ( var (_, _, record) in Textures.AllWithHandles() )
		{
			var name = record.Info.Name;
			var group = string.IsNullOrEmpty( name ) ? "<no name>"
				: name.LastIndexOf( '/' ) is > 0 and var slash ? name[..slash]
				: System.Text.RegularExpressions.Regex.Replace( name, @"\d+", "N" );
			groups[group] = groups.GetValueOrDefault( group ) + 1;
		}

		var largest = string.Concat( groups.OrderByDescending( g => g.Value ).Take( 6 ).Select( g => $" '{(g.Key.Length > 160 ? g.Key[..160] : g.Key)}' {g.Value};" ) );
		var text = $"Texture manager out of space! Can't allocate new texture! {Textures.Count} live, {groups.Count} groups, largest:{largest} ({problem})";
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.TexturesOutOfSpace", text ) );
		if ( crashReporter is { } reporter && Interlocked.Exchange( ref texturesOutOfSpace, 1 ) == 0 )
		{
			reporter.Breadcrumb( "texture_manager", text );
			reporter.SetFingerprint( "texture_manager_out_of_space" );
			reporter.Send( text, exiting: false );

			// The process goes on: what it reports next groups by its own stack again
			reporter.SetFingerprint( null );
		}

		return text;
	}
}
