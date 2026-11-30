using System.Diagnostics;
using System.IO;
using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using GpuDevice = Borealis.Gpu.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-load "a.shader_c;b.shader_c" [-package-load-embedded folder] [-package-load-check] [-package-load-out folder]</c>:
/// how long a package's shaders take from mount to first draw, as the game loads them: the package mounts
/// (<see cref="PassModules.CompileMounted"/>), then each shader's material draws once, its stages compiled as they're asked for.
/// Cold (an empty pass cache) and then warm (the cache the cold run left), each on a new device. With
/// <c>-package-load-embedded</c> the device's embedded folder is that one (<c>-package-precompile</c>'s output, checked or
/// not), so the stages are read from its offline compiles; without, an empty one, so they compile at run time, unchecked as
/// the device compiles them, or checked with <c>-package-load-check</c> (<see cref="PassModules.CheckEmbeddedUniformity"/>).
/// Prints each run's mount and draw time and its run-time compiles. Nothing of the engine starts.
/// </summary>
internal static class PackageLoadTime
{
	public static bool Requested => Args.String( "-package-load" ) is not null;

	public static int Run()
	{
		var files = Args.String( "-package-load" ).Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Select( Path.GetFullPath ).ToList();
		var output = Path.GetFullPath( Args.String( "-package-load-out" ) ?? "package-load" );
		var check = Args.Has( "-package-load-check" );
		var embedded = Args.String( "-package-load-embedded" ) is { } given ? Path.GetFullPath( given ) : Path.Combine( output, "embedded-empty" );

		// The device first: nothing is deleted or made on disk for a run that can't start
		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab package load time",
			Presentation = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) Console.WriteLine( $"Borealis.Gpu: {m.Severity} {m.Text}" ); },
		} );

		if ( Directory.Exists( output ) ) Directory.Delete( output, true );

		// The package as it's mounted: its files under shaders/, by the names its materials give
		var package = Path.Combine( output, "package" );
		Directory.CreateDirectory( Path.Combine( package, "shaders" ) );
		var mounted = files.Select( f => Path.Combine( package, "shaders", Path.GetFileName( f ) ) ).ToList();
		for ( int i = 0; i < files.Count; i++ ) File.Copy( files[i], mounted[i] );
		Directory.CreateDirectory( embedded );
		var cache = Path.Combine( output, "passes" );

		var where = Args.String( "-package-load-embedded" ) is null ? $"no offline compiles, run-time compiles {(check ? "checked" : "unchecked")}" : $"offline compiles from {embedded}";
		Console.WriteLine( $"Package load: {files.Count} shaders, {where}" );
		var previous = RenderHost.Current;
		try
		{
			foreach ( var run in new[] { "cold", "warm" } )
			{
#pragma warning disable CA2000 // Disposed at the end of the run (the analyzer loses it through the render host)
				using var device = new BackendDevice( gpu );
#pragma warning restore CA2000
				device.Content.Add( package );
				device.Passes.EmbeddedFolder = embedded;
				device.Passes.CacheFolder = cache;
				device.Passes.CheckEmbeddedUniformity = check;
				device.Passes.CompileInBackground = false;
				var compiles = 0;
				var errors = new List<string>();
				var compiled = new List<string>();
				device.Passes.Info = m =>
				{
					if ( !m.Contains( "run-time shader compile", StringComparison.Ordinal ) ) return;
					System.Threading.Interlocked.Increment( ref compiles );
					lock ( compiled ) compiled.Add( m );
				};
				device.Passes.Error = m => { lock ( errors ) errors.Add( m ); };
				RenderHost.Current = new BackendRenderHost( device );

				var clock = Stopwatch.StartNew();
				var mount = device.Passes.CompileMounted( "package", mounted ).GetAwaiter().GetResult();
				var mountTime = clock.Elapsed;
				var mountCompiles = compiles;
				var drawn = 0;
				foreach ( var file in mounted )
				{
					if ( ((Borealis.GpuDevice)device).CreateMaterial( Path.GetFileNameWithoutExtension( file ), $"shaders/{Path.GetFileNameWithoutExtension( file )}.shader" ) is BackendMaterial { Shader: not null } material )
					{
						SurfaceParity.Render( device, material );
						drawn++;
					}
				}

				gpu.WaitIdle();
				Console.WriteLine( $"  {run}: mount {mountTime.TotalSeconds:F2} s ({mount.Stages} stages, {mount.Failed} failed, {mountCompiles} run-time compiles), "
					+ $"to first draw of {drawn} {clock.Elapsed.TotalSeconds:F2} s; {compiles} run-time compiles in all{(errors.Count > 0 ? $"; {errors.Count} errors: {errors[0]}" : "")}" );

				// With offline compiles, what still compiled at run time, and why (RuntimeShaderCompiles)
				if ( Args.String( "-package-load-embedded" ) is not null )
				{
					foreach ( var line in compiled ) Console.WriteLine( $"    {line}" );
				}
			}
		}
		finally
		{
			gpu.WaitIdle();
			RenderHost.Current = previous;
		}

		return 0;
	}
}
