using Borealis.Backend;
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
		MaterialDeclaration Of( string interfaces ) => ShaderDeclaration.Parse( $"[Material]\nstruct S : {interfaces}\n{{\n}}\n" ).Material;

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

			var names = SurfaceShaders.MountFiles( folder ).Select( Path.GetFileName ).ToArray();
			CollectionAssert.AreEqual( new[] { "noted.shader" }, names );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
