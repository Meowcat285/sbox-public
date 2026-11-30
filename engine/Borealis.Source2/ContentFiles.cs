using System.IO;
using System.Linq;
using System.Threading;

namespace Borealis.Source2;

/// <summary>
/// Where compiled content is found: folders searched in order for a path like <c>shaders/complex.shader</c>, which
/// resolves to its compiled form (<c>.shader_c</c>), as the engine's GAME search path does.
/// </summary>
public sealed class ContentFiles
{
	// Each list is replaced whole when added to (under gate), never changed in place: the read workers search them without
	// a lock while the main thread adds a map's folder or package
	readonly object gate = new();
	string[] roots = [];
	int listChanges;

	void Append<T>( ref T[] list, T item, object gate )
	{
		lock ( gate )
		{
			Volatile.Write( ref list, [.. list, item] );
			listChanges++;
		}
	}

	/// <summary>
	/// What the host's file system mounts are now, for <see cref="Version"/>: it changes whenever what <see cref="Resolve"/>
	/// and <see cref="ResolveSource"/> find may have (a package mounted or unmounted). Null: they never change.
	/// </summary>
	public Func<long> SourcesVersion { get; set; }

	/// <summary>
	/// Changes whenever what these files find may have: a folder or package added here, or the host's mounts
	/// (<see cref="SourcesVersion"/>). What remembers a path as not found keeps this with it, and looks again once it differs.
	/// </summary>
	public (int Lists, long Sources) Version => (Volatile.Read( ref listChanges ), SourcesVersion?.Invoke() ?? 0);

	/// <summary>Search these folders, first first.</summary>
	public ContentFiles( params string[] roots )
	{
		foreach ( var root in roots ) Add( root );
	}

	/// <summary>The folders searched.</summary>
	public IReadOnlyList<string> Roots => roots;

	/// <summary>Search another folder, after the others.</summary>
	public void Add( string root )
	{
		if ( Directory.Exists( root ) ) Append( ref roots, Path.GetFullPath( root ), gate );
	}

	string[] fallbacks = [];

	/// <summary>
	/// The rest of the engine's GAME search path: searched after <see cref="Resolve"/> for shaders, which a game's may
	/// shadow, and before it for every other resource, as the engine's loose files come before a package's.
	/// </summary>
	public IReadOnlyList<string> Fallbacks => fallbacks;

	/// <summary>Search another folder after the others (<see cref="Fallbacks"/>).</summary>
	public void AddFallback( string root )
	{
		if ( Directory.Exists( root ) ) Append( ref fallbacks, Path.GetFullPath( root ), gate );
	}

	/// <summary>
	/// The game folder above <paramref name="start"/> (a repo checkout's <c>game/</c>): its <c>core</c> folder, then the
	/// citizen addon's assets when they're there, as the engine mounts them into its core content; empty if none is found.
	/// The rest of the engine's GAME search path are <see cref="Fallbacks"/>: the content addon's assets, then the menu's
	/// assets and the files compiled for them (<c>addons/menu/Transients</c>, which has the <c>sbox_props</c> models the menu
	/// uses, such as tall grass).
	/// </summary>
	public static ContentFiles FindGame( string start = null )
	{
		var directory = new DirectoryInfo( start ?? AppContext.BaseDirectory );
		while ( directory is not null )
		{
			foreach ( var game in (string[])[Path.Combine( directory.FullName, "game" ), directory.FullName] )
			{
				var core = Path.Combine( game, "core" );
				if ( !Directory.Exists( Path.Combine( core, "shaders" ) ) ) continue;
				var files = new ContentFiles( core, Path.Combine( game, "addons", "citizen", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "content", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "menu", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "menu", "Transients" ) );
				return files;
			}

			directory = directory.Parent;
		}

		return new ContentFiles();
	}

	long resolveFailures;

	/// <summary>
	/// <see cref="Resolve"/> or <see cref="ResolveSource"/> couldn't read a mount just now (a package mounting or unmounting,
	/// a source folder that failed to lay out): what wasn't found meanwhile is looked for again soon (any thread).
	/// </summary>
	internal void ResolveFailed() => Interlocked.Increment( ref resolveFailures );

