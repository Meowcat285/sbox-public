using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>What a Slang <c>.shader</c> module is, by what it declares.</summary>
public enum ShaderModuleKind
{
	/// <summary>None of the below: a module others import, or not shader source the compiler takes.</summary>
	None,

	/// <summary>A <c>[Material]</c> struct implementing the surface interfaces: the engine owns the entry points.</summary>
	Surface,

	/// <summary><c>[shader( ... )]</c> entry points of its own (<c>MainVs</c>, <c>MainPs</c>), and at most one <c>[Material]</c> struct.</summary>
	Raw,

	/// <summary>A pass or standalone module: it includes <c>sbox/pass.slangh</c>.</summary>
	Pass,
}

/// <summary>
/// The hooks a surface's struct takes over from the engine, as its interfaces say (<see cref="MaterialDeclaration.Hooks"/>).
/// The interfaces that combine two hooks (<c>IInterpolatedVertexSurface</c>, <c>IInterpolatedLayeredSurface</c>, ...) set
/// each hook they stand for.
/// </summary>
[Flags]
public enum SurfaceHooks
{
	/// <summary>Only <c>Evaluate</c>: the engine's vertex stage, lighting and passes (<c>ISurface</c>).</summary>
	None = 0,

	/// <summary>Its own interpolants, made in the vertex stage (<c>IInterpolatedSurface</c> and the interfaces that include it).</summary>
	Interpolated = 1 << 0,

	/// <summary>Moves vertices before the engine's vertex stage uses them (<c>IVertexSurface</c>, <c>IInterpolatedVertexSurface</c>).</summary>
	Displaces = 1 << 1,

	/// <summary>Lights itself, per light (<c>ILitSurface</c>).</summary>
	Lit = 1 << 2,

	/// <summary>Lights itself by the sun alone (<c>ISunLitSurface</c>).</summary>
	SunLit = 1 << 3,

	/// <summary>Composites over the engine's lighting (<c>ICompositeSurface</c>).</summary>
	Composite = 1 << 4,

	/// <summary>Takes over the final combiner (<c>ICombinerSurface</c> and the layered and interpolated forms).</summary>
	Combiner = 1 << 5,

	/// <summary>Lights layers of its own (<c>ILayeredSurface</c>, <c>IInterpolatedLayeredSurface</c>).</summary>
	Layered = 1 << 6,

	/// <summary>Owns its vertex stage and places its vertices (<c>IVertexStageSurface</c>): no skinned or GPU-driven passes.</summary>
	VertexStage = 1 << 7,

	/// <summary>Shades itself whole (<c>IShadedSurface</c>, <c>IShadedVertexStageSurface</c>).</summary>
	Shaded = 1 << 8,

	/// <summary>A shadow of its own: a dithered depth pass (<c>IShadowSurface</c>).</summary>
	Shadow = 1 << 9,
}

/// <summary>A <c>[Material]</c> struct as declared: its name, the interfaces it names, and the hooks they stand for.</summary>
public sealed class MaterialDeclaration
{
	/// <summary>The struct's name.</summary>
	public string Name { get; }

	/// <summary>The interfaces after its colon, as written.</summary>
	public IReadOnlyList<string> Interfaces { get; }

	/// <summary>The hooks its surface interfaces stand for.</summary>
	public SurfaceHooks Hooks { get; }

	/// <summary>Whether it names one of the surface interfaces at all.</summary>
	public bool IsSurface { get; }

	/// <summary>The line its <c>[Material]</c> attribute is on, from 1.</summary>
	public int Line { get; }

	/// <summary>Where its head (<c>[Material] ... struct Name : ... {</c>) starts in the text; <see cref="HeadLength"/> runs to its opening brace.</summary>
	internal int HeadIndex { get; }

	/// <summary>How long its head is, its opening brace included.</summary>
	internal int HeadLength { get; }

	internal MaterialDeclaration( string name, IReadOnlyList<string> interfaces, int line, int headIndex = 0, int headLength = 0 )
	{
		Name = name;
		Interfaces = interfaces;
		Line = line;
		HeadIndex = headIndex;
		HeadLength = headLength;
		foreach ( var i in interfaces )
		{
			if ( !InterfaceHooks.TryGetValue( i, out var hooks ) ) continue;
			IsSurface = true;
			Hooks |= hooks;
		}
	}

