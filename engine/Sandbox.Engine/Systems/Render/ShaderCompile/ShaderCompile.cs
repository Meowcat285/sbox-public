using System.Threading;

namespace Sandbox.Engine.Shaders;

public static class ShaderCompile
{
	static IVfx native;

	/// <summary>
	/// The results of a shader compile
	/// </summary>
	public class Results
	{
		/// <summary>
		/// True if the shader was compiled successfully. False indicates an error
		/// occurred. You can dig deeper into why in Programs.
		/// </summary>
		public bool Success { get; set; }

		/// <summary>
		/// If true then this compile was skipped because nothing changed
		/// </summary>
		public bool Skipped { get; set; }

		/// <summary>
		/// If successful, this contains the actual resource-encoded bytes of the
		/// shader compile.
		/// </summary>
		public byte[] CompiledShader { get; set; }

		/// <summary>
		/// The results of an individual shader program compile (PS, VS etc)
		/// </summary>
		public class Program
		{
			/// <summary>
			/// The identifier for this program
			/// </summary>
			public string Name { get; set; }

			/// <summary>
			/// How many combos had to be compiled for this program. This is Static * Dynamic.
			/// </summary>
			public int ComboCount { get; set; }

			/// <summary>
			/// The full pre-processed source for this shader
			/// </summary>
			public string Source { get; set; }

			/// <summary>
			/// True if this was compiled successfully
			/// </summary>
			public bool Success { get; set; }

			/// <summary>
			/// Shader compile output, warnings and errors
			/// </summary>
			public List<string> Output { get; set; }

			internal void Log( string line )
			{
				Output ??= new List<string>();
				Output.Add( line );
			}
		}

		public List<Program> Programs { get; set; } = new List<Program>();

		/// <summary>
		/// Compiled by the Slang route, as every shader is: a <c>.shader</c> into its SLGC <c>.shader_c</c>, or a <c>.slang</c>
		/// module or header, which compiles only through the shaders that use it (nothing written). The editor's project
		/// compile follows it.
		/// </summary>
		internal bool Slang { get; init; }
	}


	static ShaderCompile()
	{
		string dllName = "vfx_vulkan.dll";

		if ( !native.IsNull )
			return;

		native = NativeEngine.CreateInterface.LoadInterface( dllName, "VFX_DLL_001" );

		if ( native.IsNull )
			throw new System.Exception( $"Failed to load {dllName}" );

		// the shader compiler only needs the filesystem interface so we just pass
		// in the createinterface for that, directly.
		var createinterface = NativeEngine.CreateInterface.GetCreateInterface( "filesystem_stdio.dll" );

		native.Init( createinterface );
	}

	sealed class IncludeCacheScope : IDisposable
	{
		readonly bool _batch;
		bool _disposed;

		public IncludeCacheScope( bool batch )
		{
			_batch = batch;
			ShaderTools.BeginIncludeCache( batch );
			native.BeginIncludeCache( batch );
		}

		public void Dispose()
		{
			if ( _disposed ) return;
			_disposed = true;
			native.EndIncludeCache( _batch );
			ShaderTools.EndIncludeCache( _batch );
		}
	}

	/// <summary>
	/// Shares a thread-safe shader include cache (both found and missing paths) across native shader parsing
	/// and DXC compilation for the lifetime of the returned scope. Non-batch scopes refresh the cache on entry
	/// so overlapping editor compiles after a save never read stale includes; batch scopes keep entries alive
	/// across all shaders in the batch and clear when the outermost scope ends.
	/// </summary>
	internal static IDisposable BeginIncludeCache( bool batch = false ) => new IncludeCacheScope( batch );

	/// <summary>
	/// Compile a shader from a filename ("/folder/file.shader"): every <c>.shader</c> compiles with Slang into its SLGC
	/// <c>.shader_c</c> beside it (<see cref="Borealis.Backend.OfflineShaders.CompileGameShaderAsync"/>), a VFX one as the module
	/// it converts to (<see cref="Sandbox.ShaderCompiler.ShaderFormat.ModuleText"/>; one the converter refuses fails with the
	/// reason). Skipped when its compile is current. A <c>.slang</c> module or <c>.slangh</c> header compiles only through the
	/// shaders that use it: nothing is written.
	/// </summary>
	internal static async Task<Results> Compile( string absoluteFilePath, string relativeFilePath, ShaderCompileOptions compileOptions, CancellationToken token )
	{
		if ( !absoluteFilePath.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			return new Results { Success = true, Skipped = true, Slang = true };

		var program = new Results.Program { Name = "Slang" };
		var game = System.IO.Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );
		var outcome = await Borealis.Backend.OfflineShaders.CompileGameShaderAsync( game, absoluteFilePath, line =>
		{
			lock ( program ) program.Log( line );
			if ( compileOptions.ConsoleOutput ) Console.WriteLine( line );
		} );
		token.ThrowIfCancellationRequested();

		program.Success = outcome is not Sandbox.ShaderCompiler.OfflineResult.Failed;
		var output = Sandbox.ShaderCompiler.SlangOutput.PathOf( absoluteFilePath );
		return new Results
		{
			Success = program.Success,
			Skipped = outcome is Sandbox.ShaderCompiler.OfflineResult.UpToDate or Sandbox.ShaderCompiler.OfflineResult.Skipped,
			CompiledShader = outcome is Sandbox.ShaderCompiler.OfflineResult.Compiled && System.IO.File.Exists( output ) ? await System.IO.File.ReadAllBytesAsync( output, token ) : null,
			Programs = [program],
			Slang = true,
		};
	}

