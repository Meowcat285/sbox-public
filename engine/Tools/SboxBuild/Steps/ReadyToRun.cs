using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Facepunch.Steps;

/// <summary>
/// Compiles the managed assemblies in game/bin/managed ahead of time (ReadyToRun, crossgen2) for this machine's platform, so
/// the game runs their precompiled code rather than JIT compiling each method the first time it's called. Every launch
/// JIT compiled the engine's code as it first ran: a map's load spent over a second of its main thread there (Construct).
/// The IL stays in each assembly, so anything that reads it (the compiler's references, Cecil) is unchanged, and a method
/// whose precompiled code doesn't fit the runtime it meets is compiled as before. Each output is kept by its input's hash,
/// so a build compiles only the assemblies that changed. Off with SBOX_NO_READYTORUN=1.
/// </summary>
internal static class ReadyToRun
{
	const string CacheFormat = "1";

	internal static void Run( string rootDir )
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_NO_READYTORUN" ) == "1" )
		{
			Log.Info( "Skipping ReadyToRun: SBOX_NO_READYTORUN=1" );
			return;
		}

		var rid = RuntimeInformation.OSArchitecture switch
		{
			Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
			Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
			Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
			Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
			_ => null,
		};

		if ( rid is null )
		{
			Log.Info( "Skipping ReadyToRun: no crossgen2 for this platform" );
			return;
		}

		// The framework this build runs on: the game's (net10.0, the newest patch installed, as the Linux build stages)
		var framework = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd( Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar );
		var version = Path.GetFileName( framework );
		var managedDir = Path.Combine( rootDir, "game", "bin", "managed" );
		var workDir = Path.Combine( rootDir, "engine", "obj", "readytorun" );
		var cacheDir = Path.Combine( workDir, "cache" );
		Directory.CreateDirectory( cacheDir );

		BuildDisplay.Status( "ReadyToRun compile managed assemblies" );
		// Without it the assemblies stay IL, as they were: JIT compiled, the game the same
		var crossgen = Crossgen2( workDir, rid, version );
		if ( crossgen is null ) return;

		var inputs = Directory.GetFiles( managedDir, "*.dll" ).Where( IsIlOnly ).OrderBy( f => f, StringComparer.Ordinal ).ToArray();
		var stamp = $"{CacheFormat}|{rid}|{version}";
		var compiled = 0;
		var reused = 0;
		var failed = 0;
		BuildDisplay.Progress( 0, inputs.Length );

		// A few at once, each with a share of the cores: most assemblies are small and spend their time starting up
		var parallel = Math.Clamp( Environment.ProcessorCount / 4, 1, 8 );
		var threads = Math.Max( 1, Environment.ProcessorCount / parallel );

		// Into the cache first, every one: the folder's assemblies are the references each compile reads, so none is replaced
		// until all are made
		var done = 0;
		var outputs = new string[inputs.Length];
		Parallel.For( 0, inputs.Length, new ParallelOptions { MaxDegreeOfParallelism = parallel }, i =>
		{
			var input = inputs[i];
			var name = Path.GetFileNameWithoutExtension( input );
			var cached = Path.Combine( cacheDir, $"{name}.{Hash( input, stamp )}.dll" );
			if ( File.Exists( cached ) )
			{
				outputs[i] = cached;
				Interlocked.Increment( ref reused );
			}
			else if ( Compile( crossgen, framework, managedDir, input, cached, threads ) )
			{
				outputs[i] = cached;
				Interlocked.Increment( ref compiled );
			}
			else
			{
				// Left as IL: it's JIT compiled as before
				Interlocked.Increment( ref failed );
			}

			BuildDisplay.Progress( Interlocked.Increment( ref done ), inputs.Length );
		} );

		for ( int i = 0; i < inputs.Length; i++ )
		{
			if ( outputs[i] is not { } cached ) continue;
			File.Copy( cached, inputs[i], true );

			// The outputs of the assembly's earlier versions
			var name = Path.GetFileNameWithoutExtension( inputs[i] );
			foreach ( var old in Directory.GetFiles( cacheDir, $"{name}.*.dll" ) )
			{
				if ( old != cached && Path.GetFileNameWithoutExtension( old ) is { Length: > 17 } stem && stem[..^17] == name ) File.Delete( old );
			}
		}

