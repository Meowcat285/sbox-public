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
	public async Task<OfflineResult> CompileOfflineAsync( string source, string output = null, Action<string> log = null )
	{
		source = Path.GetFullPath( source );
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

		var kind = ShaderDeclaration.KindOf( text );
		if ( kind == ShaderModuleKind.None ) return OfflineResult.Skipped;
		var pass = kind == ShaderModuleKind.Pass;
		var raw = kind == ShaderModuleKind.Raw;

		var paths = Paths( source );
		// A compiler that tells checked from unchecked (Unvalidated set) says which made it: an unchecked compile, or one from
		// before this was recorded, isn't a checked one, and a checked run compiles it again. One that never sets it (the
		// engine's own shaders, always checked) keeps the identity it always had
		var checking = Unvalidated is null ? "" : Unvalidated( source ) ? "|unchecked" : "|checked";
		// A text the compiler read differently before comments and strings stopped counting keeps no compile from then
		var identity = $"{CompileCache.Identity( slangDirectory )}|{(pass ? "pass" : raw ? "raw" : "surface")}{checking}{ShaderDeclaration.CacheSalt( text )}";
		if ( SlangOutput.At( output ) is { } existing && existing.Current( identity, text, paths ) ) return OfflineResult.UpToDate;

		var entries = new ConcurrentDictionary<string, byte[]>( StringComparer.Ordinal );
		var read = new ConcurrentDictionary<(string, string), bool>();
		var failed = 0;
		var collector = new Action<string, byte[], List<(string Name, string Hash)>>( ( key, bytes, dependencies ) =>
		{
			entries[key] = bytes;
			foreach ( var dependency in dependencies ) read[dependency] = true;
		} );

		// One collector per compiler: an offline compile runs one source at a time per compiler
		var offline = new SlangCompiler( slangDirectory, engineFolders ) { CacheFolder = CacheFolder, UseOffline = false, Warning = Warning, Unvalidated = Unvalidated };
		offline.saved = collector;
		var jobs = new List<Task>();
		var module = pass ? PassModule.Read( source, searchPaths ) : null;
		if ( pass )
		{
			foreach ( var stage in Enum.GetValues<StageKind>() )
			{
				if ( !module.Has( stage ) ) continue;
				foreach ( var values in Combinations( module.Combos( stage ) ) )
				{
					// A mode sets its own S_MODE_ combo, one at a time; then what the rules allow and has an entry point
					if ( OtherModes( module.Combos( stage ), values ) || !module.Allows( stage, values ) || !module.Has( stage, values ) ) continue;
					jobs.Add( Report( offline.CompilePassAsync( module, stage, values, CompilePriority.Background() ), $"{Path.GetFileName( source )} {stage} {string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) )}" ) );
				}
			}
		}
		else
		{
			jobs.Add( Report( raw ? offline.CompileRawAsync( source, CompilePriority.Background() ) : offline.CompileSurfaceAsync( source, CompilePriority.Background() ), Path.GetFileName( source ) ) );
		}

		await Task.WhenAll( jobs ).ConfigureAwait( false );
		if ( entries.IsEmpty ) return OfflineResult.Failed;

		SlangOutput.Write( output, identity, text, failed == 0, read.Keys, entries, module?.Declarations(), EmbeddedSources( source, text, paths, read.Keys.Select( k => k.Item1 ) ) );
		return failed > 0 ? OfflineResult.Failed : OfflineResult.Compiled;

		async Task Report<T>( Task<T> job, string what )
		{
			try
			{
				await job.ConfigureAwait( false );
			}
			catch ( ShaderCompileException e )
			{
				System.Threading.Interlocked.Increment( ref failed );
				log?.Invoke( $"{what}: {e.Errors}" );
			}
		}
	}

	/// <summary>
	/// What an offline compile embeds (<see cref="SlangOutput.Sources"/>): the module's text, then each file of its package that
	/// its compiles read, so the compiled file alone can be compiled again (<see cref="SlangOutput.SourceOf"/>). A file is the
	/// package's by where it is, not by the name the compile found it under (<see cref="PackageName"/>). Files the engine ships
	/// (its folders') aren't: the install has them.
	/// </summary>
	List<(string Name, string Text)> EmbeddedSources( string source, string text, DependencyPaths paths, IEnumerable<string> read )
	{
		var self = Path.GetFileName( source );
		var sources = new List<(string Name, string Text)> { (self, text) };
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { self };
		foreach ( var name in read.Distinct( StringComparer.Ordinal ).Order( StringComparer.Ordinal ) )
		{
			if ( paths.Resolve( name ) is not { } file || !File.Exists( file ) || PackageName( source, name, file ) is not { } embedded || !names.Add( embedded ) ) continue;
			sources.Add( (embedded, File.ReadAllText( file )) );
		}

		return sources;
	}

	/// <summary>
	/// The name the module at <paramref name="source"/> embeds a file it read under (<paramref name="name"/>, at <paramref name="file"/>),
	/// or null when it isn't the package's: one beside the module or below it by its path from there (<c>&lt;m&gt;/</c>, or a
	/// content root's name for the module's own folder, as an editor that searches the project's assets gives it), and another
	/// of the content root the module is in by its path from the search folder that found it, where the module's folder finds
	/// it first when the embedded source compiles. Never the engine's.
	/// </summary>
	internal string PackageName( string source, string name, string file )
	{
		if ( name.StartsWith( "<m>/", StringComparison.Ordinal ) ) return name[4..];
		file = Path.GetFullPath( file );
		if ( engineFolders.Exists( f => DependencyPaths.Under( file, f ) is not null ) || DependencyPaths.Under( file, legacyFolder ) is not null ) return null;
		if ( DependencyPaths.Under( file, Path.GetDirectoryName( Path.GetFullPath( source ) ) ) is { } local ) return local;

		var end = name.IndexOf( ">/", StringComparison.Ordinal );
		var owned = ContentRoots.Any( r => DependencyPaths.Under( source, r ) is not null && DependencyPaths.Under( file, r ) is not null );
		return owned && end > 0 ? name[(end + 2)..] : null;
	}

	/// <summary>
	/// The combinations of a pass module's combos that <see cref="CompileOfflineAsync"/> compiles for a stage: one mode at a
	/// time, what the rules allow, with an entry point.
	/// </summary>
	public static IEnumerable<Dictionary<string, int>> OfflineCombinations( PassModule module, StageKind stage ) =>
		module.Has( stage ) ? Combinations( module.Combos( stage ) ).Where( v => !OtherModes( module.Combos( stage ), v ) && module.Allows( stage, v ) && module.Has( stage, v ) ) : [];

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
