using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// The GPU-driven form of a module made from a package's embedded source (<see cref="PassConverter.FromEmbedded"/>), made
/// from its classic stage as the old compiler's GPU-driven rewrite made a <c>name.gpudriven.shader_c</c>
/// (docs/reference/borealis-gpu-driven.md, "The variant"): the converter marks its vertex and pixel stages with
/// <see cref="Line"/>, and a compile with <see cref="PassModule.GpuDrivenCombo"/> set rewrites the stage's text before Slang reads it:
/// <list type="bullet">
/// <item>each <c>$Globals</c> member of the classic stage becomes a <c>static</c> of the same type, loaded at the entry point
/// from the draw's material record at its classic offset;</item>
/// <item>each material texture (a texture with no <c>Attribute()</c>, not an array) becomes a static bindless handle
/// (<c>DescriptorHandle</c>, which reads as the texture), its slot read from the record after the constants;</item>
/// <item>the lightmap's and the light probe volume's constants are read from the draw's lighting record, as a GPU-driven
/// surface pass reads them (<c>SURFACE_GPU_DRIVEN</c> in <c>sbox/baked_lighting.slangh</c>, <c>sbox/light_probe_volume.slangh</c>);</item>
/// <item><c>MainVs</c> is renamed and a <c>MainVs</c> taking only the vertex and instance ids builds its input from the
/// instance, draw and geometry records and passes the draw and the vertex's ids on; <c>MainPs</c> is renamed and a
/// <c>MainPs</c> taking those first loads its material record (the draw's, or the bucket's with specialization constant
/// 0x10001 set) and, in Depth mode, writes the ids at target 1.</item>
/// </list>
/// The compiled stage describes the record as the backend reads one (<see cref="Describe"/>): its <c>$Globals</c> are the
/// record's constants and each material texture a texture at <see cref="TextureRegister"/> plus its word. A stage this can't
/// express fails its GPU-driven compile with why, and its draws stay classic.
/// </summary>
public static partial class EmbeddedGpuDriven
{
	/// <summary>The line the converter puts in a module's vertex and pixel programs when it gets this GPU-driven form.</summary>
	public const string Line = "GpuDrivenVariant( 1 ); // generated from the stage's own code (EmbeddedGpuDriven)";

	/// <summary>A material texture's register in the description: this plus its word in the material record.</summary>
	public const int TextureRegister = 1024;

	/// <summary><c>BOREALIS_GPU_DRIVEN_MATERIAL_PER_DRAW_ID</c>: set, the pixel stage reads the bucket's material record.</summary>
	const int MaterialPerDrawId = 0x10001;

	/// <summary>The define a generated GPU-driven compile has, which also puts Slang's bindless heap in <see cref="HeapSet"/>.</summary>
	public const string Define = "BOREALIS_EMBEDDED_GPU_DRIVEN";

	/// <summary>The descriptor set Slang's bindless heap is compiled in, before <see cref="MoveHeap"/>: one no stage uses.</summary>
	internal const int HeapSet = 7;

	/// <summary>
	/// The compiled code's bindless heap (its sampled images, binding 2 of <see cref="HeapSet"/>) moved to the bindless set's
	/// texture array, t16 of set 4 (binding 62 after vfx's t shift of 46, <see cref="SlangRequest"/>), where every texture's
	/// slot is: declared there in the source, the compile aliases it with the include's array, which Slang doesn't survive.
	/// </summary>
	internal static byte[] MoveHeap( byte[] spirv ) => Spirv.MoveBinding( spirv, HeapSet, 2, 4, 62 );

	/// <summary>Whether a module's stages get this GPU-driven form (the converter put <see cref="Line"/> in them).</summary>
	public static bool Generates( string module ) => module?.Contains( Line, StringComparison.Ordinal ) ?? false;

