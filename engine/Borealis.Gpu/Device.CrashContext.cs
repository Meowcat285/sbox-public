using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>Records the active driver call and shader in thread-local crash context for native crash reports.</summary>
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

	/// <summary>Cache the reporter's native context per thread.</summary>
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
	/// Record the driver call and shader until the scope ends. The call name must be a process-lifetime UTF-8 literal.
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

	/// <summary>
	/// Count concurrent layout creation for crash reports. Some drivers fail when pipeline and layout creation overlap.
	/// </summary>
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

	/// <summary>The crash reporter's <c>gpu_vendor</c> tag for a PCI vendor ID.</summary>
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
	/// Record each adapter's startup problem and tag the first adapter. Set <paramref name="send"/> to send a report
	/// grouped by stage and missing capability.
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

		if ( !send ) return;
		reporter.SetFingerprint( "gpu_startup", stage, MissingKey( first?.Missing ?? message ) );
		reporter.Send( $"Borealis.Gpu couldn't start ({stage}): {(first is null ? message : $"{first.Name}: {first.Missing}")}" );
	}

	/// <summary>Normalize device-specific limits so equivalent startup failures group together.</summary>
	static string MissingKey( string missing ) => System.Text.RegularExpressions.Regex.Replace( missing ?? "", @"\b\d+\b", "N" );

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

	internal void CommandListMisused( string name, string state )
	{
		if ( crashReporter is null ) return;
		crashReporter.SetTag( "vk_cmdbuf_corrupt", state );
		crashReporter.Breadcrumb( "vk_cmdbuf", $"{state} command list '{name ?? "unnamed"}' used: it isn't recording" );
	}

	int texturesOutOfSpace;

	/// <summary>Report bindless texture slot exhaustion once and list the largest groups of live textures in the message.</summary>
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

			// Restore default grouping for subsequent reports.
			reporter.SetFingerprint( null );
		}

		return text;
	}
}
