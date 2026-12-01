using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace Sandbox.ShaderCompiler;

/// <summary>What <see cref="SlangCompiler.CompileOfflineAsync"/> did with a source.</summary>
public enum OfflineResult
{
	/// <summary>Its offline compile was made from this source and compiler already: nothing to do.</summary>
	UpToDate,

	/// <summary>Compiled and written.</summary>
	Compiled,

	/// <summary>Not a module this compiles (a library module, a <c>.slangh</c>-style include).</summary>
	Skipped,

	/// <summary>Some of it didn't compile; what did is written, the rest compiles in game.</summary>
	Failed,
}

public sealed partial class SlangCompiler
{
	/// <summary>
	/// Compile the Slang <c>.shader</c> at <paramref name="source"/> offline, into its <see cref="SlangOutput"/> (<paramref name="output"/>,
	/// <c>name.shader_c</c> beside it unless given): a surface's or raw module's every pass and layout, or every stage of a pass
	/// module with every combination of its combos' values that its rules allow and that has an entry point, as vfx compiles
	/// a <c>.shader</c>. Nothing is compiled when the output was made from this source and compiler and every file it read is
	/// unchanged. <see cref="CacheFolder"/> is used for what's already compiled. Errors go to <paramref name="log"/>.
	/// </summary>
	/// <remarks>
	/// With <paramref name="vertexDefines"/>, a pass module's vertex stages are also made with each of them set to 1 (as a
	/// device without wave operations in vertex shaders asks for them: <c>BOREALIS_NO_VERTEX_WAVES</c>), so such a device
	/// reads them too instead of compiling at run time.
	/// </remarks>
	public async Task<OfflineResult> CompileOfflineAsync( string source, string output = null, Action<string> log = null, IReadOnlyList<string> vertexDefines = null )
	{
		vertexDefines ??= [];
		// As it's spelled on disk: the sources it embeds are named from it, and the asset system's lowercase path named them
		// apart from the project scan's, so the two rewrote each other's compiled file on every launch
		source = OnDiskCasing( Path.GetFullPath( source ) );
		output ??= SlangOutput.PathOf( source );
		// A VFX .shader compiles as the module it converts to; one the converter refuses fails with its reason
		string text;
		try
		{
			text = ShaderFormat.ModuleText( source, File.ReadAllText( source ) );
		}
		catch ( ShaderCompileException e )
		{
			log?.Invoke( $"{Path.GetFileName( source )}: {e.Errors}" );
			return OfflineResult.Failed;
		}

		// Read once: its kind and the salt of its identity
		var declaration = ShaderDeclaration.Parse( text );
		var kind = declaration.Kind;
		if ( kind == ShaderModuleKind.None ) return OfflineResult.Skipped;
		var pass = kind == ShaderModuleKind.Pass;
		var raw = kind == ShaderModuleKind.Raw;

		var paths = Paths( source );
		// A checked compile says so: one made unchecked, or before this was recorded, isn't a checked one, and a checked run
		// compiles it again (and reads no cached stage: its key doesn't say whether the check ran). An unchecked one keeps the
		// identity offline compiles always had, and takes any of them: the check changes no code
		var validates = Validates( source );
		var vertexVariants = vertexDefines.Count == 0 ? "" : $"|vertex {string.Join( ',', vertexDefines )}";
		// A text the compiler read differently before comments and strings stopped counting keeps no compile from then
		// A surface's offline compile names which passes it holds (SurfaceStages): one made before a change to them is compiled
		// again by build-shaders and the editor, while its entries (keyed by the compiler's identity alone) still serve players
		// A pass module's says how its stages were found (PassStages): one made before is compiled again once, while one made
		// since is current without reading the module, its stages' files among what it read
		string Identity( string checking ) => $"{CompileCache.Identity( slangDirectory )}|{(pass ? PassStages : raw ? "raw" : SurfaceStages)}{checking}{vertexVariants}{ShaderDeclaration.CacheSalt( declaration )}";
		var identity = Identity( validates ? "|checked" : "" );
		string[] accepted = validates ? [identity] : [identity, Identity( "|checked" ), Identity( "|unchecked" )];
		if ( SlangOutput.At( output ) is { } existing && accepted.Any( a => existing.Current( a, text, paths ) ) )
		{
			// Current, but it may embed less than the package's files it read (made before they were embedded by where they
			// are): its compiles stand, its source is written again whole
			// The names first, from the files it read, which Current just found unchanged: their texts are read only to reseal
			if ( existing.EmbedsNames( EmbeddedNames( source, paths, existing.DependencyNames ) ) ) return OfflineResult.UpToDate;
			existing.Reseal( output, text, EmbeddedSources( source, text, paths, existing.DependencyNames ) );
			return OfflineResult.Compiled;
		}

		var entries = new ConcurrentDictionary<string, byte[]>( StringComparer.Ordinal );
		var read = new ConcurrentDictionary<(string, string), bool>();
		var failed = 0;
		var collector = new Action<string, byte[], List<(string Name, string Hash)>>( ( key, bytes, dependencies ) =>
		{
			entries[key] = bytes;
			foreach ( var dependency in dependencies ) read[dependency] = true;
		} );

		// One collector per compiler: an offline compile runs one source at a time per compiler
		// A checked one takes no cached stage (made unchecked, its key doesn't say), so the check runs and what it finds is told
		// A surface's compiles are kept apart by SurfaceStages: an entry an earlier engine made with other passes (same compiler,
		// same key) isn't put into an archive stamped with these. Entries' keys are the compiler's alone, so players' reads of
		// shipped archives are as they were
		var cache = CacheFolder is null || pass || raw ? CacheFolder : Path.Combine( CacheFolder, SurfaceStages.Replace( ';', '-' ).Replace( ' ', '-' ) );
		var offline = new SlangCompiler( slangDirectory, engineFolders ) { CacheFolder = cache, UseOffline = false, Warning = Warning, ValidateUniformity = ValidateUniformity, Unvalidated = Unvalidated, ReadsCache = !validates };
		offline.saved = collector;
		var jobs = new List<Task>();
		var module = pass ? PassModule.Read( source, searchPaths ) : null;
		if ( pass )
		{
			foreach ( var stage in Enum.GetValues<StageKind>() )
			{
				if ( !module.MayHave( stage ) ) continue;
				foreach ( var values in Combinations( module.Combos( stage ) ) )
				{
					// A mode sets its own S_MODE_ combo, one at a time; then what the rules allow and has an entry point
					if ( OtherModes( module.Combos( stage ), values ) || !module.Allows( stage, values ) || !module.Has( stage, values ) ) continue;
					// A GPU-driven form made from embedded source that doesn't compile leaves its draws classic: the module still compiles
					var optional = values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 && EmbeddedGpuDriven.Generates( module.Text );
					jobs.Add( Report( offline.CompilePassAsync( module, stage, values, CompilePriority.Background() ), $"{Path.GetFileName( source )} {stage} {string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) )}", optional ) );
					if ( stage != StageKind.Vertex ) continue;
					foreach ( var define in vertexDefines )
					{
						var with = new Dictionary<string, int>( values ) { [define] = 1 };
						jobs.Add( Report( offline.CompilePassAsync( module, stage, with, CompilePriority.Background() ), $"{Path.GetFileName( source )} {stage} {string.Join( ' ', with.Select( v => $"{v.Key}={v.Value}" ) )}", optional ) );
					}
				}

				// Its generic form (PassModule.Generic), a draw's stand-in while its own variant or pipeline is made: once for every
				// value of the combos it reads at run time, as a draw asks for it. One that doesn't compile leaves those draws
				// skipped meanwhile, as before: the module still compiles
				if ( module.Generic( stage ) is not { } form ) continue;
				var asked = new HashSet<string>( StringComparer.Ordinal );
				foreach ( var values in OfflineCombinations( module, stage ) )
				{
					if ( values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 ) continue;
					var generic = values.Where( v => !form.Runtime.Contains( v.Key ) ).ToDictionary( v => v.Key, v => v.Value, StringComparer.Ordinal );
					if ( !asked.Add( string.Join( ';', generic.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) ) ) ) continue;
					foreach ( var with in stage == StageKind.Vertex ? vertexDefines.Select( d => new Dictionary<string, int>( generic ) { [d] = 1 } ).Prepend( generic ) : [generic] )
						jobs.Add( Report( offline.CompilePassAsync( form.Module, stage, with, CompilePriority.Background() ), $"{Path.GetFileName( source )} {stage} generic {string.Join( ' ', with.Select( v => $"{v.Key}={v.Value}" ) )}", optional: true ) );
				}
			}
		}
		else
		{
			jobs.Add( Report( raw ? offline.CompileRawAsync( source, CompilePriority.Background() ) : offline.CompileSurfaceAsync( source, CompilePriority.Background() ), Path.GetFileName( source ) ) );
		}