	/// <summary>How many times <see cref="ResolveFailed"/> was told: a look across which it moved may have missed only for it.</summary>
	internal long ResolveFailures => Interlocked.Read( ref resolveFailures );

	/// <summary>
	/// Asked after the folders: where the host's own file system has a compiled file on disk, or null. A game package's
	/// files are named by their hash on disk, so only the host knows where its paths are.
	/// </summary>
	public Func<string, string> Resolve { get; set; }

	// Each path asked for as its compiled file's name: texture streaming asks for the same textures again and again, and making the
	// name each time was most of what a map's first seconds of streaming allocated
	readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> compiledNames = new( StringComparer.Ordinal );

	/// <summary><paramref name="path"/> with forward slashes, no leading slash and <c>_c</c> appended unless it's there.</summary>
	string CompiledName( string path )
	{
		if ( compiledNames.TryGetValue( path, out var name ) ) return name;
		name = path.Replace( '\\', '/' ).TrimStart( '/' );
		if ( !name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) name += "_c";
		compiledNames.TryAdd( path, name );
		return name;
	}

	/// <summary>
	/// The full path of a resource's compiled file (<c>_c</c> appended unless it's there), or null.
	/// </summary>
	public string Find( string path ) => Find( path, out _, foldersFirst: true );

	/// <summary>
	/// Find a compiled shader and indicate whether it came from a primary search folder: a mount's comes before the
	/// <see cref="Fallbacks"/>, so a game's shader shadows one of the same name there.
	/// </summary>
	public string Find( string path, out bool fromRoot ) => Find( path, out fromRoot, foldersFirst: false );

	/// <summary>
	/// The folders, then the mounts (<see cref="Resolve"/>) and the <see cref="Fallbacks"/>: with <paramref name="foldersFirst"/>
	/// the fallbacks before the mounts, as the engine resolves a resource, whose loose search path files come before a
	/// package's (a game shipping an older <c>tallgrass_a.vmat</c> than <c>addons/menu/Transients</c>' draws the engine's).
	/// </summary>
	string Find( string path, out bool fromRoot, bool foldersFirst )
	{
		fromRoot = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		path = CompiledName( path );

		foreach ( var root in roots )
		{
			var full = Path.Combine( root, path );
			if ( !File.Exists( full ) ) continue;
			fromRoot = true;
			return full;
		}

		if ( foldersFirst && InFallback( path ) is { } early ) return early;
		if ( Resolve?.Invoke( path ) is { } resolved && File.Exists( resolved ) ) return MostOf( resolved );
		return foldersFirst ? null : InFallback( path );
	}

	string InFallback( string path )
	{
		foreach ( var root in fallbacks )
		{
			var full = Path.Combine( root, path );
			if ( File.Exists( full ) ) return full;
		}

		return null;
	}

	/// <summary>
	/// Asked after the folders for a source file (a game's own <c>shaders/x.shader</c>): where the host's file system has it on
	/// disk under its own name, with the files beside it (what it imports, its offline compile <c>x.slang_c</c>), or null.
	/// A package's files are named by their hash on disk, so the host lays them out by name first.
	/// </summary>
	public Func<string, string> ResolveSource { get; set; }

	/// <summary>
	/// The full path of a source file (<c>shaders/x.shader</c>, as named, no <c>_c</c>): in a folder, else where
	/// <see cref="ResolveSource"/> lays it out, else in a fallback folder; null when there's none.
	/// </summary>
	public string FindSource( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		path = path.Replace( '\\', '/' ).TrimStart( '/' );
		foreach ( var root in roots )
		{
			var full = Path.Combine( root, path );
			if ( File.Exists( full ) ) return full;
		}

		if ( ResolveSource?.Invoke( path ) is { } resolved && File.Exists( resolved ) ) return resolved;

		foreach ( var root in fallbacks )
		{
			var full = Path.Combine( root, path );
			if ( File.Exists( full ) ) return full;
		}

		return null;
	}

	/// <summary>
	/// A web-streamed texture's file on disk is the start of it (its smaller mips); the engine keeps the start of the whole
	/// file it has downloaded so far beside it (<c>.resident</c>), finer mips and all: that, when it holds more.
	/// </summary>
	static string MostOf( string file )
	{
		if ( !file.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) return file;
		var resident = new FileInfo( file + ".resident" );
		return resident.Exists && resident.Length > new FileInfo( file ).Length ? file + ".resident" : file;
	}