	/// <summary>
	/// Where a shader's GPU-driven variant is written: <c>shaders/complex.shader</c> to <c>shaders/complex.gpudriven.shader_c</c>.
	/// </summary>
	internal static string GpuDrivenPath( string shaderPath ) => System.IO.Path.ChangeExtension( shaderPath, null ) + ".gpudriven.shader_c";

	/// <summary>
	/// What a shader's GPU-driven variant is made from besides its source: its classic file, and the wrapper vfx appends
	/// (<c>sbox/gpu_driven.slangh</c>) and the record offsets it includes (<c>sbox/record_offsets.slangh</c>) where they're beside it.
	/// </summary>
	static IEnumerable<string> GpuDrivenInputs( string shaderPath )
	{
		yield return shaderPath + "_c";
		var folder = System.IO.Path.GetDirectoryName( shaderPath );
		foreach ( var file in new[] { "sbox/gpu_driven.slangh", "sbox/record_offsets.slangh" } )
		{
			var path = System.IO.Path.Combine( folder, file );
			if ( System.IO.File.Exists( path ) ) yield return path;
		}
	}

	/// <summary>The compile flag that makes vfx_vulkan compile the GPU-driven variant (<c>VFX_COMPILE_SHADER_FLAGS_BOREALIS_GPU_DRIVEN</c>).</summary>
	const uint GpuDrivenFlag = 0x8;

	// Mounted null in ShaderCompiler.exe, Assets doesn't contain all projects in editor
	internal static BaseFileSystem FileSystem => EngineFileSystem.Mounted ?? EngineFileSystem.Assets;

	static async Task<Results> CompileShader( ShaderSource s, ShaderCompileOptions compileOptions, CancellationToken token )
	{
		var result = new Results();
		using var vfx = new VfxShader();
		if ( !vfx.LoadFromSource( s.AbsolutePath ) )
		{
			Log.Warning( $"Failed to load shader file ({s.AbsolutePath}) - is it in an assets folder?" );
			return result;
		}

		// Open the source file
		var source = await System.IO.File.ReadAllTextAsync( s.AbsolutePath );

		// Share one compile context across all programs so included files are only loaded once per shader.
		using var context = GetSharedContext();

		// Snapshot - the loop awaits per program, so anything touching the list while a
		// compile is in flight would invalidate a live enumerator.
		foreach ( var program in s.Programs.ToArray() )
		{
			var success = await program.Compile( compileOptions, vfx, source, context, result, token, s.AbsolutePath, s.RelativePath );

			if ( !success )
				return result;
		}

		vfx.native.FinalizeCompile();
		vfx.native.InitializeWrite();

		// core shader
		string relativePath = FileSystem.GetRelativePath( s.AbsolutePath );
		bool coreAsset = !string.IsNullOrEmpty( relativePath ) && EngineFileSystem.CoreContent.FileExists( relativePath );

		// serialize it
		var bytes = s.Serialize( vfx, result, serializeSource: !coreAsset );

		// convert to a resource file
		result.CompiledShader = CompileResourceFile( s.AbsolutePath, bytes );
		result.Success = true;

		// done
		return result;
	}

	/// <summary>
	/// Convert a shader to a resource file
	/// </summary>
	static unsafe byte[] CompileResourceFile( string filename, byte[] data )
	{
		// resourcecompiler only loads in tools mode
		if ( !Application.IsEditor )
			return ShaderSource.WriteResourceFile( filename, data, ShaderTools.GetResourceVersion() );

		fixed ( byte* dataPtr = data )
		{
			using CUtlBuffer buffer = IResourceCompilerSystem.GenerateResourceBytes( filename, (IntPtr)dataPtr, data.Length );
			return buffer.ToArray();
		}
	}

	internal static CompiledCombo CompileSingleCombo( VfxShader vfx, ProgramSource program, ulong staticCombo, ulong dynamicCombo, ShaderCompileContext context, bool useShaderCache, bool gpuDriven = false )
	{
		var result = native.CompileShader( context.GetNative(), staticCombo, dynamicCombo, vfx.native, NativeEngine.VfxCompileTarget_t.SM_6_0_VULKAN, program.ProgramType, useShaderCache, gpuDriven ? GpuDrivenFlag : 0 );
		return new CompiledCombo( result, program, staticCombo, dynamicCombo );
	}

	/// <summary>
	/// How many combos to compile at once: <see cref="ShaderCompileOptions.MaxThreads"/> if set, otherwise one per core
	/// </summary>
	internal static int ComboThreads( ShaderCompileOptions options )
	{
		if ( options.MaxThreads > 0 )
			return options.MaxThreads;

		return Environment.ProcessorCount;
	}

	internal static ShaderCompileContext GetSharedContext()
	{
		return new ShaderCompileContext( native.CreateSharedContext() );
	}
}