	/// <summary>
	/// Why a compiled shader's embedded programs get no GPU-driven form, or null when they do: a mesh material's vertex and
	/// pixel programs, without a compute program or a geometry or tessellation program (dropped, so the classic draw isn't
	/// the shader's either), and with a <c>MainVs</c> that takes no system values (a shader building its geometry from its
	/// own buffers by <c>SV_VertexID</c> or <c>SV_InstanceID</c>).
	/// </summary>
	public static string Refuse( IReadOnlyDictionary<string, string> programs )
	{
		if ( !programs.TryGetValue( "VFX_PROGRAM_VS", out var vertex ) || !programs.ContainsKey( "VFX_PROGRAM_PS" ) ) return "it has no vertex and pixel programs";
		if ( programs.ContainsKey( "VFX_PROGRAM_CS" ) ) return "it has a compute program";
		foreach ( var program in new[] { "GS", "HS", "DS" } )
		{
			if ( programs.ContainsKey( "VFX_PROGRAM_" + program ) ) return $"it has a {program} program";
		}

		var entries = EntryDefinition( "MainVs" ).Matches( vertex );
		if ( entries.Count == 0 ) return "its vertex program's MainVs isn't found";
		foreach ( Match entry in entries )
		{
			if ( SystemValue().IsMatch( entry.Groups["parameters"].Value ) ) return "its MainVs reads a system value (SV_VertexID, SV_InstanceID)";
		}

		return null;
	}

	/// <summary>What a stage's GPU-driven form reads from its material record: the classic stage's layout.</summary>
	internal sealed class Plan
	{
		/// <summary>The classic stage it's made from.</summary>
		public CompiledStage Classic { get; init; }

		/// <summary>The <c>$Globals</c> members loaded from the record, at their classic offsets.</summary>
		public IReadOnlyList<GlobalMember> Members { get; init; }

		/// <summary>The material textures and their words in the record.</summary>
		public IReadOnlyList<(ShaderBinding Binding, int Word)> Textures { get; init; }

		/// <summary>The names <see cref="Declarations"/> rewrites, for one search over a file.</summary>
		public Regex Names { get; init; }

		/// <summary>Each name's kind: a member's, or a texture's.</summary>
		public Dictionary<string, (GlobalMember Member, ShaderBinding Texture)> ByName { get; init; }
	}

	/// <summary>The record layout of a classic stage (<paramref name="classic"/>, the same stage and values without the GPU-driven define).</summary>
	internal static Plan For( CompiledStage classic )
	{
		var members = new List<GlobalMember>();
		foreach ( var member in classic.Globals?.Members ?? [] )
		{
			// The tangent format is the draw's (BorealisGpuDrivenUncompressedTangentFrame), a static already in this form
			if ( member.Attribute == "UncompressedTangentFrame" ) continue;
			// A matrix stays a member: read, the form keeps $Globals and doesn't compile (GpuDrivenGlobalsError)
			if ( member.Components > 4 ) continue;
			members.Add( member );
		}

		var constantWords = (classic.Globals?.Size ?? 0) / 4;
		var textures = new List<(ShaderBinding, int)>();
		foreach ( var binding in classic.Bindings )
		{
			if ( !IsMaterialTexture( binding ) ) continue;
			textures.Add( (binding, constantWords + textures.Count) );
		}

		var byName = new Dictionary<string, (GlobalMember, ShaderBinding)>( StringComparer.Ordinal );
		foreach ( var member in members ) byName[member.Name] = (member, null);
		foreach ( var (texture, _) in textures ) byName[texture.Variable] = (null, texture);
		var alternation = string.Join( '|', byName.Keys.Select( Regex.Escape ) );

		return new Plan
		{
			Classic = classic,
			Members = members,
			Textures = textures,
			ByName = byName,
			Names = byName.Count == 0 ? null : Declaration( alternation ),
		};
	}

	/// <summary>A material texture: a texture binding in the stage's own sets with no <c>Attribute()</c>, not an array.</summary>
	static bool IsMaterialTexture( ShaderBinding binding ) => IsMaterialOwned( binding ) && binding.Count == 1;