		Log.Info( $"ReadyToRun: {compiled} compiled, {reused} unchanged, {failed} left as IL ({rid}, .NET {version})" );
	}

	/// <summary>Whether <paramref name="path"/> is a managed assembly with IL and no precompiled code yet (not a reference assembly).</summary>
	static bool IsIlOnly( string path )
	{
		try
		{
			using var stream = File.OpenRead( path );
			using var pe = new PEReader( stream );
			if ( !pe.HasMetadata || pe.PEHeaders.CorHeader is not { } cor ) return false;
			if ( cor.ManagedNativeHeaderDirectory.Size != 0 || (cor.Flags & CorFlags.ILOnly) == 0 ) return false;

			var metadata = pe.GetMetadataReader();
			if ( !metadata.IsAssembly ) return false;
			foreach ( var handle in metadata.GetAssemblyDefinition().GetCustomAttributes() )
			{
				var attribute = metadata.GetCustomAttribute( handle );
				if ( attribute.Constructor.Kind != HandleKind.MemberReference ) continue;
				var parent = metadata.GetMemberReference( (MemberReferenceHandle)attribute.Constructor ).Parent;
				if ( parent.Kind == HandleKind.TypeReference && metadata.GetString( metadata.GetTypeReference( (TypeReferenceHandle)parent ).Name ) == "ReferenceAssemblyAttribute" ) return false;
			}

			return true;
		}
		catch ( BadImageFormatException )
		{
			return false;
		}
	}

	/// <summary>The first 16 hex digits of the input's hash with what else its output depends on.</summary>
	static string Hash( string path, string stamp )
	{
		using var sha = SHA256.Create();
		var bytes = File.ReadAllBytes( path );
		sha.TransformBlock( bytes, 0, bytes.Length, null, 0 );
		var tail = System.Text.Encoding.UTF8.GetBytes( stamp );
		sha.TransformFinalBlock( tail, 0, tail.Length );
		return Convert.ToHexString( sha.Hash )[..16].ToLowerInvariant();
	}

	static bool Compile( string crossgen, string framework, string managedDir, string input, string output, int threads )
	{
		var temp = output + ".tmp";
		var arguments = $"\"{input}\" -o \"{temp}\" -O --targetos:{TargetOs()} --targetarch:{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()} "
			+ $"-r \"{Path.Combine( framework, "*.dll" )}\" -r \"{Path.Combine( managedDir, "*.dll" )}\" --parallelism:{threads}";
		// Run quietly: an assembly it can't compile stays IL, which isn't a build error
		using var process = new System.Diagnostics.Process();
		process.StartInfo = new System.Diagnostics.ProcessStartInfo( crossgen, arguments ) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
		process.Start();
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		process.WaitForExit();
		var said = (stdout.Result + "\n" + stderr.Result).Trim();
		if ( process.ExitCode == 0 && File.Exists( temp ) )
		{
			File.Move( temp, output, true );
			return true;
		}

		if ( File.Exists( temp ) ) File.Delete( temp );
		var why = said.Split( '\n' ).FirstOrDefault( l => l.Contains( "rror", StringComparison.Ordinal ) ) ?? said.Split( '\n' ).FirstOrDefault();
		Log.Warning( $"ReadyToRun: left {Path.GetFileName( input )} as IL: {why?.Trim()}" );
		return false;
	}

	static string TargetOs() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";

	/// <summary>crossgen2 for <paramref name="rid"/> at the framework's version, restored from NuGet into the packages folder.</summary>
	static string Crossgen2( string workDir, string rid, string version )
	{
		var package = $"Microsoft.NETCore.App.Crossgen2.{rid}";
		var project = Path.Combine( workDir, "crossgen2", "crossgen2.csproj" );
		Directory.CreateDirectory( Path.GetDirectoryName( project ) );
		File.WriteAllText( project,
			$"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
			  <ItemGroup><PackageDownload Include="{package}" Version="[{version}]" /></ItemGroup>
			</Project>
			""" );

		if ( !Utility.RunDotnetCommand( Path.GetDirectoryName( project ), "restore" ) )
		{
			Log.Warning( $"ReadyToRun skipped: couldn't restore {package} {version}" );
			return null;
		}

		var packages = Environment.GetEnvironmentVariable( "NUGET_PACKAGES" );
		if ( string.IsNullOrEmpty( packages ) )
		{
			string listed = null;
			Utility.RunProcess( "dotnet", "nuget locals global-packages --list", Path.GetDirectoryName( project ), onDataReceived: ( _, e ) =>
			{
				if ( e.Data?.Trim() is { } line && line.StartsWith( "global-packages:", StringComparison.OrdinalIgnoreCase ) ) listed = line["global-packages:".Length..].Trim();
			} );
			packages = listed ?? Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), ".nuget", "packages" );
		}

		var tool = Path.Combine( packages, package.ToLowerInvariant(), version, "tools", OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2" );
		if ( !File.Exists( tool ) )
		{
			Log.Warning( $"ReadyToRun skipped: no crossgen2 at {tool}" );
			return null;
		}

		return tool;
	}
}
