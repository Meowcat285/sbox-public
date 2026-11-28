using Borealis;
using Borealis.Backend;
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
}
