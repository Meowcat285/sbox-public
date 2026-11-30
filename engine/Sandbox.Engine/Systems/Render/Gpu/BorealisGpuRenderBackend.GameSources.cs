using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;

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

	// Each mount's folders laid out, by folder: the latest layout, with the mounts it was made in (MountsVersion) and how many
	// shader sources had been written (SourceWritten). Asked again in the same, the first asker's work is joined before
	// anything is enumerated; a mount that goes is forgotten with its file system, and each folder keeps one layout
	static readonly ConditionalWeakTable<BaseFileSystem, ConcurrentDictionary<string, Layout>> laidOut = new();

	sealed record Layout( long Mounts, long Written, Lazy<LaidOut> Work );

	static long sourcesWritten;

	/// <summary>
	/// A file was written (<see cref="BaseFileSystem.FileWritten"/>): a shader source's (a <c>.shader</c>, or a Slang module or
	/// header it imports) makes the next look lay its folder out again, so an edited include reaches the shaders beside it.
	/// </summary>
	internal static void SourceWritten( string path )
	{
		if ( Borealis.Source2.Shaders.ShaderLibrary.IsShaderSource( path ) ) Interlocked.Increment( ref sourcesWritten );
	}

	/// <summary>
	/// A file was written (<see cref="BaseFileSystem.FileWritten"/>): source folders are laid out again first, then the
	/// shader library's generation moves (<see cref="Borealis.Source2.Shaders.ShaderLibrary.FileWritten"/>). A lookup that sees the new generation
	/// then sees the new layout too, rather than keeping the old layout under the new generation.
	/// </summary>
	internal static void ShaderFileWritten( string path, Action<string> library )
	{
		SourceWritten( path );
		library( path );
	}

	// A folder's layout on disk, with each source it copied (name under the folder: physical file, length, write time)
	sealed record LaidOut( string Target, Dictionary<string, (string Full, long Length, long Ticks)> Sources )
	{
		// Whether the source of a file in the folder is still the one laid out (a package's file rewritten in place isn't)
		public bool Holds( string name, string full )
		{
			if ( !Sources.TryGetValue( name, out var source ) || !string.Equals( source.Full, full, StringComparison.OrdinalIgnoreCase ) ) return false;
			var info = new FileInfo( full );
			return info.Exists && info.Length == source.Length && info.LastWriteTimeUtc.Ticks == source.Ticks;
		}
	}

	/// <summary>A <c>.shader</c> or <c>.shader_c</c> (<see cref="IsModuleFile"/>).</summary>
	static bool IsShaderFile( string name ) =>
		name.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) || name.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Whether a shader file is something Borealis.Gpu reads: any <c>.shader</c> (a module source, Slang or VFX), or a
	/// <c>.shader_c</c> that's a Slang compile (<c>SLGC</c>) by content; a vfx <c>.shader_c</c> isn't. Told by its
	/// <paramref name="name"/>, as the mount names it: a package's file on disk is named by its hash, with no extension.
	/// </summary>
	static bool IsModuleFile( string name, string full ) =>
		!name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) || Sandbox.ShaderCompiler.ShaderFormat.IsSlangCompiledFile( full );

	/// <summary>
	/// What <see cref="MountedSource(string)"/> and <see cref="MountedFile(string)"/> look in, as a number that changes with it: mounts and
	/// unmounts anywhere, and which file systems the game's and the menu's contexts mount.
	/// </summary>
	internal static long MountsVersion() => ((long)BaseFileSystem.MountChanges << 32)
		| (uint)HashCode.Combine( System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Game?.FileMount ),
			System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( Sandbox.Engine.GlobalContext.Menu?.FileMount ) );

	internal static string MountedSource( string path ) => MountedSource( path, out _ );

	/// <summary>
	/// <see cref="MountedSource(string)"/>, and whether a mount couldn't be read while it looked (mounting or unmounting, a
	/// folder that failed to lay out): not found this time only.
	/// </summary>
	internal static string MountedSource( string path, out bool failed )
	{
		failed = false;
		foreach ( var context in (Sandbox.Engine.GlobalContext[])[Sandbox.Engine.GlobalContext.Game, Sandbox.Engine.GlobalContext.Menu] )
		{
			if ( context?.FileMount is not { } mount ) continue;
			string full;
			try
			{
				if ( !mount.FileExists( path ) || (full = mount.GetFullPath( path )) is null ) continue;
			}
			catch ( IOException )
			{
				// A package mounting or unmounting while a worker looks: not found this time
				failed = true;
				continue;
			}

			if ( string.Equals( Path.GetFileName( full ), Path.GetFileName( path ), StringComparison.OrdinalIgnoreCase ) ) return full;
			var laid = LayOut( mount, path, full );
			failed |= laid is null;
			return laid;
		}

		return null;
	}

	/// <summary>
	/// <paramref name="path"/>'s folder's shader sources in <paramref name="mount"/>, subfolders and all, copied by name into
	/// a folder named for where they are on disk (a new version of any is a new folder); <paramref name="path"/>'s copy, or
	/// null when the mount changed under the layout (unmounted, a file gone or rewritten while it was copied): asked again,
	/// it's laid out again. <paramref name="full"/> is where the mount has <paramref name="path"/> on disk.
	/// </summary>
	internal static string LayOut( BaseFileSystem mount, string path, string full )
	{
		path = path.Replace( '\\', '/' );
		var folder = Path.GetDirectoryName( path )?.Replace( '\\', '/' ) ?? "";
		var name = Path.GetFileName( path );
		var mounts = MountsVersion();
		var written = Interlocked.Read( ref sourcesWritten );
		var folders = laidOut.GetValue( mount, _ => new( StringComparer.OrdinalIgnoreCase ) );
		var layout = folders.GetOrAdd( folder, _ => New( mount, folder, mounts, written ) );
		if ( layout.Mounts != mounts || layout.Written != written ) layout = Replace( mount, folders, folder, layout, mounts, written );
		var done = Run( folders, folder, layout );

		// Its source changed in place since (nothing was told written, the mounts didn't move): laid out again, once
		if ( done is not null && !done.Holds( name, full ) ) done = Run( folders, folder, Replace( mount, folders, folder, layout, mounts, written ) );
		return done is null ? null : Path.Combine( done.Target, name );
	}

	static Layout New( BaseFileSystem mount, string folder, long mounts, long written ) => new( mounts, written, new( () => CopySources( mount, folder ) ) );

	// A newer layout in place of stale, unless another asker replaced it first: then theirs
	static Layout Replace( BaseFileSystem mount, ConcurrentDictionary<string, Layout> folders, string folder, Layout stale, long mounts, long written )
	{
		var fresh = New( mount, folder, mounts, written );
		return folders.TryUpdate( folder, fresh, stale ) ? fresh : folders.GetOrAdd( folder, fresh );
	}

	// A layout's result, joining its work; one that failed is forgotten, so the next ask lays the folder out again
	static LaidOut Run( ConcurrentDictionary<string, Layout> folders, string folder, Layout layout )
	{
		try
		{
			return layout.Work.Value;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			folders.TryRemove( new KeyValuePair<string, Layout>( folder, layout ) );
			return null;
		}
	}

	static LaidOut CopySources( BaseFileSystem mount, string folder )
	{
		var files = new List<(string Name, string Full, long Length, long Ticks)>();
		foreach ( var found in mount.FindFile( folder, "*", recursive: true ) )
		{
			if ( !Borealis.Source2.Shaders.ShaderLibrary.IsShaderSource( found ) ) continue;
			if ( mount.GetFullPath( $"{folder}/{found}" ) is not { } full ) continue;

			// Gone since it was listed: the mount is going, so this layout isn't kept
			var info = new FileInfo( full );
			if ( !info.Exists ) throw new FileNotFoundException( $"Shader source {found} went while its folder was laid out", full );
			files.Add( (found.Replace( '\\', '/' ), full, info.Length, info.LastWriteTimeUtc.Ticks) );
		}

		files.Sort( ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name ) );
		var identity = folder + "\n" + string.Join( "\n", files.Select( f => FormattableString.Invariant( $"{f.Name}|{f.Full}|{f.Length}|{f.Ticks}" ) ) );
		var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( identity ) ) )[..16].ToLowerInvariant();
		var target = Path.Combine( EngineFileSystem.Root.GetFullPath( "/.source2/gamesources" ), hash, folder );
		var sources = new Dictionary<string, (string Full, long Length, long Ticks)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, full, length, ticks) in files )
		{
			sources[name] = (full, length, ticks);
			var copy = Path.Combine( target, name );
			if ( File.Exists( copy ) ) continue;

			// A .shader_c is laid out only when it's a Slang compile: told by content, read here once per new folder
			if ( IsShaderFile( name ) && !IsModuleFile( name, full ) ) continue;
			Directory.CreateDirectory( Path.GetDirectoryName( copy ) );

			// Copied beside it under a name of its own, then moved into place whole: another process (or a layout of the same
			// files) laying it out at once copies its own, and whichever lands first is the one kept (they're the same files)
			var temporary = $"{copy}.{Guid.NewGuid():N}.tmp";
			try
			{
				File.Copy( full, temporary );
				var current = new FileInfo( full );
				if ( !current.Exists || current.Length != length || current.LastWriteTimeUtc.Ticks != ticks )
					throw new IOException( $"Shader source changed while copying {full}" );

				try
				{
					File.Move( temporary, copy );
				}
				catch ( IOException ) when ( File.Exists( copy ) )
				{
				}
			}
			finally
			{
				File.Delete( temporary );
			}
		}

		return new LaidOut( target, sources );
	}
}
