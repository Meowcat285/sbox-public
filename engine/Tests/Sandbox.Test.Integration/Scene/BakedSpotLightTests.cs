using System;
using System.Linq;

namespace SceneTests;

/// <summary>
/// A spot light baked into a lightmap gives the surface it points at direct light. Draws on Borealis.Gpu
/// (<c>SBOX_TEST_GRAPHICS=1</c>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class BakedSpotLightTests
{
	/// <summary>
	/// A spot light lit as an imported one is: Hammer's colour, ten thousand times a scene light's, with a quadratic falloff
	/// to match. 200 units over a floor, pointing down, its strengths fill their channel and its scale is its brightest
	/// reach on the floor, the falloff and cone straight under it, so the renderer lights the floor as the light would.
	/// </summary>
	[TestMethod]
	public void SpotLightBakesDirectLight()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		var scene = Scene.CreateEditorScene();
		using ( scene.Push() )
		{
			try
			{
				scene.LightingMode = SceneLightingMode.Lightmap;
				scene.Lightmap.Size = BakedLightmap.LightmapSize.Size512;
				scene.Lightmap.Quality = BakedLightmap.BakeQuality.Low;

				var floor = scene.CreateObject();
				floor.Name = "Floor";
				floor.IsStatic = true;
				floor.Components.Create<MeshComponent>().Mesh = Box( new Vector3( -512, -512, -16 ), new Vector3( 512, 512, 0 ) );

				var go = scene.CreateObject();
				go.Name = "Spot";
				go.IsStatic = true;
				go.WorldPosition = new Vector3( 0, 0, 200 );
				go.WorldRotation = Rotation.FromPitch( 90 );
				var spot = go.Components.Create<SpotLight>();
				spot.Radius = 512;
				spot.ConeInner = 45;
				spot.ConeOuter = 60;
				spot.Attenuation = 10000;
				spot.LightColor = new Color( 10000, 10000, 10000 );

				VmapLightingBakeTests.Run( scene.Lightmap.Bake( (Func<string, byte[], string>)null, default ) );
				Assert.IsNotNull( scene.Lightmap.Textures, "it baked" );
				Assert.IsTrue( spot.BakeLightIndex >= 0, "the spot light is baked" );

				// Its falloff and cone straight under it: 1 / 200 squared, times the cone's (1 - cos 60) / (cos 45 - cos 60)
				var expected = 1f / (200f * 200f) * (1f - 0.5f) / (MathF.Cos( MathF.PI / 4 ) - 0.5f);
				Assert.IsTrue( spot.BakeLightScale > expected * 0.8f && spot.BakeLightScale < expected * 1.25f, $"scale {spot.BakeLightScale} against {expected}" );
				Assert.AreEqual( spot.BakeLightScale, spot.SceneObject.Description.BakeLightIndexScale, "the renderer scales its colour by it" );

				var strongest = MaxStrength( scene.Lightmap.Textures.Strengths );
				Assert.IsTrue( strongest > 0.8f, $"its strengths reach {strongest}" );
			}
			finally
			{
				scene.Destroy();
			}
		}
	}

	/// <summary>
	/// The largest strength in a live (half float) lightmap texture, read as it's held.
	/// </summary>
	internal static float MaxStrength( Texture texture )
	{
		var data = new Half[texture.Width * texture.Height * 4];
		texture.GetPixels( (0, 0, texture.Width, texture.Height), 0, 0, data.AsSpan(), ImageFormat.RGBA16161616F );
		return data.Max( x => (float)x );
	}

	static PolygonMesh Box( Vector3 mins, Vector3 maxs )
	{
		var mesh = new PolygonMesh();
		var v = new[]
		{
			mesh.AddVertex( new Vector3( mins.x, mins.y, mins.z ) ),
			mesh.AddVertex( new Vector3( maxs.x, mins.y, mins.z ) ),
			mesh.AddVertex( new Vector3( maxs.x, maxs.y, mins.z ) ),
			mesh.AddVertex( new Vector3( mins.x, maxs.y, mins.z ) ),
			mesh.AddVertex( new Vector3( mins.x, mins.y, maxs.z ) ),
			mesh.AddVertex( new Vector3( maxs.x, mins.y, maxs.z ) ),
			mesh.AddVertex( new Vector3( maxs.x, maxs.y, maxs.z ) ),
			mesh.AddVertex( new Vector3( mins.x, maxs.y, maxs.z ) )
		};
		mesh.AddFace( v[0], v[3], v[2], v[1] );
		mesh.AddFace( v[4], v[5], v[6], v[7] );
		mesh.AddFace( v[0], v[1], v[5], v[4] );
		mesh.AddFace( v[1], v[2], v[6], v[5] );
		mesh.AddFace( v[2], v[3], v[7], v[6] );
		mesh.AddFace( v[3], v[0], v[4], v[7] );
		return mesh;
	}
}
