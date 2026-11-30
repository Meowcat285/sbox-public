using NativeEngine;

namespace Sandbox;

/// <summary>
/// The process's Borealis.Gpu crash diagnostics into native's crash reporter (ErrorReports, the native Sentry project),
/// where native's Vulkan renderer sent its own: tags, breadcrumbs and fingerprints under native's names, so device losses,
/// allocation failures and startup failures group with and are found by the same issues and queries. Each report sent is
/// logged too, with its tags and fingerprint, for builds and platforms that have no native Sentry.
/// </summary>
internal sealed class BorealisGpuCrashReports : Borealis.Gpu.ICrashReporter
{
	public static BorealisGpuCrashReports Instance { get; } = new();

	// What's set for the next report, for its log line
	readonly Dictionary<string, string> tags = new();
	string fingerprint;

	BorealisGpuCrashReports()
	{
	}

	public void SetTag( string key, string value )
	{
		lock ( tags )
		{
			if ( value is null ) tags.Remove( key );
			else tags[key] = value;
		}

		Native( () => NativeErrorReporter.SetTag( key, value ) );
	}

	public void Breadcrumb( string category, string text ) => Native( () => NativeErrorReporter.Breadcrumb( false, category, text ) );

	public void SetFingerprint( string part1, string part2 = null, string part3 = null )
	{
		lock ( tags ) fingerprint = string.Join( ", ", new[] { part1, part2, part3 }.Where( p => p is not null ) );
		Native( () => NativeErrorReporter.SetFingerprint( part1, part2, part3 ) );
	}

	public void Send( string message, bool exiting = true )
	{
		string said;
		lock ( tags ) said = $"{message}; fingerprint [{fingerprint}]; tags {string.Join( ", ", tags.OrderBy( t => t.Key ).Select( t => $"{t.Key}={t.Value}" ) )}";
		Log.Info( $"Crash report sent: {said}" );

		Native( () => NativeErrorReporter.CaptureEvent( "borealis_gpu", message ) );

		// The process exits next on its own, so what's queued goes first
		if ( !exiting ) return;
		Native( () => NativeErrorReporter.Flush( 3000 ) );
		Sandbox.Engine.ErrorReporter.Flush();
	}

	public nint ThreadCrashContext()
	{
		nint context = 0;
		Native( () => context = NativeErrorReporter.GraphicsCrashContext() );
		return context;
	}

	public nint PipelineLayoutCreates()
	{
		nint count = 0;
		Native( () => count = NativeErrorReporter.PipelineLayoutCreates() );
		return count;
	}

	/// <summary>
	/// The GPU in every native crash report (its <c>gpu</c> context, and the <c>gpu</c>, <c>gpudriver</c> and
	/// <c>rendersystem</c> tags), as native's renderer put it there once its device was made; <c>borealis_gpu</c> tells
	/// Borealis.Gpu's reports from native's.
	/// </summary>
	public void UpdateGpu( Borealis.Gpu.AdapterInfo adapter )
	{
		Native( () => NativeErrorReporter.UpdateGpu( adapter.Name, adapter.DeviceLocalBytes, adapter.DriverVersion, "vulkan" ) );
		SetTag( "borealis_gpu", "yes" );
	}

	// A process without the native engine (a test's) has no crash reporter to call
	static void Native( Action call )
	{
		try { call(); }
		catch ( Exception ) { }
	}

	/// <summary>
	/// Where the shader Aftermath blamed was loaded from, as native's <c>gpu_crash_shader_source</c>: <c>core</c> for the
	/// engine's own, <c>game</c> for a game's (games can override core shader paths), null when its compiled file can't be
	/// found (a shader made in code).
	/// </summary>
	public static string ShaderSource( string shader )
	{
		if ( string.IsNullOrWhiteSpace( shader ) ) return null;

		// Modules are named "<shader file> <entry>"
		var file = shader.Split( ' ', 2 )[0];
		var extension = file.LastIndexOf( '.' );
		var stem = extension > 0 && file[extension..].StartsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ? file[..extension] : file;

		try
		{
			foreach ( var candidate in (ReadOnlySpan<string>)[$"{stem}.shader_c", $"{stem}.shader"] )
			{
				var inGame = EngineFileSystem.Mounted?.FileExists( candidate ) ?? false;
				var inCore = EngineFileSystem.CoreContent?.FileExists( candidate ) ?? false;
				if ( !inGame && !inCore ) continue;
				if ( !inCore ) return "game";
				if ( !inGame ) return "core";

				// Both have it: core unless what's loaded is a game's file over it
				var loaded = EngineFileSystem.Mounted.GetFullPath( candidate );
				var core = EngineFileSystem.CoreContent.GetFullPath( candidate );
				return loaded is null || core is null || string.Equals( loaded, core, StringComparison.OrdinalIgnoreCase ) ? "core" : "game";
			}
		}
		catch ( Exception )
		{
		}

		return null;
	}
}
