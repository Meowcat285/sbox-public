using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// What a package shader's embedded source needs to compile against today's engine includes as it compiled against the
/// older engine's that built it (<see cref="PassConverter.FromEmbedded"/>). Packages can't be edited, so each program's
/// text is adjusted here, and <c>sbox/embedded.slangh</c> and <c>sbox/embedded_end.slangh</c> (in the legacy include set,
/// <see cref="LegacyShaders"/>) declare what the engine has since dropped. See docs/managed/pass-modules.md, "Shaders an older engine compiled".
/// </summary>
public static partial class EmbeddedCompatibility
{
	/// <summary>
	/// The engine's cbuffers a package's text may declare a copy of (its own lighting or view code, written to bind them by
	/// name as an older engine did), with the include that declares them today. The view's five environment blocks are one
	/// cbuffer now, ViewEnvironment, with each member's name kept.
	/// </summary>
	static readonly Dictionary<string, string> EngineCbuffers = new( StringComparer.Ordinal )
	{
		["PerViewConstantBuffer_t"] = "common.fxc",
		["PerViewConstantBufferVR_t"] = "common/ViewEnvironment.hlsl",
		["ViewLightingConfigV2"] = "common/ViewEnvironment.hlsl",
		["DirectionalLightCB"] = "common/ViewEnvironment.hlsl",
		["ClusteredLightingConstants"] = "common/ViewEnvironment.hlsl",
		["FogConstants"] = "common/ViewEnvironment.hlsl",
	};

	/// <summary>
	/// The samplers sbox/samplers.slangh declares (in place of common_samplers.fxc), which every module has (pass.slangh
	/// includes system.fxc, which includes it). Packages from before it was included everywhere declare some of them themselves.
	/// </summary>
	public static readonly string[] EngineSamplers =
	[
		"g_sDefault", "g_sAniso", "g_sBilinearClamp", "g_sBilinearWrap", "g_sBilinearMirror", "g_sTrilinearWrap", "g_sTrilinearClamp",
		"g_sTrilinearMirror", "g_sTrilinearBorder", "g_sPointBorder", "g_sPointClamp", "g_sPointWrap", "g_sPointMirror",
	];

	/// <summary>
	/// Includes a package's text keeps that no package ships (a library's file its author had, or the package's own file left
	/// out of it), by path, with the stand-in in <c>sbox/standins</c> for each: what the package reads from it, doing
	/// nothing. Without one the shader compiles nowhere. A package or library that does ship the file keeps its own
	/// (<see cref="Apply(string, Func{string, bool})"/>).
	/// </summary>
	static readonly Dictionary<string, string> StandIns = new( StringComparer.OrdinalIgnoreCase )
	{
		["environmentsystems/shaders/tonemap_exempt.hlsl"] = "tonemap_exempt.slangh",
		["materials/shaders/void_infection.hlsl"] = "void_infection.slangh",
	};