	/// <summary>Whether it names the interface <paramref name="name"/>.</summary>
	public bool Implements( string name ) => Interfaces.Contains( name );

	/// <summary>Whether it takes every hook in <paramref name="hooks"/>.</summary>
	public bool Has( SurfaceHooks hooks ) => (Hooks & hooks) == hooks;

	/// <summary>The surface interfaces and the hooks each stands for.</summary>
	public static readonly IReadOnlyDictionary<string, SurfaceHooks> InterfaceHooks = new Dictionary<string, SurfaceHooks>( StringComparer.Ordinal )
	{
		["ISurface"] = SurfaceHooks.None,
		["IInterpolatedSurface"] = SurfaceHooks.Interpolated,
		["IVertexSurface"] = SurfaceHooks.Displaces,
		["IInterpolatedVertexSurface"] = SurfaceHooks.Displaces | SurfaceHooks.Interpolated,
		["ILitSurface"] = SurfaceHooks.Lit,
		["ISunLitSurface"] = SurfaceHooks.SunLit,
		["ICompositeSurface"] = SurfaceHooks.Composite,
		["ICombinerSurface"] = SurfaceHooks.Combiner,
		["IInterpolatedCombinerSurface"] = SurfaceHooks.Combiner | SurfaceHooks.Interpolated,
		["ILayeredSurface"] = SurfaceHooks.Layered | SurfaceHooks.Combiner,
		["IInterpolatedLayeredSurface"] = SurfaceHooks.Layered | SurfaceHooks.Combiner | SurfaceHooks.Interpolated,
		["IVertexStageSurface"] = SurfaceHooks.VertexStage,
		["IShadedSurface"] = SurfaceHooks.Shaded,
		["IShadedVertexStageSurface"] = SurfaceHooks.Shaded,
		["IShadowSurface"] = SurfaceHooks.Shadow,
	};