	/// <summary>A texture the material owns (its own sets, no <c>Attribute()</c>), an array or not.</summary>
	static bool IsMaterialOwned( ShaderBinding binding ) =>
		binding.Kind == BindingKind.Texture && binding.Set < 4 && binding.Annotations?.Attribute is null
		&& !binding.Variable.StartsWith( "g_bindless_", StringComparison.Ordinal ) && binding.Shape != TextureShape.None;

	static readonly HashSet<string> NotTypes = ["return", "static", "const", "case", "else", "goto", "typedef", "using", "throw", "in", "out", "inout", "groupshared"];

	/// <summary>
	/// A file's text (as the compiler rewrote it for Slang) with the plan's globals declared as statics: a member's
	/// <c>float2 g_vX &lt; ... &gt;;</c> as <c>static float2 g_vX;</c>, a texture's <c>Texture2D g_tX &lt; ... &gt;;</c> (or
	/// <c>CreateTexture2D( g_tX ) &lt; ... &gt;;</c>, its sampler kept) as <c>static DescriptorHandle&lt;Texture2D&gt; g_tX;</c>.
	/// Only declarations outside any braces; lines are kept.
	/// </summary>
	internal static string Declarations( string text, Plan plan )
	{
		if ( plan.Names is null || text is null ) return text;
		var matches = plan.Names.Matches( text );
		if ( matches.Count == 0 ) return text;

		var depths = BraceDepths( text );
		var result = new StringBuilder( text.Length + 256 );
		var at = 0;
		foreach ( Match m in matches )
		{
			if ( DepthAt( depths, m.Index ) != 0 ) continue;
			var name = m.Groups["name"].Value;
			if ( !plan.ByName.TryGetValue( name, out var kind ) ) continue;

			string declaration;
			if ( m.Groups["create"].Success )
			{
				// CreateTexture2D( g_tX ): the texture's own sampler stays
				if ( kind.Texture is null ) continue;
				var suffix = m.Groups["suffix"].Value;
				var sampler = suffix == "WithoutSampler" ? "" : $"{(suffix == "Cmp" ? "SamplerComparisonState" : "SamplerState")} {name}_sampler; ";
				declaration = $"{sampler}static DescriptorHandle<{m.Groups["kind"].Value}> {name};";
			}
			else
			{
				var type = m.Groups["type"].Value;
				if ( NotTypes.Contains( type ) ) continue;
				if ( kind.Texture is not null )
				{
					if ( !type.StartsWith( "Texture", StringComparison.Ordinal ) ) continue;
					declaration = $"static DescriptorHandle<{type}{m.Groups["element"].Value}> {name};";
				}
				else
				{
					declaration = $"static {type} {name};";
				}
			}

			result.Append( text, at, m.Index - at ).Append( m.Groups["lead"].Value ).Append( declaration );
			// The lines the declaration took (annotations over several lines) stay
			foreach ( var c in m.ValueSpan ) if ( c == '\n' ) result.Append( '\n' );
			at = m.Index + m.Length;
		}

		if ( at == 0 ) return text;
		return result.Append( text, at, text.Length - at ).ToString();
	}

	/// <summary>
	/// A declaration of one of the names: <c>[uniform] Type[&lt;element&gt;] name [: register( ... )] [&lt; annotations &gt;];</c>
	/// at the start of a statement, or <c>CreateTexture2D[WithoutSampler|Cmp]( name ) ...;</c>.
	/// </summary>
	static Regex Declaration( string names ) => new(
		$@"(?:(?<=^|[;{{}}\n])(?<lead>[ \t]*)(?:uniform[ \t]+)?(?<type>[A-Za-z_]\w*)(?<element>[ \t]*<[ \t]*\w+[ \t]*>)?[ \t]+(?<name>{names})\b\s*(?::\s*register\s*\([^)]*\)\s*)?(?:<[^<>]*>\s*)?;"
		+ $@"|(?<lead>)\b(?<create>Create(?<kind>Texture2DArray|Texture2D|Texture3D|TextureCubeArray|TextureCube)(?<suffix>WithoutSampler|Cmp)?)\(\s*(?<name>{names})\s*\)\s*(?::\s*register\s*\([^)]*\)\s*)?(?:<[^<>]*>\s*)?;)",
		RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture );

