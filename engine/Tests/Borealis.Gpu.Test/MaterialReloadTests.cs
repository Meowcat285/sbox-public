using Borealis;
using Borealis.Backend;
using Borealis.Source2;
using Borealis.Source2.Materials;
using Sandbox;
using System.Collections.Generic;

namespace BorealisGpuTests;

/// <summary>
/// A material whose file changed takes it in place, and the meshes drawing it are classified again: a standard material
/// reloaded from glass to opaque leaves the translucent pass.
/// </summary>
[TestClass]
public class MaterialReloadTests : GpuTest
{
	static MaterialFile Standard( bool translucent ) => new()
	{
		Name = "materials/test/reloaded_for_test.vmat",
		Shader = "shaders/standard.shader",
		Ints = translucent ? new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 } : new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = new Dictionary<string, string>(),
		IntAttributes = new Dictionary<string, int>(),
	};

	[TestMethod]
	public void ASurfaceReloadedFromGlassToOpaqueIsClassifiedAgain()
	{
		using var backend = new BackendDevice( Device );
		var material = backend.LoadMaterial( "materials/test/reloaded_for_test.vmat", Standard( true ) );
		if ( material is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		Assert.IsTrue( material.IsTranslucent );

		var draw = RenderMesh.Classified( new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material ) );
		var mesh = new RenderMesh( new BBox( new Vector3( -1 ), new Vector3( 1 ) ), [[draw]] );
		Assert.AreEqual( MeshBlend.Translucent, mesh.BlendForLod( 0 ) );
		Assert.IsFalse( mesh.MaterialsChanged );

		// Its file reloaded as opaque, in place: what holds it keeps the same material
		var compiled = backend.Surfaces.Layout( backend.Surfaces.ConversionFor( "shaders/standard.shader" ) );
		converted.Reload( compiled, Standard( false ), backend.MaterialTextureFile );
		Assert.IsFalse( material.IsTranslucent, "it takes the file's opaque state" );
		Assert.IsTrue( mesh.MaterialsChanged, "the mesh made from it while it was glass is out of date" );
		Assert.AreEqual( MeshBlend.Opaque, mesh.Reclassified().BlendForLod( 0 ) );

		// A render-state change that doesn't move it to another pass leaves its meshes alone
		var opaque = mesh.Reclassified();
		converted.Reload( compiled, Standard( false ), backend.MaterialTextureFile );
		Assert.IsFalse( opaque.MaterialsChanged );
	}

	const string Held = "materials/test/held_reload_test.vmat";
	const string First = "materials/test/held_reload_first.vtex";
	const string Second = "materials/test/held_reload_second.vtex";
	const string Unread = "materials/test/held_reload_unread.vtex";

	static MaterialFile WithTextures( string shader, Dictionary<string, string> textures ) => new()
	{
		Name = Held,
		Shader = shader,
		Ints = new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = textures,
		IntAttributes = new Dictionary<string, int>(),
	};

	static MaterialFile Colored( string texture ) => WithTextures( "shaders/standard.shader", texture is null
		? new Dictionary<string, string>()
		: new Dictionary<string, string> { ["g_tColor"] = texture, ["g_tHeldReloadUnread"] = Unread } );

	/// <summary>
	/// A surface material a model holds, reloaded from texture A to B to none and then from a file that's gone: each reload
	/// holds what its fields take and lets go of what they took before, a texture field the file no longer names is empty
	/// again, a texture no field takes isn't read, and the gone file leaves it as it was. Released, it holds nothing.
	/// </summary>
	[TestMethod]
	public void AReloadedSurfaceHoldsWhatItTakesAndLetsTheRestGo()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.ModelMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		var first = converted.Texture( "g_tColor" );
		Assert.IsNotNull( first );
		Assert.AreEqual( 1, backend.TextureLife( First ).Holders );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "A is let go" );
		Assert.AreEqual( 1, backend.TextureLife( Second ).Holders, "B is held once" );
		Assert.AreNotSame( first, converted.Texture( "g_tColor" ) );
		if ( converted.Fallback is null ) Assert.AreEqual( 0, backend.TextureLife( Unread ).Holders, "a texture no field takes isn't read" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( null ) ) );
		Assert.IsNull( converted.Texture( "g_tColor" ), "a texture the file no longer names is empty again" );
		Assert.AreEqual( 0, backend.TextureLife( Second ).Holders, "B is let go" );

		Assert.IsFalse( backend.ReloadMaterialFrom( Held, null ), "a file that's gone leaves it as it was" );
		var freed = backend.MaterialsFreed;
		backend.ReleaseModelMaterial( Held );
		Assert.AreEqual( freed + 1, backend.MaterialsFreed );
		Assert.AreEqual( 0, backend.TextureLife( Unread ).Holders );
		Device.WaitIdle();
	}

	/// <summary>
	/// A material and its two-sided copy (<see cref="BackendDevice.LoadTwoSidedMaterial"/>) reload together, each holding what
	/// it takes, and let go together.
	/// </summary>
	[TestMethod]
	public void ATwoSidedCopyReloadsWithItsMaterial()
	{
		using var backend = new BackendDevice( Device );
		backend.ReadAhead( Held, Colored( First ) );
		if ( backend.ModelMaterial( Held ) is not ConvertedMaterial converted ) { Assert.Inconclusive( "standard isn't drawn as a surface here" ); return; }
		backend.ReadAhead( Held, Colored( First ) );
		var twoSided = (ConvertedMaterial)backend.LoadTwoSidedMaterial( Held );
		Assert.AreNotSame( converted, twoSided );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		var second = converted.Texture( "g_tColor" );
		Assert.IsNotNull( second );
		Assert.AreSame( second, twoSided.Texture( "g_tColor" ), "the copy takes B too" );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "A is let go" );
		Assert.AreEqual( 2, backend.TextureLife( Second ).Holders, "B is held by each" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( Second ) ) );
		Assert.AreEqual( 2, backend.TextureLife( Second ).Holders, "reloaded again, each still holds it once" );

		Assert.IsTrue( backend.ReloadMaterialFrom( Held, Colored( null ) ) );
		Assert.IsNull( converted.Texture( "g_tColor" ) );
		Assert.IsNull( twoSided.Texture( "g_tColor" ), "the copy's is empty too" );
		Assert.AreEqual( 0, backend.TextureLife( Second ).Holders );
		Device.WaitIdle();
	}

	/// <summary>
	/// A model's material whose shader (named under a folder the added one isn't in) still doesn't load is made from its file
	/// again on every reload of the shader (<see cref="BackendDevice.ReloadMaterialsOfShader"/>): each time it holds what it
	/// reads in place of what it held, not as well, and released it holds nothing.
	/// </summary>
	[TestMethod]
	public void RepeatedShaderReloadsKeepOneSetOfHolds()
	{
		// Content with no error material to fall back to, so it draws its own file's textures meanwhile; a game shader's
		// compiled bytes to add
		if ( ContentFiles.FindGame().TryRead( "shaders/ui_borderwrap.shader" ) is not { } compiled ) { Missing.Content( "No compiled game shader" ); return; }
		var empty = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-held-reload-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( empty );
		using var backend = new BackendDevice( Device, new ContentFiles( empty ) );
		var file = WithTextures( "shaders/held_reload/held_reload_test.shader", new Dictionary<string, string> { ["g_tColor"] = First } );
		backend.ReadAhead( Held, file );
		var material = backend.ModelMaterial( Held );
		Assert.IsInstanceOfType<BackendMaterial>( material );
		var holds = backend.MaterialHolds( Held );
		Assert.AreEqual( 1, holds, "it holds what it was made with" );

		backend.Shaders.Add( "held_reload_test.shader", compiled );
		for ( int i = 0; i < 3; i++ )
		{
			Assert.AreEqual( 1, backend.ReloadMaterialsOfShader( "held_reload_test.shader" ), "made from its file again" );
			Assert.AreEqual( holds, backend.MaterialHolds( Held ), $"reload {i}: one set of holds" );
		}

		backend.ReleaseModelMaterial( Held );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "released, it holds nothing" );
		Device.WaitIdle();
		System.IO.Directory.Delete( empty, true );
	}

	/// <summary>
	/// A compiling material's stand-in (<see cref="BackendDevice.StandInSurface"/>) draws each texture the material binds for
	/// the variable the file names it for: two variables the file gives the same texture, each set to its own in code, keep
	/// their own.
	/// </summary>
	[TestMethod]
	public void AStandInBorrowsEachVariablesTexture()
	{
		using var backend = new BackendDevice( Device );
		var file = WithTextures( "shaders/held_reload/package.shader", new Dictionary<string, string> { ["g_tColor"] = First, ["g_tNormal"] = First } );
		var color = (BackendTexture)backend.HoldTexture( "materials/test/standin_color.vtex" );
		var normal = (BackendTexture)backend.HoldTexture( "materials/test/standin_normal.vtex" );
		using var material = new BackendMaterial( "standin_test", null, file, new Dictionary<string, BackendTexture>( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = color, ["g_tNormal"] = normal } );
		using var made = backend.StandInSurface( material, file );
		if ( made is not ConvertedMaterial standIn ) { Assert.Inconclusive( "no standard surface here" ); return; }
		if ( standIn.Texture( "g_tNormal" ) is null ) { Assert.Inconclusive( "the standard surface has no normal texture here" ); return; }
		Assert.AreSame( color, standIn.Texture( "g_tColor" ) );
		Assert.AreSame( normal, standIn.Texture( "g_tNormal" ), "the normal map's own, not the colour's" );
		Assert.AreEqual( 0, backend.TextureLife( First ).Holders, "the file's texture isn't read again" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A stand-in decision made while the material's pixel state was still compiling (no stand-in yet) is made again once
	/// more stages have compiled; a decision made with it known stays until the material's layout changes.
	/// </summary>
	[TestMethod]
	public void APendingStandInDecisionIsMadeAgainAsStagesCompile()
	{
		var undecided = new BackendDevice.CompilingStandIn( 3, 10, null );
		Assert.IsTrue( undecided.Current( 3, 10 ), "nothing compiled since: kept" );
		Assert.IsFalse( undecided.Current( 3, 11 ), "a stage compiled: asked again" );

		var decided = new BackendDevice.CompilingStandIn( 3, -1, null );
		Assert.IsTrue( decided.Current( 3, 11 ), "decided: kept as stages compile" );
		Assert.IsFalse( decided.Current( 4, 11 ), "the layout changed: made again" );
	}
}
