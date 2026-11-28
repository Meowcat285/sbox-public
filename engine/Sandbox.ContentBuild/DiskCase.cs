using System.Collections.Concurrent;

namespace Sandbox.ContentBuild;

/// <summary>
/// Output keys are resource names, which are lowercase, and outputs are published beside their sources, whose folders
/// keep the case they were made with. Where the disk is case-sensitive (Linux), a key's folders are spelled as the disk
/// spells them, so <c>SmartTrousers/materials/x.vmat_c</c> goes beside <c>SmartTrousers/Materials/x.vmat</c> rather than
/// into a second, lowercase <c>smarttrousers</c> tree that later lookups would find first.
/// </summary>
static class DiskCase
{
	static readonly bool CaseSensitive = OperatingSystem.IsLinux();

	// Folder -> its subfolders by name, any case. Listed once each: sources don't move during a build, and a folder
	// made since (only ever spelled as a key spells it) resolves to that spelling anyway.
	static readonly ConcurrentDictionary<string, Dictionary<string, string>> listings = new( StringComparer.Ordinal );

	/// <summary><paramref name="path"/> (under <paramref name="root"/>, which is spelled as on disk) with each existing folder spelled as on disk.</summary>
	public static string Respell( string root, string path )
	{
		if ( !CaseSensitive || path.Length <= root.Length ) return path;

		var parts = path[root.Length..].Split( Path.DirectorySeparatorChar );
		var current = root.TrimEnd( Path.DirectorySeparatorChar );

		// Every part but the file name: those are the folders that get made
		for ( var i = 0; i < parts.Length - 1; i++ )
		{
			if ( parts[i].Length == 0 ) continue;
			var exact = Path.Combine( current, parts[i] );
			if ( !Directory.Exists( exact ) && Listing( current ).TryGetValue( parts[i], out var real ) ) parts[i] = real;
			current = Path.Combine( current, parts[i] );
		}

		return Path.Combine( root, string.Join( Path.DirectorySeparatorChar, parts ) );
	}

	static Dictionary<string, string> Listing( string folder ) => listings.GetOrAdd( folder, static f =>
	{
		var names = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		try
		{
			foreach ( var dir in Directory.EnumerateDirectories( f ) ) names.TryAdd( Path.GetFileName( dir ), Path.GetFileName( dir ) );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }

		return names;
	} );
}