	/// <summary>
	/// Throws, for the module at <paramref name="path"/>, when the struct is no surface or its interfaces combine hooks the
	/// passes can't make together.
	/// </summary>
	public void Validate( string path )
	{
		var stage = Implements( "IVertexStageSurface" );
		var stageShaded = Implements( "IShadedVertexStageSurface" );
		var interpolatedDisplaces = Implements( "IInterpolatedVertexSurface" );
		var interpolatedLayered = Implements( "IInterpolatedLayeredSurface" );
		var interpolatedCombiner = interpolatedLayered || Implements( "IInterpolatedCombinerSurface" );
		var displaces = Has( SurfaceHooks.Displaces );
		var interpolated = Has( SurfaceHooks.Interpolated );
		var lit = Has( SurfaceHooks.Lit );
		var sunLit = Has( SurfaceHooks.SunLit );
		var composite = Has( SurfaceHooks.Composite );
		var combiner = Has( SurfaceHooks.Combiner );
		var layered = Has( SurfaceHooks.Layered );
		var shaded = Has( SurfaceHooks.Shaded );
		var shadow = Has( SurfaceHooks.Shadow );

		if ( !IsSurface || ((Hooks & ~SurfaceHooks.Shadow) == SurfaceHooks.None && !Implements( "ISurface" )) )
			throw new ShaderCompileException( path, $"{Name} is a [Material] struct but implements none of ISurface, IInterpolatedSurface, IVertexSurface, ILitSurface, ISunLitSurface, ICompositeSurface, ICombinerSurface, IInterpolatedCombinerSurface, ILayeredSurface, IInterpolatedLayeredSurface, IVertexStageSurface, IShadedSurface or IShadedVertexStageSurface" );
		if ( stageShaded && !stage )
			throw new ShaderCompileException( path, $"{Name}: an IShadedVertexStageSurface is also an IVertexStageSurface, for its vertex stage" );
		if ( stage && Implements( "IShadedSurface" ) )
			throw new ShaderCompileException( path, $"{Name}: a surface that owns its vertex stage shades itself as an IShadedVertexStageSurface, not an IShadedSurface" );
		if ( (stage || shaded) && (displaces || lit || interpolated || sunLit || composite || combiner) )
			throw new ShaderCompileException( path, $"{Name}: an IVertexStageSurface or IShadedSurface can't also be an IVertexSurface, IInterpolatedSurface, ILitSurface, ISunLitSurface, ICompositeSurface or a combiner surface" );
		if ( shadow && stage )
			throw new ShaderCompileException( path, $"{Name}: an IShadowSurface can't own its vertex stage (IVertexStageSurface) yet" );
		if ( interpolatedLayered && !Implements( "IInterpolatedSurface" ) && !interpolatedDisplaces )
			throw new ShaderCompileException( path, $"{Name}: an IInterpolatedLayeredSurface is also an IInterpolatedSurface or IInterpolatedVertexSurface, for its vertex stage" );
		if ( layered && interpolated && !interpolatedLayered )
			throw new ShaderCompileException( path, $"{Name}: an ILayeredSurface can't also be an IInterpolatedSurface (it's an IInterpolatedLayeredSurface)" );
		if ( combiner && (lit || sunLit || composite || (interpolated && !interpolatedCombiner)) )
			throw new ShaderCompileException( path, $"{Name}: an ICombinerSurface can't also be an ILitSurface, ISunLitSurface, ICompositeSurface or IInterpolatedSurface yet (an IInterpolatedCombinerSurface is both)" );
		if ( interpolated && ((displaces && !interpolatedDisplaces) || lit || sunLit || composite) )
			throw new ShaderCompileException( path, $"{Name}: an IInterpolatedSurface can't also be an IVertexSurface (it displaces as an IInterpolatedVertexSurface), ILitSurface, ISunLitSurface or ICompositeSurface yet" );
		if ( lit && sunLit )
			throw new ShaderCompileException( path, $"{Name}: a surface is an ILitSurface (every light) or an ISunLitSurface (the sun alone), not both" );
		if ( composite && (lit || sunLit) )
			throw new ShaderCompileException( path, $"{Name}: an ICompositeSurface can't also be an ILitSurface or ISunLitSurface yet" );
	}
}

/// <summary>
/// A Slang module's declarations, read once from its text: what kind of module it is, its <c>[Material]</c> structs and the
/// hooks they take, its raw entry points, the struct attributes the compiler acts on (<c>[Combiner]</c>, <c>[Lighting]</c>,
/// <c>[ClipDistances]</c>), its <c>Varyings</c> alias, and the text Slang compiles for it (<see cref="Source"/>). The
/// compiler, the editor's shader discovery and the typed classes' descriptions all read a module through this, so they
/// agree on what the author wrote. Comments don't count: a comment naming <c>sbox/pass.slangh</c> or <c>[Material]</c>
/// declares nothing.
/// </summary>
public sealed partial class ShaderDeclaration
{
	/// <summary>The text as written.</summary>
	public string Text { get; }

	/// <summary>What kind of module it is.</summary>
	public ShaderModuleKind Kind { get; }

	/// <summary>Its <c>[Material]</c> structs, in order.</summary>
	public IReadOnlyList<MaterialDeclaration> Materials { get; }

	/// <summary>Its one <c>[Material]</c> struct, or null with none or several.</summary>
	public MaterialDeclaration Material => Materials.Count == 1 ? Materials[0] : null;

	/// <summary>Its <c>[shader( "stage" )]</c> entry points, as (stage, name).</summary>
	public IReadOnlyList<(string Stage, string Name)> Entries { get; }

	/// <summary>Its <c>typealias Varyings = X;</c>: the struct an <c>IVertexStageSurface</c> passes on; null without one.</summary>
	public string VaryingsType { get; }

	/// <summary>
	/// <c>[Combiner( "A, B = C" )]</c>: the final combiner's compile-time features a combiner surface lights with, each a
	/// define before the engine's includes (a name alone is 1).
	/// </summary>
	public IReadOnlyList<(string Name, string Value)> CombinerDefines { get; }