	/// <summary>Where the brace depth changes in a text, comments and strings skipped: (position, depth after it).</summary>
	static List<(int At, int Depth)> BraceDepths( string text )
	{
		var changes = new List<(int, int)>();
		var depth = 0;
		for ( int i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				while ( i < text.Length && text[i] != '\n' ) i++;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				var end = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				i = end < 0 ? text.Length : end + 1;
				continue;
			}

			if ( c == '"' )
			{
				for ( i++; i < text.Length && text[i] != '"' && text[i] != '\n'; i++ )
				{
					if ( text[i] == '\\' ) i++;
				}

				continue;
			}

			if ( c == '{' ) changes.Add( (i, ++depth) );
			else if ( c == '}' ) changes.Add( (i, --depth) );
		}

		return changes;
	}

	static int DepthAt( List<(int At, int Depth)> changes, int position )
	{
		int lo = 0, hi = changes.Count - 1, depth = 0;
		while ( lo <= hi )
		{
			var mid = (lo + hi) / 2;
			if ( changes[mid].At < position )
			{
				depth = changes[mid].Depth;
				lo = mid + 1;
			}
			else
			{
				hi = mid - 1;
			}
		}

		return depth;
	}

	/// <summary>
	/// The stage's source (the module's text as rewritten for Slang) with its entry point renamed and the GPU-driven entry
	/// point and the record's loads after it. <paramref name="depth"/>: a Depth mode's pixel stage, which also writes the ids
	/// at target 1 for the visibility pass's prepass. Throws <see cref="ShaderCompileException"/> for an entry point it
	/// can't wrap.
	/// </summary>
	internal static string Entry( string source, StageKind stage, Plan plan, bool depth, string path )
	{
		var entry = stage == StageKind.Vertex ? "MainVs" : "MainPs";
		var definitions = EntryDefinition( entry ).Matches( source );
		if ( definitions.Count == 0 ) throw new ShaderCompileException( path, $"{entry}: its definition isn't found, so it has no GPU-driven form" );

		// Every definition (one per #if branch) is renamed; the wrapper takes the first's parameters, which must be all of theirs
		var first = definitions[0];
		var returns = first.Groups["returns"].Value;
		var parameters = first.Groups["parameters"].Value.Trim();
		var semantic = first.Groups["semantic"].Value.Trim();
		foreach ( Match other in definitions )
		{
			if ( other.Groups["returns"].Value != returns || Squash( other.Groups["parameters"].Value ) != Squash( parameters ) )
				throw new ShaderCompileException( path, $"{entry}: its definitions differ between branches, so it has no GPU-driven form" );
		}

		var original = "__Borealis" + entry;
		var text = new StringBuilder( source.Length + 4096 );
		var at = 0;
		foreach ( Match definition in definitions )
		{
			var name = definition.Groups["name"];
			text.Append( source, at, name.Index - at ).Append( original );
			at = name.Index + name.Length;
		}

		text.Append( source, at, source.Length - at );
		// The original keeps no [shader] of its own: the wrapper is the entry point
		var renamed = ShaderAttribute( original ).Replace( text.ToString(), "" );

		var arguments = new List<(string Type, string Name, string Semantic)>();
		foreach ( var parameter in SplitParameters( parameters ) )
		{
			var colon = parameter.IndexOf( ':' );
			var declaration = (colon >= 0 ? parameter[..colon] : parameter).Trim();
			var parameterSemantic = colon >= 0 ? parameter[(colon + 1)..].Trim() : "";
			var words = Regex.Matches( declaration, @"[\w<>]+" ).Select( w => w.Value ).Where( w => w is not ("in" or "const" or "uniform" or "nointerpolation" or "linear" or "centroid" or "noperspective" or "sample") ).ToList();
			if ( declaration.Contains( '=' ) || declaration.Contains( '[' ) || words.Count != 2 || words.Contains( "out" ) || words.Contains( "inout" ) )
				throw new ShaderCompileException( path, $"{entry}: can't wrap its parameter '{parameter}', so it has no GPU-driven form" );
			arguments.Add( (words[0], words[1], parameterSemantic) );
		}

		var epilogue = new StringBuilder();
		epilogue.Append( "\n// Generated by Sandbox.ShaderCompiler: this stage's GPU-driven form (EmbeddedGpuDriven, docs/reference/borealis-gpu-driven.md)\n" );
		epilogue.Append( "#include \"sbox/gpu_driven.slangh\"\n" );
		epilogue.Append( "#include \"sbox/record_offsets.slangh\"\n" );
		Lighting( epilogue );
		Fetch( epilogue, plan );

		if ( stage == StageKind.Vertex ) Vertex( epilogue, plan, returns, arguments, path );
		else Pixel( epilogue, returns, semantic, parameters, arguments, depth );

		return renamed + epilogue;
	}

	static string Squash( string text ) => Regex.Replace( text, @"\s+", " " ).Trim();

	/// <summary>The lighting record's words where the lightmap's and probe volume's constants read them (SURFACE_GPU_DRIVEN).</summary>
	static void Lighting( StringBuilder text )
	{
		text.Append( "static uint s_SurfaceLightingRecord = 0;\n" );
		text.Append( "uint4 SurfaceLightingWords( uint offset ) { return g_bindless_VertexBuffers[g_nBorealisLighting].Load4( s_SurfaceLightingRecord + offset ); }\n" );
		text.Append( "float4x3 SurfaceLightProbeVolumeWorldToLocal() { uint m = LightingRecord_ProbeVolumeWorldToLocal; " +
			"return transpose( float3x4( asfloat( SurfaceLightingWords( m ) ), asfloat( SurfaceLightingWords( m + LightingRecord_ProbeVolumeWorldToLocalStride ) ), asfloat( SurfaceLightingWords( m + 2 * LightingRecord_ProbeVolumeWorldToLocalStride ) ) ) ); }\n" );
	}

	/// <summary>The material record's loads into the statics, and the bindless lookup the texture handles read through.</summary>
	static void Fetch( StringBuilder text, Plan plan )
	{
		if ( plan.Textures.Count > 0 )
		{
			// Every material texture handle reads Slang's bindless heap (its sampled images at binding 2 of HeapSet), which the
			// compiled code has moved to the bindless texture array (MoveHeap); non-uniform, as the draw varies per pixel
			text.Append( "export T getDescriptorFromHandle<T>( DescriptorHandle<T> handle ) where T : IOpaqueDescriptor { return defaultGetDescriptorFromHandle( nonuniform( handle ) ); }\n" );
		}

		text.Append( "void __BorealisFetchMaterial( uint nOffset )\n{\n" );
		if ( plan.Members.Count > 0 || plan.Textures.Count > 0 ) text.Append( "\tByteAddressBuffer __bgMaterial = g_bindless_VertexBuffers[ g_nBorealisMaterials ];\n" );
		foreach ( var member in plan.Members )
		{
			var load = member.Components == 1 ? $"__bgMaterial.Load( nOffset + {member.Offset} )" : $"__bgMaterial.Load{member.Components}( nOffset + {member.Offset} )";
			var value = member.Kind switch
			{
				ScalarKind.Float => $"asfloat( {load} )",
				ScalarKind.Int => $"asint( {load} )",
				ScalarKind.Bool => $"( {load} != 0 )",
				_ => load,
			};
			// A SpecializedConstant()'s name reads its constant or its member through a macro (VfxIncludes.Rewrite): the member
			// is set here, after every use was expanded
			text.Append( $"#ifdef {member.Name}\n#undef {member.Name}\n#endif\n" );
			text.Append( $"\t{member.Name} = {value};\n" );
		}

		foreach ( var (texture, word) in plan.Textures )
			text.Append( $"\t{texture.Variable} = __bgHandle( {texture.Variable}, __bgMaterial.Load( nOffset + {word * 4} ) );\n" );
		text.Append( "}\n" );
		// A handle of the static's own type (its declaration's), from the slot
		if ( plan.Textures.Count > 0 ) text.Append( "DescriptorHandle<T> __bgHandle<T : IOpaqueDescriptor>( DescriptorHandle<T> of, uint slot ) { return DescriptorHandle<T>( uint2( slot, 0 ) ); }\n" );
	}

	/// <summary>Usages in the order GPU-driven geometry records number semantics (<c>usage * 16 + index</c>).</summary>
	static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT", "BINORMAL", "POSITIONT", "COLOR"];

	/// <summary>
	/// The vertex system values a stage's GPU-driven form has no value for (<c>BuiltIn</c> decorations of the classic stage):
	/// a draw's vertex and instance numbers aren't the GPU-driven draw's. Declared anywhere (a struct member the stage takes,
	/// as the terrain conversion's <c>EmbeddedInstanceId</c>), where <see cref="Refuse"/> sees only <c>MainVs</c>'s parameters.
	/// </summary>
	static readonly (int BuiltIn, string Name)[] DrawSystemValues = [(42, "SV_VertexID"), (43, "SV_InstanceID"), (4424, "BaseVertex"), (4425, "BaseInstance"), (4426, "DrawIndex")];

	static void Vertex( StringBuilder text, Plan plan, string returns, List<(string Type, string Name, string Semantic)> arguments, string path )
	{
		if ( plan.Classic.Spirv is { } classicCode )
		{
			var builtIns = Spirv.BuiltIns( classicCode );
			var read = DrawSystemValues.Where( v => builtIns.Contains( v.BuiltIn ) ).Select( v => v.Name ).ToArray();
			if ( read.Length > 0 ) throw new ShaderCompileException( path, $"MainVs: its classic stage reads {string.Join( " and ", read )}, which a GPU-driven draw has no value for, so it has no GPU-driven form" );
		}

		text.Append( $"struct __BorealisVsOutput {{ nointerpolation uint Draw : BOREALIS_DRAW; nointerpolation uint2 Ids : BOREALIS_VERTEX; {returns} o; }};\n" );
		text.Append( "[shader( \"vertex\" )] __BorealisVsOutput MainVs( uint __bgVertex : SV_VulkanVertexID, uint __bgInstance : SV_VulkanInstanceID )\n{\n" );
		text.Append( "\tuint2 __bgRecord = BorealisGpuDrivenInstance( __bgInstance );\n" );
		text.Append( "\tuint4 __bgDraw = BorealisGpuDrivenDraw( __bgRecord.y );\n" );
		text.Append( "#ifdef SBOX_TANGENT_FRAME_PER_DRAW\n\tg_bUncompressedTangentFrame = BorealisGpuDrivenUncompressedTangentFrame( __bgDraw );\n#endif\n" );
		text.Append( "\ts_SurfaceLightingRecord = ( __bgDraw.w >> 8 ) * 16;\n" );
		text.Append( "\t__BorealisFetchMaterial( __bgDraw.y );\n" );
		foreach ( var (type, name, semantic) in arguments )
		{
			if ( semantic.StartsWith( "SV_", StringComparison.OrdinalIgnoreCase ) ) throw new ShaderCompileException( path, $"MainVs: its parameter {name} is a system value ({semantic}), so it has no GPU-driven form" );
			text.Append( $"\t{type} {name} = {{}};\n" );
		}

		// Each input the classic stage reads, by its semantic
		foreach ( var input in plan.Classic.Inputs )
		{
			if ( input.Field is null || !arguments.Exists( a => input.Field == a.Name || input.Field.StartsWith( a.Name + ".", StringComparison.Ordinal ) ) )
				throw new ShaderCompileException( path, $"MainVs: vertex input {input.Semantic}{input.SemanticIndex} has no field, so it has no GPU-driven form" );
			if ( input.Semantic == "TEXCOORD" && input.SemanticIndex == 13 )
			{
				text.Append( $"\t{input.Field} = __bgRecord.x;\n" );
				continue;
			}

			var usage = Array.IndexOf( Usages, input.Semantic );
			if ( usage < 0 || input.SemanticIndex >= 16 ) throw new ShaderCompileException( path, $"MainVs: vertex input {input.Field} : {input.Semantic}{input.SemanticIndex} isn't a stream semantic, so it has no GPU-driven form" );
			var isFloat = input.Kind == ScalarKind.Float;
			var convert = isFloat ? "asfloat" : input.Kind == ScalarKind.Int ? "asint" : "";
			text.Append( $"\t{input.Field} = {convert}( BorealisGpuDrivenFetch( __bgDraw.x, {usage * 16 + input.SemanticIndex}, __bgVertex, {(isFloat ? "true" : "false")} ) ).{"xyzw"[..Math.Clamp( input.Components, 1, 4 )]};\n" );
		}

		text.Append( "\t__BorealisVsOutput o;\n" );
		text.Append( $"\to.o = __BorealisMainVs( {string.Join( ", ", arguments.Select( a => a.Name ) )} );\n" );
		text.Append( "\to.Draw = __bgRecord.y;\n" );
		text.Append( "\to.Ids = BorealisGpuDrivenIds( __bgInstance, __bgVertex );\n" );
		text.Append( "\treturn o;\n}\n" );
	}

	static void Pixel( StringBuilder text, string returns, string semantic, string parameters, List<(string Type, string Name, string Semantic)> arguments, bool depth )
	{
		text.Append( $"[vk::constant_id( {MaterialPerDrawId} )] const bool __bgMaterialPerDraw = false;\n" );
		var call = $"__BorealisMainPs( {string.Join( ", ", arguments.Select( a => a.Name ) )} )";
		var inputs = "nointerpolation uint __bgDrawIndex : BOREALIS_DRAW, nointerpolation uint2 __bgIds : BOREALIS_VERTEX" + (parameters.Length > 0 ? ", " + parameters : "");
		const string fetch = "\tuint4 __bgDraw = BorealisGpuDrivenDraw( __bgDrawIndex );\n" +
			"\ts_SurfaceLightingRecord = ( __bgDraw.w >> 8 ) * 16;\n" +
			"\t__BorealisFetchMaterial( __bgMaterialPerDraw ? g_nBorealisPixelMaterial : __bgDraw.z );\n";
		var returnSemantic = semantic.Length > 0 ? " : " + semantic : "";
		if ( !depth )
		{
			text.Append( $"[shader( \"pixel\" )] {returns} MainPs( {inputs} ){returnSemantic}\n{{\n{fetch}" );
			text.Append( returns == "void" ? $"\t{call};\n}}\n" : $"\treturn {call};\n}}\n" );
			return;
		}

		// Depth: the ids at target 1 after the shader's own outputs (a target 0 of 1s for a shader with none), which the
		// visibility pass's prepass reads; elsewhere the pipeline drops the output
		text.Append( "struct __BorealisPsOutput\n{\n" );
		text.Append( returns == "void" ? "\tfloat4 o : SV_Target0;\n" : $"\t{returns} o{returnSemantic};\n" );
		text.Append( "\tuint2 Id : SV_Target1;\n};\n" );
		text.Append( $"[shader( \"pixel\" )] __BorealisPsOutput MainPs( {inputs} )\n{{\n{fetch}" );
		text.Append( "\t__BorealisPsOutput o;\n" );
		text.Append( returns == "void" ? $"\to.o = 1.0;\n\t{call};\n" : $"\to.o = {call};\n" );
		text.Append( "\to.Id = uint2( __bgIds.x + 1, __bgIds.y );\n\treturn o;\n}\n" );
	}

	/// <summary>
	/// The GPU-driven form's compiled stage described as the backend reads one: checked to bind no material texture or
	/// per-draw lighting buffer, its <c>$Globals</c> the record's constants (the classic layout, in the stage's set at
	/// binding 0) and each material texture a texture binding at <see cref="TextureRegister"/> plus its word in the record.
	/// </summary>
	internal static CompiledStage Describe( CompiledStage compiled, Plan plan, StageKind stage, string path )
	{
		foreach ( var binding in compiled.Bindings )
		{
			if ( IsMaterialTexture( binding ) )
				throw new ShaderCompileException( path, $"{compiled.Entry}: material texture {binding.Variable} is declared in a form the GPU-driven rewrite doesn't read, so it has no GPU-driven form" );
			// An array of the material's textures stays bound by the bucket's first material, which every material of it would read
			if ( IsMaterialOwned( binding ) )
				throw new ShaderCompileException( path, $"{compiled.Entry}: material texture {binding.Variable}[{binding.Count}] is an array, which a material record has no slots for, so it has no GPU-driven form" );
			if ( binding.Kind == BindingKind.ConstantBuffer && binding.Variable is "BakedLightingConstantBuffer_t" or "PerBatchLightProbeVolumeConstantBuffer_t" )
				throw new ShaderCompileException( path, $"{compiled.Entry}: it declares {binding.Variable} itself, which a GPU-driven draw reads from its lighting record, so it has no GPU-driven form" );
		}

		var set = plan.Classic.Globals?.Set ?? (stage == StageKind.Vertex ? 0 : 1);
		var bindings = new List<ShaderBinding>( compiled.Bindings );
		foreach ( var (texture, word) in plan.Textures ) bindings.Add( texture with { Set = set, Binding = TextureRegister + word } );

		return new CompiledStage
		{
			Stage = compiled.Stage,
			Entry = compiled.Entry,
			Spirv = compiled.Spirv,
			Bindings = bindings,
			// The real $Globals, if any were left (a matrix), stay for GpuDrivenGlobalsError to name
			Globals = compiled.Globals ?? (plan.Classic.Globals is { } g ? new GlobalConstants( set, 0, g.Size, g.Members ) : null),
			Inputs = compiled.Inputs,
			Specializations = compiled.Specializations,
		};
	}

	/// <summary><c>BOREALIS_GPU_DRIVEN_DUMP=&lt;folder&gt;</c>: each GPU-driven stage's rewritten module text is written there.</summary>
	internal static void Dump( string path, StageKind stage, IReadOnlyDictionary<string, int> values, string source )
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_GPU_DRIVEN_DUMP" ) is not { Length: > 0 } folder ) return;
		try
		{
			Directory.CreateDirectory( folder );
			var combos = string.Join( '_', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}{v.Value}" ) );
			File.WriteAllText( Path.Combine( folder, $"{Path.GetFileNameWithoutExtension( path )}.{stage}.{CompileCache.Hash( combos )[..12]}.slang" ), $"// {combos}\n{source}" );
		}
		catch ( IOException )
		{
		}
	}

	/// <summary>Split a parameter list at its top-level commas.</summary>
	static IEnumerable<string> SplitParameters( string list )
	{
		var depth = 0;
		var start = 0;
		for ( int i = 0; i <= list.Length; i++ )
		{
			var c = i < list.Length ? list[i] : ',';
			if ( c is '<' or '(' or '[' ) depth++;
			if ( c is '>' or ')' or ']' ) depth--;
			if ( c != ',' || depth != 0 ) continue;
			var parameter = list[start..i].Trim();
			if ( parameter.Length > 0 && parameter != "void" ) yield return parameter;
			start = i + 1;
		}
	}

	/// <summary>An entry point's definition: return type, name, parameters (no nested parentheses), return semantic, then its body.</summary>
	static Regex EntryDefinition( string entry ) => new( $@"(?<returns>\w+)\s+(?<name>{entry})\s*\((?<parameters>[^()]*)\)\s*(?::\s*(?<semantic>\w+)\s*)?(?=\{{)", RegexOptions.CultureInvariant );

	/// <summary>A <c>[shader( "..." )]</c> attribute before the renamed entry point's definition.</summary>
	static Regex ShaderAttribute( string original ) => new( $@"\[\s*shader\s*\(\s*""\w+""\s*\)\s*\]\s*(?=\w+\s+{original}\s*\()", RegexOptions.CultureInvariant );

	[GeneratedRegex( @":\s*SV_\w+", RegexOptions.IgnoreCase )]
	private static partial Regex SystemValue();
}
