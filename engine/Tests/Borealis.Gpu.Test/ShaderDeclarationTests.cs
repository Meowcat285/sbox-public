using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// A Slang module's declarations read once (<see cref="ShaderDeclaration"/>): its kind, its <c>[Material]</c> structs and
/// the hooks their interfaces stand for, and the struct attributes the compiler acts on. Comments declare nothing, so a
/// comment naming the pass header, a raw entry or an old <c>[Material]</c> struct doesn't change what a module is.
/// </summary>
[TestClass]
public class ShaderDeclarationTests
{
	const string Surface = "import sbox.surface;\n\n[Material]\npublic struct Rock : ISurface\n{\n\tfloat Glow;\n\tpublic Material Evaluate( SurfaceInput i ) { Material m = {}; return m; }\n}\n";

	/// <summary>Comments naming what other kinds declare, as a creator's notes might.</summary>
	const string Notes = "// Not a pass module: those #include \"sbox/pass.slangh\" and declare Mode( Default );\n"
		+ "/* A raw module would declare [shader( \"pixel\" )] float4 MainPs() itself.\n"
		+ "   The old version was:\n"
		+ "[Material]\npublic struct OldRock : ISurface\n{\n\tfloat Glow;\n}\n*/\n";

	[TestMethod]
	public void KindsAreToldByWhatIsDeclared()
	{
		Assert.AreEqual( ShaderModuleKind.Surface, ShaderDeclaration.KindOf( Surface ) );
		Assert.AreEqual( ShaderModuleKind.Pass, ShaderDeclaration.KindOf( "#include \"sbox/pass.slangh\"\nMode( Default );\n" ) );
		Assert.AreEqual( ShaderModuleKind.Pass, ShaderDeclaration.KindOf( "  #  include <sbox/pass.slangh>\n" ), "spacing and angle brackets" );
		Assert.AreEqual( ShaderModuleKind.Raw, ShaderDeclaration.KindOf( "[shader( \"vertex\" )] float4 MainVs() : SV_Position { return 0; }\n" ) );
		Assert.AreEqual( ShaderModuleKind.Raw, ShaderDeclaration.KindOf( "[Material] struct P { float X; };\n[shader(\"pixel\")] float4 MainPs() { return 0; }\n" ), "a raw module's parameters" );
		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( "module library;\npublic float Twice( float x ) { return x * 2; }\n" ) );
	}

	[TestMethod]
	public void CommentsDeclareNothing()
	{
		var declaration = ShaderDeclaration.Parse( Notes + Surface );
		Assert.AreEqual( ShaderModuleKind.Surface, declaration.Kind, "neither a pass nor a raw module" );
		Assert.AreEqual( 1, declaration.Materials.Count, "the commented-out struct isn't one" );
		Assert.AreEqual( "Rock", declaration.Material.Name );
		Assert.AreEqual( 0, declaration.Entries.Count );

		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( Notes ), "comments alone declare nothing" );
		Assert.AreEqual( ShaderModuleKind.Surface, ShaderDeclaration.KindOf( "#define URL \"http://example\" // a // in a string isn't a comment\n" + Surface ) );

		// The rewrite finds the structs where the declaration did: the commented-out one is left as written
		var source = declaration.Source;
		StringAssert.Contains( source, "\tpublic float Glow;" );
		StringAssert.Contains( source, "public struct OldRock : ISurface\n{\n\tfloat Glow;\n}" );
		Assert.AreEqual( (Notes + Surface).Count( c => c == '\n' ), source.Count( c => c == '\n' ), "lines are kept" );
	}

	[TestMethod]
	public void HooksAreRecordedFromTheInterfaces()
	{
		static MaterialDeclaration Of( string interfaces ) => ShaderDeclaration.Parse( $"[Material]\nstruct S : {interfaces}\n{{\n}}\n" ).Material;

		Assert.AreEqual( SurfaceHooks.None, Of( "ISurface" ).Hooks );
		Assert.IsTrue( Of( "ISurface" ).IsSurface );
		Assert.AreEqual( SurfaceHooks.Displaces | SurfaceHooks.Interpolated, Of( "IInterpolatedVertexSurface" ).Hooks );
		Assert.AreEqual( SurfaceHooks.Layered | SurfaceHooks.Combiner | SurfaceHooks.Interpolated, Of( "IInterpolatedLayeredSurface, IInterpolatedSurface" ).Hooks );
		Assert.AreEqual( SurfaceHooks.VertexStage | SurfaceHooks.Shaded, Of( "IVertexStageSurface, IShadedVertexStageSurface" ).Hooks, "water's" );
		Assert.AreEqual( SurfaceHooks.Shadow, Of( "ISurface, IShadowSurface" ).Hooks );
		Assert.IsFalse( Of( "IMyOwnThing" ).IsSurface, "an author's own interface is no hook" );
		CollectionAssert.AreEqual( new[] { "IVertexStageSurface", "IShadedVertexStageSurface" }, Of( "IVertexStageSurface, IShadedVertexStageSurface" ).Interfaces.ToArray() );
	}

	[TestMethod]
	public void CombinationsThePassesCantMakeAreRefused()
	{
		void Refused( string interfaces, string message )
		{
			var e = Assert.ThrowsException<ShaderCompileException>( () => ShaderDeclaration.Parse( $"[Material]\nstruct S : {interfaces}\n{{\n}}\n" ).Material.Validate( "s.shader" ) );
			StringAssert.Contains( e.Errors, message );
		}

		Refused( "IMyOwnThing", "implements none of" );
		Refused( "IShadowSurface", "implements none of" );
		Refused( "IShadedVertexStageSurface", "is also an IVertexStageSurface" );
		Refused( "IVertexStageSurface, ILitSurface", "can't also be" );
		Refused( "ILitSurface, ISunLitSurface", "not both" );
		Refused( "IInterpolatedLayeredSurface", "is also an IInterpolatedSurface or IInterpolatedVertexSurface" );
		Refused( "IVertexStageSurface, IShadowSurface", "can't own its vertex stage" );

		foreach ( var fine in new[] { "ISurface", "ISurface, IShadowSurface", "IVertexStageSurface, IShadedVertexStageSurface", "IInterpolatedLayeredSurface, IInterpolatedSurface", "IInterpolatedVertexSurface", "ICombinerSurface" } )
			ShaderDeclaration.Parse( $"[Material]\nstruct S : {fine}\n{{\n}}\n" ).Material.Validate( "s.shader" );
	}

	[TestMethod]
	public void StructAttributesAreRead()
	{
		var declaration = ShaderDeclaration.Parse( "[Material, Combiner( \"A, B = 2\" ), Lighting( \"S_DIFFUSE_TWO_SIDED\" )]\n// [Lighting( \"S_COMMENTED\" )]\nstruct S : ICombinerSurface\n{\n\ttypealias Varyings = V;\n}\n" );
		CollectionAssert.AreEqual( new[] { ("A", "1"), ("B", "2") }, declaration.CombinerDefines.ToArray() );
		CollectionAssert.AreEqual( new[] { ("S_DIFFUSE_TWO_SIDED", "1") }, declaration.LightingDefines.ToArray(), "a commented attribute isn't one" );
		Assert.AreEqual( "V", declaration.VaryingsType );
		Assert.AreEqual( 0, declaration.ClipDistances );
		Assert.AreEqual( 3, ShaderDeclaration.Parse( "[Material, ClipDistances( 3 )]\nstruct S : IVertexStageSurface\n{\n}\n" ).ClipDistances );
	}

	/// <summary>
	/// A surface read back from the cache or an offline compile knows its vertex hooks from the instance file written for
	/// it, as a fresh compile knows them from its declaration (<see cref="CompiledShader.Hooks"/>).
	/// </summary>
	[TestMethod]
	public void VertexHooksReadBackFromTheInstanceFile()
	{
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "T", false, false ) ) );
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "T", false, true ) ), "a lit surface's vertices are the engine's" );
		Assert.AreEqual( SurfaceHooks.Displaces, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "T", true, false ) ) );
		Assert.AreEqual( SurfaceHooks.Displaces, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "T", true, false, interpolated: true ) ) );
		Assert.AreEqual( SurfaceHooks.VertexStage, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "T", false, false, stage: true, shaded: true, varyingFields: ["A"] ) ) );
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( null ), "a raw module has none" );

		// Calls, not names: a plain surface whose struct is named like one of the calls has no vertex hook
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "SurfaceStageVertexPaint", false, false ) ) );
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "SurfaceVertexDisplacedTint", false, true ) ) );
		Assert.AreEqual( SurfaceHooks.Displaces, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( "m", "SurfaceStageVertexPaint", true, false ) ) );
	}

	/// <summary>
	/// A compiled shader's hooks are kept with it (<see cref="ShaderBinary"/>), every one, not only the vertex hooks; an
	/// entry written before they were reads its vertex hooks from its instance file.
	/// </summary>
	[TestMethod]
	public void HooksAreKeptWithTheCompiledShader()
	{
		var instance = SlangCompiler.InstanceFile( "m", "SurfaceStageVertexPaint", false, true );
		var shader = new CompiledShader { Name = "SurfaceStageVertexPaint", Tier = ShaderTier.Surface, Material = Sandbox.ShaderCompiler.MaterialLayout.Create( "SurfaceStageVertexPaint", [] ), Passes = new Dictionary<string, CompiledPass>(), Generated = instance, Hooks = SurfaceHooks.Lit | SurfaceHooks.Shadow };

		byte[] Written( bool hooks )
		{
			using var stream = new MemoryStream();
			using ( var w = new BinaryWriter( stream, System.Text.Encoding.UTF8, leaveOpen: true ) ) ShaderBinary.WriteShader( w, shader );
			var bytes = stream.ToArray();
			// An entry from before hooks were written: the same without its last eight bytes
			return hooks ? bytes : bytes[..^8];
		}

		CompiledShader Read( byte[] bytes )
		{
			using var r = new BinaryReader( new MemoryStream( bytes ) );
			return ShaderBinary.ReadShader( r, "m.shader", [], false );
		}

		Assert.AreEqual( SurfaceHooks.Lit | SurfaceHooks.Shadow, Read( Written( true ) ).Hooks );
		Assert.AreEqual( SurfaceHooks.None, Read( Written( false ) ).Hooks, "an older entry: no vertex hook in its instance file" );
	}

	/// <summary>
	/// Declarations are read where they can be: not inside string literals (a group label can say anything), attributes
	/// only in an attribute list, and a count too big for an int is a compile error, not an exception while reading.
	/// </summary>
	[TestMethod]
	public void StringsDeclareNothing()
	{
		var labelled = ShaderDeclaration.Parse( "[Material]\nstruct S : ISurface\n{\n\t[Group( \"ClipDistances(2147483648)\" )] float A;\n\t[Group( \"try [shader(\" )] float B;\n\t[Group( \"[Material] struct Fake : ISurface {\" )] float C;\n\t[Group( \"Lighting(\\\"S_X\\\")\" )] float D;\n}\n" );
		Assert.AreEqual( ShaderModuleKind.Surface, labelled.Kind, "a label naming a raw entry isn't one" );
		Assert.AreEqual( 0, labelled.ClipDistances );
		Assert.AreEqual( 1, labelled.Materials.Count );
		Assert.AreEqual( 0, labelled.LightingDefines.Count );
		StringAssert.Contains( labelled.Source, "public float A;" );

		Assert.AreEqual( -1, ShaderDeclaration.Parse( "[Material, ClipDistances( 2147483648 )]\nstruct S : IVertexStageSurface\n{\n}\n" ).ClipDistances, "too big: reported by the compile" );
		Assert.AreEqual( 0, ShaderDeclaration.Parse( "[Material]\nstruct S : ISurface\n{\n\tfloat f() { return ClipDistances( 3 ); }\n}\n" ).ClipDistances, "a call isn't the attribute" );
		Assert.AreEqual( 0, ShaderDeclaration.Parse( "[Material]\nstruct S : ISurface\n{\n\tfloat f() { return max( 0, ClipDistances( 3 ) ); }\n}\n" ).ClipDistances, "nor a call's argument" );
		Assert.AreEqual( 0, ShaderDeclaration.Parse( "[Material, Default( max( 0, ClipDistances( 3 ) ) )]\nstruct S : ISurface\n{\n}\n" ).ClipDistances, "nor another attribute's argument" );
		Assert.AreEqual( 2, ShaderDeclaration.Parse( "[ClipDistances( 2 )]\n[Material]\nstruct S : IVertexStageSurface\n{\n}\n" ).ClipDistances, "an attribute list of its own before [Material] is the struct's" );
		Assert.AreEqual( 0, ShaderDeclaration.Parse( "[ClipDistances( 2 )]\nstruct Other\n{\n};\n[Material]\nstruct S : ISurface\n{\n}\n" ).ClipDistances, "another struct's isn't" );

		// A brace in a label doesn't hide the fields after it from the rewrite
		var braced = ShaderDeclaration.Parse( "[Material]\nstruct S : ISurface\n{\n\t[Group( \"Layer {\" )] float A;\n\tTexture2D Color;\n\tfloat B;\n}\n" ).Source;
		StringAssert.Contains( braced, "\tpublic MaterialTexture2D Color;" );
		StringAssert.Contains( braced, "\tpublic float B;" );
		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( "static const string Note = \"[Material] struct T : ISurface {\";\n" ), "a string naming a struct isn't one" );
	}

	/// <summary>
	/// A text the compiler read differently before comments and strings stopped counting gets a key of its own, so its
	/// compiles from then are stale; every other text keeps its key, so nothing else compiles again.
	/// </summary>
	[TestMethod]
	public void TextsReadDifferentlyBeforeGetNewKeys()
	{
		const string surface = "import sbox.surface;\n[Material, Lighting( \"S_A\" )]\npublic struct S : ISurface\n{\n\t[Group( \"Color\" )] float A;\n}\n";
		Assert.AreEqual( "", ShaderDeclaration.CacheSalt( surface ) );
		Assert.AreEqual( "", ShaderDeclaration.CacheSalt( "// shading notes\n" + surface ), "a comment that names nothing the compiler acts on" );
		Assert.AreEqual( "|declared", ShaderDeclaration.CacheSalt( "// [Lighting( \"S_DIFFUSE_TWO_SIDED\" )]\n" + surface ) );
		Assert.AreEqual( "|declared", ShaderDeclaration.CacheSalt( surface.Replace( "\"Color\"", "\"ClipDistances( 2 )\"" ) ) );
		// With neither comments nor strings: a call the earlier compiler took for the attribute
		Assert.AreEqual( "|declared", ShaderDeclaration.CacheSalt( "import sbox.surface;\n[Material]\npublic struct S : IVertexStageSurface\n{\n\tfloat A;\n\tstatic float ClipDistances( float n ) { return n; }\n\tfloat f() { return ClipDistances( 2 ); }\n}\n" ) );
		Assert.AreEqual( "", ShaderDeclaration.CacheSalt( "import sbox.surface;\n[Material, ClipDistances( 1 )]\npublic struct S : IVertexStageSurface\n{\n\tfloat A;\n}\n" ), "the attribute itself reads as it did" );
		var declaration = ShaderDeclaration.Parse( "// [Lighting( \"S_X\" )]\n" + surface );
		Assert.AreEqual( ShaderDeclaration.CacheSalt( declaration.Text ), ShaderDeclaration.CacheSalt( declaration ), "from a declaration read already, the same" );

		// The engine's own Slang shaders keep their keys: none of their compiles goes stale
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var salted = Directory.EnumerateFiles( Path.Combine( core, "shaders" ), "*.shader", SearchOption.AllDirectories )
			.Where( f => ShaderDeclaration.CacheSalt( File.ReadAllText( f ) ).Length > 0 ).ToList();
		CollectionAssert.AreEqual( Array.Empty<string>(), salted );
	}

	/// <summary>
	/// A surface's own material inputs are the lines active only with <c>MATERIAL_INPUTS</c> defined, by the preprocessor's
	/// branches: an <c>#else</c> of <c>#ifndef</c> is one, <c>#if !MATERIAL_INPUTS</c> alone or the word in a comment isn't.
	/// </summary>
	[TestMethod]
	public void OwnMaterialInputsFollowThePreprocessor()
	{
		const string own = "float OwnKnob < Default( 1.0 ); UiGroup( \"Own\" ); >;\n";
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#if MATERIAL_INPUTS\n" + own + "#endif\n" ) );
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifdef MATERIAL_INPUTS\n" + own + "#endif\n" ) );
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifndef MATERIAL_INPUTS\nfloat Other;\n#else\n" + own + "#endif\n" ), "its #else" );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#if !MATERIAL_INPUTS\nfloat Other;\n#endif\n" ), "inactive where inputs are read" );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifndef MATERIAL_INPUTS\nfloat Other;\n#endif\n" ) );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", "// MATERIAL_INPUTS are generated\n" + Surface ) );
	}

	/// <summary>
	/// A package's surface shipped compiled alone mounts though its notes name the pass header: only a pass module (one
	/// that includes it) is left to the pass modules.
	/// </summary>
	[TestMethod]
	public void CompiledSurfaceNamingThePassHeaderInACommentMounts()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-declaration-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			SlangOutput.Write( Path.Combine( folder, "noted.shader_c" ), "test", Notes + Surface, true, [], [], null, [("noted.shader", Notes + Surface)] );
			const string pass = "#include \"sbox/pass.slangh\"\nMode( Default );\n";
			SlangOutput.Write( Path.Combine( folder, "passes.shader_c" ), "test", pass, true, [], [], null, [("passes.shader", pass)] );
			// Loose sources follow the same rule: a pass module isn't a surface to compile, a surface with notes is
			File.WriteAllText( Path.Combine( folder, "loose_pass.shader" ), pass );
			File.WriteAllText( Path.Combine( folder, "loose_noted.shader" ), Notes + Surface );

			var names = SurfaceShaders.MountFiles( folder ).Select( Path.GetFileName ).Order( StringComparer.Ordinal ).ToArray();
			CollectionAssert.AreEqual( new[] { "loose_noted.shader", "noted.shader" }, names );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