	/// <summary><c>[Lighting( "A, B = C" )]</c>: defines before the engine's includes for its lighting (<c>S_DIFFUSE_TWO_SIDED</c>).</summary>
	public IReadOnlyList<(string Name, string Value)> LightingDefines { get; }

	/// <summary>
	/// <c>[ClipDistances( n )]</c>: how many clip distances a vertex-stage surface writes, 0 without one; -1 for a count that
	/// isn't a number an <c>int</c> holds, which the compile reports.
	/// </summary>
	public int ClipDistances { get; }

	/// <summary>Whether it declares a <c>[Material]</c> struct (a surface's, or a raw module's parameters).</summary>
	public bool HasMaterial => Materials.Count > 0;

	string source;

	/// <summary>
	/// The text Slang compiles: the <c>[Material]</c> structs' fields rewritten (<see cref="MaterialSource"/>), lines kept.
	/// Made on first use.
	/// </summary>
	public string Source => source ??= MaterialSource.Rewrite( this );

	/// <summary>The text with its comments blanked to spaces (newlines kept), so positions and lines match <see cref="Text"/>.</summary>
	internal string Code { get; }

	/// <summary><see cref="Code"/> with string literals' contents blanked too (quotes kept): where declarations can be.</summary>
	internal string Bare { get; }

	/// <summary>
	/// Whether the attributes, entry points and Varyings alias the compiler acts on read differently with comments and
	/// strings counted, as the compiler before this type read them (a commented <c>[Lighting( ... )]</c> was a define): its
	/// compiles from then are stale (<see cref="CacheSalt(string)"/>). Worked out on first use.
	/// </summary>
	public bool ReadDifferentlyBefore => readDifferently ??= ReadsDifferentlyRaw();

	bool? readDifferently;

	/// <summary>Where the <c>[Material]</c> structs' attribute lists are: from the end of what precedes each to its name.</summary>
	readonly List<(int Start, int End)> attributeLists = new();