		await Task.WhenAll( jobs ).ConfigureAwait( false );
		if ( entries.IsEmpty ) return OfflineResult.Failed;

		// The files that decide which stages it has, whether a compile read them or not (a header whose only entry is under an
		// #if no combination takes yet): an edit to one makes it out of date
		if ( module is not null )
		{
			foreach ( var file in module.StageSources() )
			{
				if ( paths.Name( file ) is { } name ) read[(name, PassCache.FileHash( file ))] = true;
			}
		}

		SlangOutput.Write( output, identity, text, failed == 0, read.Keys, entries, module?.Declarations(), EmbeddedSources( source, text, paths, read.Keys.Select( k => k.Item1 ) ) );
		return failed > 0 ? OfflineResult.Failed : OfflineResult.Compiled;

		async Task Report<T>( Task<T> job, string what, bool optional = false )
		{
			try
			{
				await job.ConfigureAwait( false );
			}
			catch ( ShaderCompileException e )
			{
				if ( !optional ) System.Threading.Interlocked.Increment( ref failed );
				log?.Invoke( $"{what}: {e.Errors}" );
			}
		}
	}

	/// <summary>
	/// <paramref name="path"/> with each part spelled as it is on disk, as far as it exists; as given past that. Only where the
	/// file system ignores case (<see cref="CaseInsensitiveFiles"/>): where it doesn't, a path that exists is spelled as on disk
	/// already. Each folder's names are listed once while its time stays (<see cref="DiskName"/>), not a listing per part of every path.
	/// </summary>
	internal static string OnDiskCasing( string path )
	{
		if ( !CaseInsensitiveFiles ) return path;
		var root = Path.GetPathRoot( path );
		if ( string.IsNullOrEmpty( root ) ) return path;
		var resolved = root;
		foreach ( var part in path[root.Length..].Split( Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries ) )
			resolved = Path.Combine( resolved, DiskName( resolved, part ) ?? part );

		return resolved;
	}

	/// <summary>
	/// Whether the platform's file systems usually ignore case in names (Windows, macOS). Each folder is still asked
	/// (<see cref="FolderIgnoresCase"/>): a case-sensitive volume there keeps its names as given.
	/// </summary>
	internal static bool CaseInsensitiveFiles { get; set; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

	/// <summary>
	/// Whether a folder ignores case: one of its names spelled in another case is found, and isn't an entry of its own.
	/// A folder whose names have no case to change is taken to ignore it (there's nothing to spell otherwise). Tests set it.
	/// </summary>
	internal static Func<string, IReadOnlyList<string>, bool> FolderIgnoresCase { get; set; } = ( folder, names ) =>
	{
		foreach ( var name in names )
		{
			var other = name.ToUpperInvariant() != name ? name.ToUpperInvariant() : name.ToLowerInvariant();
			if ( other == name ) continue;
			return !names.Contains( other, StringComparer.Ordinal ) && Path.Exists( Path.Combine( folder, other ) );
		}

		return true;
	};

	// Each folder's entries as of its time (a rename, even of case alone, changes it), by name whatever its case: every
	// spelling there, and whether the folder ignores case
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Time, bool IgnoresCase, Dictionary<string, List<string>> Names)> diskNames = new( StringComparer.Ordinal );

	/// <summary>How many folders <see cref="OnDiskCasing"/> has listed, for tests.</summary>
	internal static int DiskNameListings;

	/// <summary>
	/// <paramref name="name"/> as it's spelled in <paramref name="folder"/>, or null to keep it as given: when it's there as
	/// given, when it isn't there, when the folder doesn't ignore case, or when more than one name differs from it in case
	/// alone (a case-sensitive volume's siblings). The folder is listed again when its time moves.
	/// </summary>
	static string DiskName( string folder, string name )
	{
		if ( !Directory.Exists( folder ) ) return null;
		var time = Directory.GetLastWriteTimeUtc( folder );
		if ( !diskNames.TryGetValue( folder, out var known ) || known.Time != time )
		{
			System.Threading.Interlocked.Increment( ref DiskNameListings );
			var entries = Directory.EnumerateFileSystemEntries( folder ).Select( Path.GetFileName ).ToList();
			var names = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
			foreach ( var entry in entries )
			{
				if ( !names.TryGetValue( entry, out var spellings ) ) names[entry] = spellings = [];
				spellings.Add( entry );
			}

			diskNames[folder] = known = (time, FolderIgnoresCase( folder, entries ), names);
		}

		if ( !known.IgnoresCase || !known.Names.TryGetValue( name, out var found ) || found.Contains( name, StringComparer.Ordinal ) ) return null;
		return found.Count == 1 ? found[0] : null;
	}

	/// <summary>
	/// The kind a surface's offline compile is made as, with the passes it holds: raised with any change to which passes a
	/// surface compiles (2: no translucent colour passes where no material of it can draw translucent).
	/// </summary>
	const string SurfaceStages = "surface;stages 2";

	/// <summary>
	/// What an offline compile embeds (<see cref="SlangOutput.Sources"/>): the module's text, then every file of its package that
	/// its compiles read, so the compiled file alone can be compiled again (<see cref="SlangOutput.SourceOf"/>). Each is named
	/// by its path from the package's root (<see cref="PackageRoot"/>), the module first, so written out they keep the tree
	/// they were in: an include beside it, below it, above it or through the package's content folders finds the same file
	/// (<see cref="PackageFolders"/>). A file is the package's by where it is, not by the name the compile found it under.
	/// Files the engine ships (its folders') aren't: the install has them.
	/// </summary>
	internal List<(string Name, string Text)> EmbeddedSources( string source, string text, DependencyPaths paths, IEnumerable<string> read )
	{
		var names = EmbeddedNames( source, paths, read );
		var sources = new List<(string Name, string Text)>( names.Count ) { (names[0].Name, text) };
		foreach ( var (name, file) in names.Skip( 1 ) )
		{
			System.Threading.Interlocked.Increment( ref embeddedReads );
			sources.Add( (name, File.ReadAllText( file )) );
		}

		return sources;
	}

	/// <summary>Files <see cref="EmbeddedSources"/> read for their text, for tests of what an up-to-date check reads.</summary>
	internal static int EmbeddedReads => System.Threading.Volatile.Read( ref embeddedReads );
	static int embeddedReads;

	/// <summary>What <see cref="EmbeddedSources"/> embeds, by name and file, without reading any: the module first (its file null).</summary>
	List<(string Name, string File)> EmbeddedNames( string source, DependencyPaths paths, IEnumerable<string> read )
	{
		var root = PackageRoot( source );
		var list = new List<(string Name, string File)> { (DependencyPaths.Under( source, root ), null) };
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { list[0].Name };
		foreach ( var name in read.Distinct( StringComparer.Ordinal ).Order( StringComparer.Ordinal ) )
		{
			if ( paths.Resolve( name ) is not { } resolved ) continue;
			var file = Path.GetFullPath( resolved );
			if ( engineFolders.Exists( f => DependencyPaths.Under( file, f ) is not null ) || DependencyPaths.Under( file, legacyFolder ) is not null ) continue;
			if ( DependencyPaths.Under( file, root ) is not { } embedded || !names.Add( embedded ) || !File.Exists( file ) ) continue;
			list.Add( (embedded, file) );
		}

		return list;
	}

	/// <summary>
	/// The root of the package the module at <paramref name="source"/> is in: the folder it was written out to from a compiled
	/// file (<see cref="SlangOutput.ExtractedRootOf"/>), else the innermost content root holding it (a project's assets), or,
	/// outside every one, its own folder.
	/// </summary>
	static string PackageRoot( string source ) =>
		SlangOutput.ExtractedRootOf( source ) ?? ContentRoots.Where( r => !string.IsNullOrEmpty( r ) && DependencyPaths.Under( source, r ) is not null ).Select( r => Path.GetFullPath( r ).TrimEnd( '\\', '/' ) ).OrderByDescending( r => r.Length ).FirstOrDefault()
		?? Path.GetDirectoryName( source );

	/// <summary>
	/// The combinations of a pass module's combos that <see cref="CompileOfflineAsync"/> compiles for a stage: one mode at a
	/// time, what the rules allow, with an entry point.
	/// </summary>
	public static IEnumerable<Dictionary<string, int>> OfflineCombinations( PassModule module, StageKind stage ) =>
		module.MayHave( stage ) ? Combinations( module.Combos( stage ) ).Where( v => !OtherModes( module.Combos( stage ), v ) && module.Allows( stage, v ) && module.Has( stage, v ) ) : [];

	/// <summary>
	/// The kind a pass module's offline compile records in its identity: how its stages were found. <c>pass</c> before stages
	/// only combinations between the combo extremes have were found, <c>pass+stages</c> while only vertex and pixel ones were
	/// and the files deciding them weren't recorded, <c>pass+stages2</c> before their generic forms were compiled too; each of
	/// those is compiled again once.
	/// </summary>
	internal const string PassStages = "pass+stages2+generic1";

	/// <summary>Whether more than one mode's combo (<c>S_MODE_*</c>) is set: no mode draws with two.</summary>
	internal static bool OtherModes( IReadOnlyList<PassCombo> combos, Dictionary<string, int> values ) =>
		combos.Count( c => c.Feature is null && c.Name.StartsWith( "S_MODE_", StringComparison.Ordinal ) && values[c.Name] != c.Min ) > 1;

	/// <summary>Every combination of the combos' values, the first combo changing fastest.</summary>
	static IEnumerable<Dictionary<string, int>> Combinations( IReadOnlyList<PassCombo> combos )
	{
		var values = combos.ToDictionary( c => c.Name, c => c.Min );
		while ( true )
		{
			yield return new Dictionary<string, int>( values );
			var i = 0;
			for ( ; i < combos.Count; i++ )
			{
				var combo = combos[i];
				if ( values[combo.Name] < combo.Max )
				{
					values[combo.Name]++;
					break;
				}

				values[combo.Name] = combo.Min;
			}

			if ( i == combos.Count ) yield break;
		}
	}
}
