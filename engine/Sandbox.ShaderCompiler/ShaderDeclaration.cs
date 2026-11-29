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

	internal MaterialDeclaration( string name, IReadOnlyList<string> interfaces, int line )
	{
		Name = name;
		Interfaces = interfaces;
		Line = line;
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

	/// <summary><c>[ClipDistances( n )]</c>: how many clip distances a vertex-stage surface writes, 0 without one.</summary>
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

	ShaderDeclaration( string text )
	{
		Text = text ?? "";
		Code = Uncommented( Text );

		var materials = new List<MaterialDeclaration>();
		foreach ( Match m in MaterialStruct().Matches( Code ) )
		{
			var interfaces = m.Groups["bases"].Success
				? m.Groups["bases"].Value.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
				: [];
			materials.Add( new MaterialDeclaration( m.Groups["name"].Value, interfaces, LineAt( Code, m.Index ) ) );
		}

		Materials = materials;
		Entries = [.. EntryPoint().Matches( Code ).Select( m => (m.Groups["stage"].Value, m.Groups["name"].Value) )];
		VaryingsType = VaryingsAlias().Match( Code ) is { Success: true } alias ? alias.Groups["type"].Value : null;
		CombinerDefines = Defines( CombinerAttribute() );
		LightingDefines = Defines( LightingAttribute() );
		ClipDistances = ClipDistancesAttribute().Match( Code ) is { Success: true } clip ? int.Parse( clip.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture ) : 0;

		Kind = PassInclude().IsMatch( Code ) ? ShaderModuleKind.Pass
			: RawEntry().IsMatch( Code ) ? ShaderModuleKind.Raw
			: materials.Count > 0 ? ShaderModuleKind.Surface
			: ShaderModuleKind.None;
	}

	/// <summary>Read <paramref name="text"/>'s declarations.</summary>
	public static ShaderDeclaration Parse( string text ) => new( text );

	/// <summary>
	/// <paramref name="text"/>'s kind (<see cref="Kind"/>) without reading the rest. A VFX <c>.shader</c>'s text is
	/// <see cref="ShaderModuleKind.None"/> until converted (<see cref="ShaderFormat.ModuleText"/>).
	/// </summary>
	public static ShaderModuleKind KindOf( string text ) => Parse( text ).Kind;

	List<(string, string)> Defines( Regex attribute )
	{
		var defines = new List<(string, string)>();
		foreach ( Match m in attribute.Matches( Code ) )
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
	/// <paramref name="text"/> with every <c>//</c> and <c>/* */</c> comment blanked to spaces (newlines kept) and string
	/// literals kept as written, so a comment can't declare anything and a <c>//</c> in a string isn't a comment.
	/// </summary>
	internal static string Uncommented( string text )
	{
		if ( text.IndexOf( '/' ) < 0 ) return text;
		var chars = text.ToCharArray();
		for ( int i = 0; i < chars.Length; i++ )
		{
			var c = chars[i];
			if ( c == '"' )
			{
				for ( i++; i < chars.Length && chars[i] != '"' && chars[i] != '\n'; i++ )
				{
					if ( chars[i] == '\\' ) i++;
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

		return new string( chars );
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