	ShaderDeclaration( string text )
	{
		Text = text ?? "";
		(Code, Bare) = Masked( Text );

		var materials = new List<MaterialDeclaration>();
		foreach ( Match m in MaterialStruct().Matches( Bare ) )
		{
			var interfaces = m.Groups["bases"].Success
				? m.Groups["bases"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
				: [];
			materials.Add( new MaterialDeclaration( m.Groups["name"].Value, interfaces, LineAt( Bare, m.Index ), m.Index, m.Length ) );

			// Its attributes: any list before the struct back to the end of the declaration before it, [Material]'s own included
			var start = m.Index;
			while ( start > 0 && Bare[start - 1] is not (';' or '}' or '{') ) start--;
			attributeLists.Add( (start, m.Groups["name"].Index) );
		}

		Materials = materials;
		Entries = [.. Declared( EntryPoint(), false ).Select( m => (m.Groups["stage"].Value, m.Groups["name"].Value) )];
		VaryingsType = VaryingsAlias().Match( Bare ) is { Success: true } alias ? alias.Groups["type"].Value : null;
		CombinerDefines = Defines( Declared( CombinerAttribute(), true ) );
		LightingDefines = Defines( Declared( LightingAttribute(), true ) );
		ClipDistances = Count( Declared( ClipDistancesAttribute(), true ).FirstOrDefault() );

		Kind = PassInclude().IsMatch( Code ) ? ShaderModuleKind.Pass
			: RawEntry().IsMatch( Bare ) ? ShaderModuleKind.Raw
			: materials.Count > 0 ? ShaderModuleKind.Surface
			: ShaderModuleKind.None;
	}

	/// <summary>A <c>[ClipDistances( n )]</c> match's count: 0 without one, -1 when it isn't an <c>int</c>.</summary>
	static int Count( Match clip ) => clip is null ? 0
		: int.TryParse( clip.Groups["count"].Value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var count ) ? count : -1;

	/// <summary>
	/// The matches of <paramref name="pattern"/> in <see cref="Code"/> that start outside string literals and, for an
	/// <paramref name="attribute"/>, as an attribute of a <c>[Material]</c> struct: in one of its attribute lists, not inside
	/// another attribute's arguments (<see cref="InAttributeList"/>). What a string or a call can't fake.
	/// </summary>
	List<Match> Declared( Regex pattern, bool attribute )
	{
		var declared = new List<Match>();
		foreach ( Match m in pattern.Matches( Code ) )
		{
			if ( Bare[m.Index] != Code[m.Index] ) continue;
			if ( attribute && !InAttributeList( m.Index ) ) continue;
			declared.Add( m );
		}

		return declared;
	}

	/// <summary>
	/// Whether <paramref name="index"/> starts an attribute of a <c>[Material]</c> struct: in its attribute lists, inside
	/// brackets but no parentheses (<c>[Material, ClipDistances( 3 )]</c>, not <c>[Default( max( 0, ClipDistances( 3 ) ) )]</c>),
	/// after <c>[</c> or <c>,</c>.
	/// </summary>
	bool InAttributeList( int index )
	{
		foreach ( var (start, end) in attributeLists )
		{
			if ( index < start || index >= end ) continue;
			int brackets = 0, parentheses = 0;
			for ( int i = start; i < index; i++ )
			{
				switch ( Bare[i] )
				{
					case '[': brackets++; break;
					case ']': brackets--; break;
					case '(': parentheses++; break;
					case ')': parentheses--; break;
				}
			}

			var before = index - 1;
			while ( before >= start && char.IsWhiteSpace( Bare[before] ) ) before--;
			return brackets > 0 && parentheses == 0 && before >= start && Bare[before] is '[' or ',';
		}

		return false;
	}

	/// <summary>
	/// Whether the attributes, entry points and Varyings alias read differently from the whole text, as the compiler before
	/// this type read them (regexes over comments and strings too).
	/// </summary>
	bool ReadsDifferentlyRaw()
	{
		var entries = EntryPoint().Matches( Text ).Select( e => (e.Groups["stage"].Value, e.Groups["name"].Value) );
		var varyings = VaryingsAlias().Match( Text ) is { Success: true } a ? a.Groups["type"].Value : null;
		return Count( ClipDistancesAttribute().Match( Text ) is { Success: true } m ? m : null ) != ClipDistances || varyings != VaryingsType || !entries.SequenceEqual( Entries )
			|| !Defines( CombinerAttribute().Matches( Text ) ).SequenceEqual( CombinerDefines ) || !Defines( LightingAttribute().Matches( Text ) ).SequenceEqual( LightingDefines );
	}

	/// <summary>
	/// What the caches add to a compile's identity for <paramref name="text"/>: nothing, unless it reads differently than it
	/// did before comments and strings stopped counting (<see cref="ReadDifferentlyBefore"/>), so a compile from then isn't
	/// taken as current. Every other text keeps the key it had.
	/// </summary>
	public static string CacheSalt( string text ) =>
		text is not null && SaltWords.Any( w => text.Contains( w, StringComparison.Ordinal ) ) && Parse( text ).ReadDifferentlyBefore ? "|declared" : "";

	/// <summary><see cref="CacheSalt(string)"/> of a text read already, so it isn't parsed again.</summary>
	public static string CacheSalt( ShaderDeclaration declaration ) =>
		SaltWords.Any( w => declaration.Text.Contains( w, StringComparison.Ordinal ) ) && declaration.ReadDifferentlyBefore ? "|declared" : "";

	/// <summary>What a text must name for its reading to have changed: one of the attributes, an entry point or the alias.</summary>
	static readonly string[] SaltWords = ["Combiner", "Lighting", "ClipDistances", "Varyings", "shader"];

	/// <summary>Read <paramref name="text"/>'s declarations.</summary>
	public static ShaderDeclaration Parse( string text ) => new( text );

	/// <summary>
	/// <paramref name="text"/>'s kind (<see cref="Kind"/>) without reading the rest. A VFX <c>.shader</c>'s text is
	/// <see cref="ShaderModuleKind.None"/> until converted (<see cref="ShaderFormat.ModuleText"/>).
	/// </summary>
	public static ShaderModuleKind KindOf( string text ) => Parse( text ).Kind;

	static List<(string, string)> Defines( IEnumerable<Match> matches )
	{
		var defines = new List<(string, string)>();
		foreach ( Match m in matches )
		{
			foreach ( var entry in m.Groups["defines"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
			{
				var parts = entry.Split( '=', 2, StringSplitOptions.TrimEntries );
				defines.Add( (parts[0], parts.Length > 1 ? parts[1] : "1") );
			}
		}

		return defines;
	}

	static int LineAt( string text, int index )
	{
		var line = 1;
		for ( int i = 0; i < index; i++ )
		{
			if ( text[i] == '\n' ) line++;
		}

		return line;
	}

	/// <summary>
	/// <paramref name="text"/> with every <c>//</c> and <c>/* */</c> comment blanked to spaces (newlines kept), as
	/// <c>Code</c>; and the same with string literals' contents blanked too, as <c>Bare</c>. A <c>//</c> in a string isn't a
	/// comment. Positions and lines match the text's; with neither, both are the text itself.
	/// </summary>
	internal static (string Code, string Bare) Masked( string text )
	{
		if ( text.IndexOf( '/' ) < 0 && text.IndexOf( '"' ) < 0 ) return (text, text);
		var chars = text.ToCharArray();
		var strings = new List<int>();
		for ( int i = 0; i < chars.Length; i++ )
		{
			var c = chars[i];
			if ( c == '"' )
			{
				for ( i++; i < chars.Length && chars[i] != '"' && chars[i] != '\n'; i++ )
				{
					strings.Add( i );
					if ( chars[i] == '\\' && i + 1 < chars.Length && chars[i + 1] != '\n' ) strings.Add( ++i );
				}

				continue;
			}

			if ( c != '/' || i + 1 >= chars.Length ) continue;
			if ( chars[i + 1] == '/' )
			{
				for ( ; i < chars.Length && chars[i] != '\n'; i++ )
				{
					if ( chars[i] != '\r' ) chars[i] = ' ';
				}
			}
			else if ( chars[i + 1] == '*' )
			{
				chars[i] = chars[i + 1] = ' ';
				for ( i += 2; i < chars.Length; i++ )
				{
					if ( chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/' )
					{
						chars[i] = chars[i + 1] = ' ';
						i++;
						break;
					}

					if ( chars[i] != '\n' && chars[i] != '\r' ) chars[i] = ' ';
				}
			}
		}

		var code = new string( chars );
		if ( strings.Count == 0 ) return (code, code);
		foreach ( var at in strings )
		{
			if ( chars[at] != '\r' ) chars[at] = ' ';
		}

		return (code, new string( chars ));
	}

	/// <summary>A <c>[Material]</c> struct's head, up to its opening brace: its name and the interfaces after its colon.</summary>
	[GeneratedRegex( @"\[\s*Material\s*(?:,[^\]]*)?\][^{;]*?\bstruct\s+(?<name>\w+)\s*(?::\s*(?<bases>[^{]*))?\{" )]
	internal static partial Regex MaterialStruct();

	[GeneratedRegex( @"^[ \t]*#[ \t]*include[ \t]*[""<](?:[^"">\r\n]*/)?sbox/pass\.slangh[>""]", RegexOptions.Multiline )]
	private static partial Regex PassInclude();

	[GeneratedRegex( @"\[\s*shader\s*\(" )]
	private static partial Regex RawEntry();

	[GeneratedRegex( @"\[\s*shader\s*\(\s*""(?<stage>\w+)""\s*\)\s*\][^(]*?\b(?<name>\w+)\s*\(" )]
	private static partial Regex EntryPoint();

	[GeneratedRegex( @"\btypealias\s+Varyings\s*=\s*(?<type>[\w.]+)\s*;" )]
	private static partial Regex VaryingsAlias();

	[GeneratedRegex( @"\bCombiner\s*\(\s*""(?<defines>[^""]*)""\s*\)" )]
	private static partial Regex CombinerAttribute();

	[GeneratedRegex( @"\bLighting\s*\(\s*""(?<defines>[^""]*)""\s*\)" )]
	private static partial Regex LightingAttribute();

	[GeneratedRegex( @"\bClipDistances\s*\(\s*(?<count>-?\d+)\s*\)" )]
	private static partial Regex ClipDistancesAttribute();
}