	/// <summary>A compiled resource's bytes; throws if it isn't anywhere.</summary>
	public byte[] Read( string path ) => TryRead( path ) ?? throw new FileNotFoundException( $"No compiled {path} under {string.Join( ", ", roots.Concat( packages.Select( x => x.ToString() ) ) )}" );

	Resources.VpkFile[] packages = [];

	/// <summary>
	/// Also search a VPK (a compiled map's), after the folders. Files in folders win, as the engine's search path puts
	/// loose files first.
	/// </summary>
	public void AddPackage( Resources.VpkFile package ) => Append( ref packages, package, gate );

	/// <summary>The VPKs searched after the folders.</summary>
	public IReadOnlyList<Resources.VpkFile> Packages => packages;

	/// <summary>A compiled resource's bytes from the folders or packages (<c>_c</c> appended unless it's there), or null.</summary>
	public byte[] TryRead( string path )
	{
		if ( Find( path ) is { } file ) return File.ReadAllBytes( file );
		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return null;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.Read( path ) is { } data ) return data;
		}

		return null;
	}

	/// <summary>
	/// The first <paramref name="most"/> bytes of a compiled resource (all of it when it's shorter) from the folders or
	/// packages, as <see cref="TryRead"/> finds it, or null.
	/// </summary>
	public byte[] TryReadPrefix( string path, long most )
	{
		if ( Find( path ) is { } file )
		{
			using var stream = new FileStream( file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan );
			var data = new byte[(int)Math.Min( stream.Length, Math.Max( most, 0 ) )];
			stream.ReadExactly( data );
			return data;
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return null;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.ReadPrefix( path, most ) is { } data ) return data;
		}

		return null;
	}

	/// <summary>
	/// As <see cref="TryReadPrefix"/>, into a <see cref="ContentBuffers"/> piece of the bytes read (give it back with
	/// <see cref="ContentBuffers.Return"/>), or none: for streaming reads, which mustn't make garbage.
	/// <see cref="long.MaxValue"/> reads the whole file.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most )
	{
		string found = null;
		return TryReadPrefixPooled( path, most, ref found );
	}

	/// <summary>
	/// Open a file to read it while others may replace it: the engine's downloader publishes a web texture's <c>.resident</c>
	/// by deleting and renaming over the one a stream is reading, which a handle shared only for reading stops on Windows.
	/// </summary>
	internal static Microsoft.Win32.SafeHandles.SafeFileHandle OpenShared( string file ) =>
		File.OpenHandle( file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan );

	/// <summary>
	/// As <see cref="TryReadPrefixPooled(string, long)"/>, from <paramref name="found"/> when it's set and still there (where
	/// this path was found before), else from where it's found now, which it's set to (null for a package's). Something read
	/// again and again (a streamed texture's mips) finds its file once: finding it makes a path for each folder looked in.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most, ref string found ) => TryReadPrefixPooled( path, most, ref found, out _ );

	/// <summary>
	/// As <see cref="TryReadPrefixPooled(string, long, ref string)"/>, with the length of the file read as it was opened
	/// (-1 for a package's, or none): what was there when it was read, whatever the file holds by the time this returns.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most, ref string found, out long fileLength )
	{
		fileLength = -1;
		if ( found is null || !File.Exists( found ) ) found = Find( path );
		if ( found is { } file )
		{
			using var handle = OpenShared( file );
			fileLength = RandomAccess.GetLength( handle );
			var length = (int)Math.Min( fileLength, Math.Max( most, 0 ) );
			var data = ContentBuffers.Rent( length );
			try
			{
				var span = data.Span;
				for ( int read = 0; read < length; )
				{
					var got = RandomAccess.Read( handle, span[read..], read );
					if ( got <= 0 ) throw new EndOfStreamException( $"{file} ended while it was read" );
					read += got;
				}
			}
			catch
			{
				ContentBuffers.Return( data );
				throw;
			}

			return data;
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return default;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.ReadPrefixPooled( path, most ) is { IsNull: false } data ) return data;
		}

		return default;
	}
}
