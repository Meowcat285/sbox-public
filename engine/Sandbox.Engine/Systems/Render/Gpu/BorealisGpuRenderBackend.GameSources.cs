using System.IO;

namespace Sandbox;

/// <summary>
/// A game's own shader sources (a <c>shaders/rock.shader</c>, Slang or VFX: a VFX one is read as the module it converts to,
/// and the <c>.slang</c> modules and
/// headers it imports, with the offline compile the editor made beside it, <c>rock.shader_c</c>), found on
/// disk for Borealis.Gpu (<see cref="Borealis.Source2.ContentFiles.ResolveSource"/>).
/// A local project's are where they are. A package's are in the download cache, each named by its hash, so the folder
/// they're in is laid out once by name under <c>.source2/gamesources</c>: there an import finds its file, and the compiler
/// the offline compile beside its source.
/// </summary>
internal sealed partial class BorealisGpuRenderBackend
{
	static readonly string[] SourceExtensions = [".slang", ".slangh", ".slang_c", ".hlsl", ".fxc"];
	static readonly Dictionary<string, string> laidOut = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A <c>.shader</c> or <c>.shader_c</c> (<see cref="IsModuleFile"/>).</summary>
	static bool IsShaderFile( string name ) =>
		name.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Whether a shader file on disk is something Borealis.Gpu reads: any <c>.shader</c> (a module source, Slang or VFX), or a
	/// <c>.shader_c</c> that's a Slang compile (<c>SLGC</c>) by content; a vfx <c>.shader_c</c> isn't.
	/// </summary>
	static bool IsModuleFile( string full ) =>
		!full.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) || Sandbox.ShaderCompiler.ShaderFormat.IsSlangCompiledFile( full );

	/// <summary>
	/// What <see cref="MountedSource"/> and <see cref="MountedFile"/> look in, as a number that changes with it: mounts and
	/// unmounts anywhere, and which file systems the game's and the menu's contexts mount.
	/// </summary>
	internal static long MountsVersion() => ((long)BaseFileSystem.MountChanges << 32)
		| (uint)HashCode.Combine( System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Game?.FileMount ),
			System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Menu?.FileMount ) );

	internal static string MountedSource( string path )
	{
		foreach ( var context in (Sandbox.Engine.GlobalContext[])[Sandbox.Engine.GlobalContext.Game, Sandbox.Engine.GlobalContext.Menu] )
		{
			if ( context?.FileMount is not { } mount ) continue;
			try
			{
				if ( !mount.FileExists( path ) || mount.GetFullPath( path ) is not { } full ) continue;
				return string.Equals( Path.GetFileName( full ), Path.GetFileName( path ), StringComparison.OrdinalIgnoreCase ) ? full : LayOut( mount, path );
			}
			catch ( IOException )
			{
				// A package mounting or unmounting while a worker looks: not found this time
			}
		}

		return null;
	}

	/// <summary>
	/// <paramref name="path"/>'s folder's shader sources in <paramref name="mount"/>, subfolders and all, copied by name into
	/// a folder named for where they are on disk (a new version of any is a new folder); <paramref name="path"/>'s copy.
	/// </summary>
	static string LayOut( BaseFileSystem mount, string path )
	{
		var folder = Path.GetDirectoryName( path.Replace( '\\', '/' ) )?.Replace( '\\', '/' ) ?? "";
		var files = mount.FindFile( folder, "*", recursive: true )
			.Where( f => SourceExtensions.Contains( Path.GetExtension( f ), StringComparer.OrdinalIgnoreCase ) || IsShaderFile( f ) )
			.Select( f => (Name: f.Replace( '\\', '/' ), Full: mount.GetFullPath( $"{folder}/{f}" )) )
			.Where( f => f.Full is not null )
			.OrderBy( f => f.Name, StringComparer.OrdinalIgnoreCase )
			.ToList();

		var identity = string.Join( "\n", files.Select( f => $"{f.Name}|{f.Full}" ) );
		lock ( laidOut )
		{
			if ( laidOut.TryGetValue( identity, out var known ) ) return Path.Combine( known, Path.GetFileName( path ) );
		}

		var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( identity ) ) )[..16].ToLowerInvariant();
		var target = Path.Combine( EngineFileSystem.Root.GetFullPath( "/.source2/gamesources" ), hash, folder );
		foreach ( var (name, full) in files )
		{
			var copy = Path.Combine( target, name );
			if ( File.Exists( copy ) ) continue;

			// A .shader_c is laid out only when it's a Slang compile: told by content, read here once per new folder
			if ( IsShaderFile( name ) && !IsModuleFile( full ) ) continue;
			Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
			File.Copy( full, copy + ".tmp", overwrite: true );
			File.Move( copy + ".tmp", copy, overwrite: true );
		}

		lock ( laidOut ) laidOut[identity] = target;
		return Path.Combine( target, Path.GetFileName( path ) );
	}
}