	/// <summary>
	/// One program's text adjusted to compile against today's includes. <paramref name="found"/> says whether an include is
	/// there to read (in the package's content or the engine's); an include known not to ship (<see cref="StandIns"/>) is its
	/// stand-in only when it isn't, with a <see cref="PassConverter.NotePrefix"/> note saying so. Without
	/// <paramref name="found"/>, none is there.
	/// </summary>
	public static string Apply( string body, Func<string, bool> found = null )
	{
		body = EngineCbuffersOnce( body );
		body = PreprocessorBooleans( body );

		// An include no package ships is its stand-in, unless this one ships it
		body = IncludeLine().Replace( body, m =>
		{
			var path = m.Groups["path"].Value.Replace( '\\', '/' );
			if ( !StandIns.TryGetValue( path, out var standIn ) || found?.Invoke( path ) == true ) return m.Value;
			return $"{PassConverter.NotePrefix}{path} isn't there: a stand-in that reads as it does and does nothing (sbox/standins/{standIn})\n{m.Groups["lead"].Value}#include \"sbox/standins/{standIn}\"";
		} );

		// common.fxc's descriptor sets, which a package's own copy of an older system header declares too (vfx's parser takes
		// each once): the engine's include declares them, where the package did
		body = DescriptorSetDeclaration().Replace( body, m => $"#include \"common.fxc\" // {m.Groups["name"].Value}, declared by the engine" );

		// A sampler the engine declares for every module is declared once, by the engine
		body = SamplerDeclaration().Replace( body, m => Array.IndexOf( EngineSamplers, m.Groups["name"].Value ) >= 0 ? $"// {m.Groups["name"].Value}: declared by the engine" : m.Value );

		// A texture attribute names a texture for the tools (thumbnails, light baking), which read it from the compiled file;
		// today's pixel includes declare the common ones themselves, so a package's own copy is left to the file
		body = TextureAttributeLine().Replace( body, m => $"/* {m.Groups["name"].Value}: the compiled file's */" );

		// HLSL's class is a struct (vfx compiled it with DXC); Slang's is a reference type, which nothing GPU takes. Today's
		// engine structs were classes once, and packages derive from them (class ShadingModelX : ShadingModelStandard).
		body = ClassKeyword().Replace( body, "struct" );

		// A greater-than before a C cast (x < (int)a || y > (int)b) reads to Slang as the close of generic arguments the
		// less-than opened, applied to the cast's parenthesis; a zero added first leaves the comparison as HLSL read it
		body = GreaterThanCast().Replace( body, "> 0 + (${type})" );

		// Today's pixel input has the face's side as face in every pixel shader, as any material can be two-sided: a member of
		// the shader's own for it beside the include is that one (two would be two members of one name, or two front-face
		// inputs), and older engines' bIsFrontFace is too. A shader that reads its own turns its back faces' normals itself,
		// so the engine's (Material::Init, ShadingModelStandard::Shade) leave them alone
		var turnsFaces = false;
		body = PixelInputStruct().Replace( body, s => OwnFrontFace().Replace( s.Value, d =>
		{
			turnsFaces = true;
			return d.Groups["name"].Value == "face" ? "" : $"#define {d.Groups["name"].Value} face";
		} ) );

		if ( FrontFaceUse().IsMatch( body ) && !FrontFaceDeclaration().IsMatch( body ) )
		{
			body = PixelInputInclude().Replace( body, m => m.Value + FrontFaceMember, 1 );
			turnsFaces = true;
		}

		if ( turnsFaces ) body = "#define SBOX_TURNS_BACK_FACES\n" + body;

		// A feature given a combo's name (#define S_TRANSMISSIVE F_TRANSMISSIVE) that no program has as a combo: vfx's #if read
		// the undefined name as 0, so the code it guards was never in the compiled file. Today's includes read some of those
		// names in code (lighting's S_TRANSMISSIVE), where an undefined one doesn't compile: it's 0 there too
		body = FeatureAsCombo().Replace( body, m => $"{m.Groups["lead"].Value}#ifndef {m.Groups["feature"].Value}\n{m.Groups["lead"].Value}#define {m.Groups["feature"].Value} 0 // no program's combo: 0, as vfx's #if read it\n{m.Groups["lead"].Value}#endif\n{m.Value}" );

		// The view's lights buffer before it was BinnedLightBufferV2 (cs2water's own light loop)
		if ( BinnedLightBufferUse().IsMatch( body ) && !BinnedLightBufferDeclaration().IsMatch( body ) ) body = "#define BinnedLightBuffer BinnedLightBufferV2\n" + body;

		// The view's light lists before the cluster lists were merged (RUN IT AGAIN's own light loop): the lights are the merged
		// buffers' first section, laid out as those were, so a buffer bound by the older name binds the merged one
		body = ClusterLightListAttribute().Replace( body, m => $"Attribute( \"ClusterItem{m.Groups["list"].Value}\" )" );

		// terrain/TerrainClipmap.hlsl's one mesh of rings around the camera, before the clipmap was instanced blocks: the mesh
		// the engine draws now is a block per instance, so the vertex input takes the instance and the call places the vertex
		// in its block (sbox/embedded_end.slangh)
		if ( TerrainSingleMeshCall().IsMatch( body ) && !TerrainSingleMeshDeclaration().IsMatch( body ) && VertexInputStruct().IsMatch( body ) )
		{
			body = VertexInputStruct().Replace( body, m => m.Value + "\n\tuint EmbeddedInstanceId : SV_InstanceID < Semantic( InstanceTransformUv ); >;", 1 );
			body = TerrainSingleMeshCall().Replace( body, m => $"Terrain_ClipmapSingleMesh( {m.Groups["input"].Value}.EmbeddedInstanceId, {m.Groups["input"].Value}." );
		}

		// Older engines' common/pixel.hlsl included Material.CommonInputs.hlsl unless the shader defined CUSTOM_MATERIAL_INPUTS,
		// so a shader of then reads its textures, tint and sampler without including it; today's doesn't: it goes in before each
		// (its include guard keeps one)
		if ( UsesCommonInputs( body ) ) body = PixelInclude().Replace( body, m => $"{m.Groups["lead"].Value}#include \"common/utils/Material.CommonInputs.hlsl\" // common/pixel.hlsl's once\n{m.Value}" );

		var end = new StringBuilder();
		end.Append( '\n' );
		if ( PcfDiscUse().IsMatch( body ) && !PcfDiscDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_PCF_DISCS\n" );
		if ( TextureFilteringUse().IsMatch( body ) && !TextureFilteringDeclaration().IsMatch( body ) && !body.Contains( "Material.CommonInputs.hlsl", StringComparison.OrdinalIgnoreCase ) )
			end.Append( "#define SBOX_EMBEDDED_TEXTURE_FILTERING\n" );
		if ( ExtraDataFromInput().Match( body ) is { Success: true } extra && Regex.IsMatch( body, $@"\b(?:VS_INPUT|VertexInput)\s+{extra.Groups["arg"].Value}\b" ) )
			end.Append( "#define SBOX_EMBEDDED_EXTRA_DATA_FROM_INPUT\n" );
		if ( !body.Contains( "g_nMorphTextureAtlasWidth", StringComparison.Ordinal ) ) end.Append( "#define SBOX_EMBEDDED_MORPH_ATLAS_WIDTH\n" );
		if ( InvProjectPositionUse().IsMatch( body ) && !InvProjectPositionDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_INV_PROJECT_POSITION\n" );
		if ( MaterialFromSamples().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_MATERIAL_FROM_SAMPLES\n" );
		if ( DynamicLightUse().IsMatch( body ) && !DynamicLightDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_DYNAMIC_LIGHT\n" );
		if ( ShadowFrustaUse().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_LIGHT_SHADOW_FRUSTA\n" );
		if ( InstancingMatrixUse().IsMatch( body ) && !InstancingMatrixDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_INSTANCING_MATRIX\n" );
		if ( body.Contains( ".EmbeddedInstanceId, ", StringComparison.Ordinal ) ) end.Append( "#define SBOX_EMBEDDED_TERRAIN_SINGLE_MESH\n" );
		end.Append( "#include \"sbox/embedded_end.slangh\"\n" );
		return body + end;
	}

	/// <summary>
	/// vfx compiled with DXC, whose preprocessor reads <c>true</c> and <c>false</c> in a condition as 1 and 0; Slang's reads them
	/// as undefined names, so 0 (RUN IT AGAIN's <c>#define WORLD true</c> guards its AO markup). They become 1 and 0 in each
	/// <c>#if</c> and <c>#elif</c>, and in a define of one of them that a condition tests.
	/// </summary>
	static string PreprocessorBooleans( string body )
	{
		var conditions = ConditionLine().Matches( body );
		if ( conditions.Count == 0 ) return body;

		body = ConditionLine().Replace( body, m => BooleanWord().Replace( m.Value, b => b.Value == "true" ? "1" : "0" ) );
		return BooleanDefine().Replace( body, m =>
		{
			var name = m.Groups["name"].Value;
			if ( !conditions.Any( c => Regex.IsMatch( c.Value, $@"\b{name}\b" ) ) ) return m.Value;
			return m.Groups["lead"].Value + (m.Groups["value"].Value == "true" ? "1" : "0");
		} );
	}

	[GeneratedRegex( @"(?<=^|\n)[ \t]*#[ \t]*(?:el)?if\b[^\n]*" )]
	private static partial Regex ConditionLine();

	[GeneratedRegex( @"\b(?:true|false)\b" )]
	private static partial Regex BooleanWord();

	// An object-like define whose whole value is true or false, on its own line
	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*#[ \t]*define[ \t]+(?<name>\w+)[ \t]+)(?<value>true|false)(?=[ \t]*(?:\r?\n|$))" )]
	private static partial Regex BooleanDefine();

	/// <summary>Material.CommonInputs.hlsl's declarations, which older engines' common/pixel.hlsl made for every shader.</summary>
	static readonly string[] CommonInputs = ["g_tColor", "g_tNormal", "g_tRma", "g_flTintColor"];

	/// <summary>
	/// Whether the text reads one of <see cref="CommonInputs"/> it doesn't declare, through common/pixel.hlsl without
	/// Material.CommonInputs.hlsl or CUSTOM_MATERIAL_INPUTS.
	/// </summary>
	static bool UsesCommonInputs( string body )
	{
		if ( !PixelInclude().IsMatch( body ) || body.Contains( "Material.CommonInputs.hlsl", StringComparison.OrdinalIgnoreCase ) || body.Contains( "CUSTOM_MATERIAL_INPUTS", StringComparison.Ordinal ) ) return false;
		return CommonInputs.Any( name => Regex.IsMatch( body, $@"\b{name}\b" ) && !Regex.IsMatch( body, $@"\b(?:Texture2D|float[34])\s+{name}\b|\bCreateTexture2D\w*\(\s*{name}\s*\)" ) );
	}

	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*include[ \t]+""common/pixel\.hlsl""" )]
	private static partial Regex PixelInclude();

	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*include[ \t]+""(?<path>[^""\n]+)""" )]
	private static partial Regex IncludeLine();

	/// <summary>
	/// The package's copies of the engine's cbuffers replaced by the engine's include, so each member is declared once and
	/// binds where the engine fills it. The preprocessor lines inside a copy (its <c>#define</c> shorthands) stay.
	/// </summary>
	static string EngineCbuffersOnce( string body )
	{
		var text = new StringBuilder( body.Length );
		var at = 0;
		foreach ( Match m in CbufferStart().Matches( body ) )
		{
			if ( m.Index < at || !EngineCbuffers.TryGetValue( m.Groups["name"].Value, out var include ) ) continue;
			var open = m.Index + m.Length - 1;
			var close = Close( body, open );
			if ( close < 0 ) continue;

			var after = close + 1;
			while ( after < body.Length && body[after] is ' ' or '\t' ) after++;
			if ( after < body.Length && body[after] == ';' ) after++;

			text.Append( body, at, m.Index - at );
			text.Append( "#include \"" ).Append( include ).Append( "\" // " ).Append( m.Groups["name"].Value ).Append( ", declared by the engine\n" );
			foreach ( var line in body[(open + 1)..close].Split( '\n' ) )
			{
				if ( line.TrimStart().StartsWith( '#' ) ) text.Append( line.TrimEnd( '\r' ) ).Append( '\n' );
			}

			at = after;
		}

		text.Append( body, at, body.Length - at );
		return text.ToString();
	}

	/// <summary>The brace closing the one at <paramref name="open"/>, past comments; -1 when there's none.</summary>
	static int Close( string text, int open )
	{
		var depth = 0;
		for ( int i = open; i < text.Length; i++ )
		{
			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				i = text.IndexOf( '\n', i );
				if ( i < 0 ) return -1;
				continue;
			}

			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				i = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				if ( i < 0 ) return -1;
				i++;
				continue;
			}

			if ( text[i] == '{' ) depth++;
			else if ( text[i] == '}' && --depth == 0 ) return i;
		}

		return -1;
	}

	[GeneratedRegex( @"(?<=^|\n)[ \t]*cbuffer[ \t]+(?<name>\w+)[^{;\n]*\s*\{" )]
	private static partial Regex CbufferStart();

	// A file-scope declaration of one of common.fxc's descriptor sets on its own line
	[GeneratedRegex( @"(?<=^|\n)[ \t]*ExternalDescriptorSet[ \t]+(?<name>g_globalLateBoundBindlessSet|g_viewSet)[ \t]+Slot[ \t]+\d+[ \t]*;" )]
	private static partial Regex DescriptorSetDeclaration();

	// A file-scope sampler declaration on its own line, with its annotations (which hold semicolons)
	[GeneratedRegex( @"(?<=^|\n)[ \t]*SamplerState[ \t]+(?<name>\w+)\s*(?:<[^>]*>)?\s*;" )]
	private static partial Regex SamplerDeclaration();

	[GeneratedRegex( @"(?<!\benum\s+)\bclass(?=\s+\w+\s*[:{\n])" )]
	private static partial Regex ClassKeyword();

	// A comparison's > (not ->, >>, >= or the close of a template's arguments before a name) and a C cast to a scalar
	[GeneratedRegex( @"(?<=[\w\)\]]\s*)(?<![-=<>])>(?![>=])\s*\(\s*(?<type>int|uint|float|half)\s*\)" )]
	private static partial Regex GreaterThanCast();

	[GeneratedRegex( @"\bPCFDiscSamples(?:5|12|29)\b" )]
	private static partial Regex PcfDiscUse();

	[GeneratedRegex( @"\bfloat2\s+PCFDiscSamples(?:5|12|29)\s*\[" )]
	private static partial Regex PcfDiscDeclaration();

	const string FrontFaceMember = "#if ( PROGRAM == VFX_PROGRAM_PS )\n#define bIsFrontFace face\n#endif\n";

	// A pixel input struct built on the engine's (no braces inside it), and a front-face member a shader declared in it
	[GeneratedRegex( @"\bstruct\s+PixelInput\s*\{[^{}]*?#include\s+""common/pixelinput\.hlsl""[^{}]*\}" )]
	private static partial Regex PixelInputStruct();

	[GeneratedRegex( @"\bbool\s+(?<name>\w+)\s*:\s*SV_IsFrontFace\s*;" )]
	private static partial Regex OwnFrontFace();

	[GeneratedRegex( @"\.\s*bIsFrontFace\b" )]
	private static partial Regex FrontFaceUse();

	[GeneratedRegex( @"(?:\bbool\s+|#define\s+)bIsFrontFace\b" )]
	private static partial Regex FrontFaceDeclaration();

	[GeneratedRegex( @"\bstruct\s+PixelInput\s*\{[^}]*?#include\s+""common/pixelinput\.hlsl""[^\n]*\n" )]
	private static partial Regex PixelInputInclude();

	// GetExtraPerInstanceShaderData called with a variable (an older engine took the vertex input) rather than a member
	[GeneratedRegex( @"\bGetExtraPerInstanceShaderData\(\s*(?<arg>\w+)\s*\)" )]
	private static partial Regex ExtraDataFromInput();

	[GeneratedRegex( @"\bInvProjectPosition\s*\(" )]
	private static partial Regex InvProjectPositionUse();

	[GeneratedRegex( @"\bfloat3\s+InvProjectPosition\s*\(" )]
	private static partial Regex InvProjectPositionDeclaration();

	// Material::From given its samples (an older engine's overload), not only the pixel input
	[GeneratedRegex( @"\bMaterial::From\s*\(\s*\w+\s*," )]
	private static partial Regex MaterialFromSamples();

	[GeneratedRegex( @"\bTextureAttribute\(\s*(?<name>\w+)\s*,[^;\n]*\)\s*;" )]
	private static partial Regex TextureAttributeLine();

	/// <summary>Light's lookups by their older name, DynamicLight.</summary>
	[GeneratedRegex( @"\bDynamicLight\s*::" )]
	private static partial Regex DynamicLightUse();

	[GeneratedRegex( @"\b(?:struct|class|typedef|typealias)\s+(?:\w+\s+)?DynamicLight\b" )]
	private static partial Regex DynamicLightDeclaration();

	// A combo's name defined as a feature's, on its own line
	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*define[ \t]+S_\w+[ \t]+(?<feature>F_\w+)[ \t]*(?=\r?\n)" )]
	private static partial Regex FeatureAsCombo();

	[GeneratedRegex( @"\bBinnedLightBuffer\b" )]
	private static partial Regex BinnedLightBufferUse();

	[GeneratedRegex( @"\bStructuredBuffer\s*<[^>]*>\s*BinnedLightBuffer\b|#define\s+BinnedLightBuffer\b" )]
	private static partial Regex BinnedLightBufferDeclaration();

	[GeneratedRegex( @"\bAttribute\s*\(\s*""ClusterLight(?<list>Counts|Indices)""\s*\)" )]
	private static partial Regex ClusterLightListAttribute();

	/// <summary>An older BinnedLight's shadow frusta, each light with its own.</summary>
	[GeneratedRegex( @"\.\s*NumShadowFrusta\s*\(" )]
	private static partial Regex ShadowFrustaUse();

	// instancing.fxc's object-to-world matrix given the vertex input, before the instance's transform was read by index
	[GeneratedRegex( @"\bCalculateInstancingObjectToWorldMatrix\(\s*\w+\s*\)" )]
	private static partial Regex InstancingMatrixUse();

	[GeneratedRegex( @"\bfloat3x4\s+CalculateInstancingObjectToWorldMatrix\s*\(" )]
	private static partial Regex InstancingMatrixDeclaration();

	// The single mesh's placement called with the vertex input's member, the first argument
	[GeneratedRegex( @"\bTerrain_ClipmapSingleMesh\(\s*(?<input>\w+)\s*\." )]
	private static partial Regex TerrainSingleMeshCall();

	[GeneratedRegex( @"\bfloat3\s+Terrain_ClipmapSingleMesh\s*\(" )]
	private static partial Regex TerrainSingleMeshDeclaration();

	[GeneratedRegex( @"\bstruct\s+VertexInput\s*\{" )]
	private static partial Regex VertexInputStruct();

	[GeneratedRegex( @"\bTextureFiltering\b" )]
	private static partial Regex TextureFilteringUse();

	[GeneratedRegex( @"\bSamplerState\s+TextureFiltering\b" )]
	private static partial Regex TextureFilteringDeclaration();
}
