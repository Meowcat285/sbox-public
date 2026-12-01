using System.Collections.Generic;
using System.Linq;

namespace EngineTests;

/// <summary>
/// Game code's model draws in a custom object's block on Borealis.Gpu go GPU-driven (<c>BorealisGpuRenderBackend.TryQueueGameDraw</c>),
/// queued and drawn in order with the draws around them, and draw what they drew the classic way.
/// </summary>
[TestClass]
public class BorealisGpuGameDrawsTest
{
	const int Size = 64;

	/// <summary>
	/// A custom object drawing a box three times with a tint each, its attributes set again between draws (so the queue has to
	/// go before each change), and a box made in code between them (classic, so the queue goes before it too): every file
	/// model draw is taken GPU-driven, none is left, and the frame is the one the classic way draws.
	/// </summary>
	[TestMethod]
	public void CustomObjectModelDrawsDrawGpuDrivenAsClassic()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisGpuRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Gpu" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var made = Model.Builder.AddMesh( PlaneMesh() ).Create();
		var step = model.Bounds.Size.y * 1.25f;
		var world = new SceneWorld();
		var drawsGpuDriven = BorealisGpuRenderBackend.GameDrawsGpuDriven;
		try
		{
			_ = new SceneDirectionalLight( world, Rotation.From( 45, 30, 0 ), Color.White );
			var attributes = new RenderAttributes();
			var custom = new SceneCustomObject( world ) { Transform = Transform.Zero, Bounds = BBox.FromPositionAndSize( 0, step * 4 ) };
			custom.RenderOverride = obj =>
			{
				Color[] tints = [Color.Red, Color.Green, Color.Blue];
				for ( int i = 0; i < tints.Length; i++ )
				{
					attributes.Set( "Tint", tints[i] );
					attributes.Set( "g_vColorTint", tints[i] );
					Graphics.DrawModel( model, new Transform( new Vector3( 0, (i - 1) * step, 0 ) ), attributes );
					if ( i == 1 ) Graphics.DrawModel( made, new Transform( new Vector3( 0, 0, -step ) ), attributes );
				}
			};

			using var camera = new SceneCamera( "game draws" ) { World = world, Position = new Vector3( -step * 4, 0, step ), Rotation = Rotation.From( 15, 0, 0 ), FieldOfView = 60, BackgroundColor = Color.Black };
			using var bitmap = new Bitmap( Size, Size );

			BorealisGpuRenderBackend.GameDrawsGpuDriven = false;
			var classic = Frame( camera, bitmap );
			backend.GameDrawsQueued = backend.GameDrawsLeft = 0;
			backend.GameDrawsClassic.Clear();
			backend.Services.GpuDrivenLeftClassic.Clear();
			BorealisGpuRenderBackend.GameDrawsGpuDriven = true;
			var gpuDriven = Frame( camera, bitmap );

			Assert.IsTrue( backend.GameDrawsQueued > 0, $"the box's draws were queued GPU-driven (classic: {string.Join( ", ", backend.GameDrawsClassic.Select( x => $"{x.Value} {x.Key}" ) )})" );
			Assert.AreEqual( 0, backend.GameDrawsLeft, $"and the device drew every one (left: {string.Join( ", ", backend.Services.GpuDrivenLeftClassic.Select( x => $"{x.Value} {x.Key}" ) )})" );
			var lit = 0;
			var different = 0;
			for ( int i = 0; i < classic.Length; i++ )
			{
				if ( classic[i].r + classic[i].g + classic[i].b > 0.05f ) lit++;
				var d = System.Math.Abs( classic[i].r - gpuDriven[i].r ) + System.Math.Abs( classic[i].g - gpuDriven[i].g ) + System.Math.Abs( classic[i].b - gpuDriven[i].b );
				if ( d > 2.0f / 255 ) different++;
			}

			Assert.IsTrue( lit > Size * Size / 20, $"the boxes drew ({lit} lit pixels)" );
			Assert.AreEqual( 0, different, "the frame is the classic one" );
		}
		finally
		{
			BorealisGpuRenderBackend.GameDrawsGpuDriven = drawsGpuDriven;
			world.Delete();
		}
	}

	static Mesh PlaneMesh()
	{
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 4, new List<Vertex>
		{
			new( new Vector3( -20, -20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 0, 0, 0, 0 ) ),
			new( new Vector3( 20, -20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 1, 0, 0, 0 ) ),
			new( new Vector3( 20, 20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 1, 1, 0, 0 ) ),
			new( new Vector3( -20, 20, 0 ), Vector3.Up, Vector3.Forward, new Vector4( 0, 1, 0, 0 ) ),
		} );
		mesh.CreateIndexBuffer( 6, new List<int> { 0, 1, 2, 0, 2, 3 } );
		mesh.Bounds = new BBox( new Vector3( -20, -20, -1 ), new Vector3( 20, 20, 1 ) );
		return mesh;
	}

	/// <summary>A frame of <paramref name="camera"/>'s once its textures and pipelines are in, as colours.</summary>
	static Color[] Frame( SceneCamera camera, Bitmap bitmap )
	{
		for ( int frame = 0; frame < 10; frame++ )
		{
			System.Threading.Thread.Sleep( 20 );
			camera.RenderToBitmap( bitmap );
		}

		return bitmap.GetPixels();
	}
}
