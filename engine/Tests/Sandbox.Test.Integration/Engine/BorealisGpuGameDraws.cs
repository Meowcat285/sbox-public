using System;
using System.Collections.Generic;
using System.Linq;

namespace EngineTests;

/// <summary>
/// Game code's model draws in a custom object's block on Borealis.Gpu going GPU-driven (<c>BorealisGpuRenderBackend.GameDraws</c>,
/// on with <c>-gpudriven-gamedraws</c>; on here): queued and drawn in order with the draws around them, each with the state it
/// was made with, and drawing what the classic way draws. Run with <c>SBOX_TEST_GRAPHICS_ARGS=-borealisgpu-validation
/// -borealisgpu-syncvalidation</c> to check the hand-offs between the graphics context and the frame's context too.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisGpuGameDrawsTest
{
	const int Size = 64;

	static readonly Vector4 White = new( 1, 1, 1, 0 );

	/// <summary>The box model's one material (<c>materials/dev/primary_white.vmat</c>, standard.shader), whose tint code sets.</summary>
	static Material BoxMaterial( Model model ) => model.MeshInfo.Meshes[0].DrawCalls[0].Material;

	/// <summary>
	/// A custom object (casting shadows, so its draws go in depth-only blocks too) drawing the box: three boxes, the middle one
	/// twice at one place with its material's tint changed from red to green between (equal depth: the later draw shows, so
	/// the queue must go before the change and keep the order), and a model made in code (classic) among them. Every file
	/// model draw of every block is queued, none is left, the only classic draws are the made-in-code model's, and the frame
	/// is the classic one.
	/// </summary>
	[TestMethod]
	public void CustomObjectModelDrawsDrawGpuDrivenAsClassic()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisGpuRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Gpu" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var made = Model.Builder.AddMesh( PlaneMesh() ).Create();
		var material = BoxMaterial( model );
		var drawCalls = model.MeshInfo.Meshes.Sum( m => m.DrawCalls.Length );
		var step = model.Bounds.Size.y * 1.25f;
		int renders = 0;

		var (classic, gpuDriven) = Frames( backend, model, step, obj =>
		{
			renders++;
			material.Set( "g_vColorTint", new Vector4( 1, 1, 1, 0 ) );
			Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ) );
			material.Set( "g_vColorTint", new Vector4( 1, 0, 0, 0 ) );
			Graphics.DrawModel( model, Transform.Zero );
			Graphics.DrawModel( made, new Transform( new Vector3( 0, 0, -step ) ) );
			material.Set( "g_vColorTint", new Vector4( 0, 1, 0, 0 ) );
			Graphics.DrawModel( model, Transform.Zero );
			Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ) );
		}, () => renders = 0, out var validation );

		try
		{
			Assert.IsTrue( renders > 0, "the custom object drew in the last frame" );
			Assert.AreEqual( 4 * drawCalls * renders, backend.GameDrawsQueued, $"every box draw of the last frame's {renders} blocks was queued (classic: {Reasons( backend )})" );
			Assert.AreEqual( 0, backend.GameDrawsLeft, "and the device drew every one" );
			Assert.AreEqual( renders, backend.GameDrawsClassic.Values.Sum(), $"only the made-in-code model drew classic ({Reasons( backend )})" );
			Assert.AreEqual( renders, backend.GameDrawsClassic.GetValueOrDefault( "game draw: a model made in code (read back)" ), "as a model made in code" );
			Assert.AreEqual( 0, validation, "no validation errors" );
			Compare( classic, gpuDriven, "the frame is the classic one" );
			var (red, green) = MiddleColour( gpuDriven );
			Assert.IsTrue( green > red * 2, $"the middle box is the later draw's green ({red}, {green})" );
		}
		finally
		{
			material.Set( "g_vColorTint", White );
		}
	}

	/// <summary>
	/// What the device leaves draws classic with the state it was queued with: changing a set or material a queued draw reads
	/// draws the queue first. The left box is queued, then a draw of many instances (which grows the instance ids the classic
	/// draws read; the left box's are made only when it's drawn), then its attributes are set again and its material changed
	/// (each drawing the queue first), then the right box queued; every batch is left to the classic way. Both boxes draw,
	/// with no validation errors. (No compiled model's shader reads a colour from attributes, so the values themselves aren't
	/// seen here; the classic way of one material reads its last values anyway.)
	/// </summary>
	[TestMethod]
	public void DrawsTheDeviceLeavesKeepTheirState()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisGpuRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Gpu" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		var material = BoxMaterial( model );
		var attributes = RenderAttributes.CreateManaged();
		var step = model.Bounds.Size.y * 1.25f;
		var many = new Transform[70000];
		Array.Fill( many, new Transform( new Vector3( 0, 0, -step * 8 ) ) );
		int blocks = 0, attributeFlushes = 0, materialFlushes = 0;

		BorealisGpuRenderBackend.LeaveGameDrawsForTest = true;
		try
		{
			var (classic, gpuDriven) = Frames( backend, model, step, obj =>
			{
				attributes.Set( "Seen", 1.0f );
				var queued = backend.GameDrawsQueued;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, step, 0 ) ), attributes );
				Graphics.DrawModelInstanced( model, many, attributes );
				var wasQueued = backend.GameDrawsQueued != queued;
				if ( wasQueued ) blocks++;

				var flushes = backend.GameDrawFlushes;
				attributes.Set( "Seen", 2.0f );
				if ( wasQueued && backend.GameDrawFlushes == flushes + 1 ) attributeFlushes++;
				Graphics.DrawModel( model, new Transform( new Vector3( 0, -step, 0 ) ), attributes );
				wasQueued = backend.GameDrawsQueued != queued;
				flushes = backend.GameDrawFlushes;
				material.Set( "g_vColorTint", new Vector4( 0.5f, 0.5f, 0.5f, 0 ) );
				if ( wasQueued && backend.GameDrawFlushes == flushes + 1 ) materialFlushes++;
				material.Set( "g_vColorTint", White );
			}, null, out var validation );

			Assert.IsTrue( blocks > 0, $"the boxes were queued (classic: {Reasons( backend )})" );
			Assert.IsTrue( backend.GameDrawsLeft > 0, "the device left the queued draws" );
			Assert.AreEqual( blocks, attributeFlushes, "setting the queued draws' attributes drew them first" );
			Assert.AreEqual( blocks, materialFlushes, "changing their material drew them first" );
			Assert.AreEqual( 0, validation, "no validation errors" );
			Compare( classic, gpuDriven, "the frame is the classic one" );
			var (leftRed, _, rightRed, _) = Halves( gpuDriven );
			var (emptyRed, _, _, _) = Halves( new Color[Size * Size] );
			Assert.IsTrue( leftRed > emptyRed && rightRed > emptyRed, $"both boxes drew ({leftRed}, {rightRed})" );
		}
		finally
		{
			BorealisGpuRenderBackend.LeaveGameDrawsForTest = false;
			material.Set( "g_vColorTint", White );
		}
	}

	/// <summary>
	/// A buffer written in the block after a queued draw is written after it: the queue goes before the write (which the draw
	/// may read), not after it.
	/// </summary>
	[TestMethod]
	public void BufferWritesInTheBlockGoAfterTheQueuedDraws()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisGpuRenderBackend backend ) { Assert.Inconclusive( "not on Borealis.Gpu" ); return; }

		var model = Model.Load( "models/dev/box.vmdl" );
		using var buffer = new GpuBuffer<uint>( 64 );
		int writes = 0, flushedFirst = 0;
		Frames( backend, model, model.Bounds.Size.y, obj =>
		{
			var queued = backend.GameDrawsQueued;
			Graphics.DrawModel( model, Transform.Zero );
			var before = backend.GameDrawFlushes;
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );

			// Only where the draw was queued (GPU-driven frames)
			if ( backend.GameDrawsQueued == queued ) return;
			writes++;
			if ( backend.GameDrawFlushes == before + 1 ) flushedFirst++;
		}, null, out var validation );

		Assert.IsTrue( writes > 0, "the custom object wrote the buffer" );
		Assert.AreEqual( writes, flushedFirst, "each write drew the queued draw first" );
		Assert.AreEqual( 0, validation, "no validation errors" );
	}

	/// <summary>
	/// The custom object's frame with game draws classic, then GPU-driven (the counters zeroed before the last frame, after
	/// <paramref name="lastFrame"/>), and the validation errors over both.
	/// </summary>
	static (Color[] Classic, Color[] GpuDriven) Frames( BorealisGpuRenderBackend backend, Model model, float step, Action<SceneObject> render, Action lastFrame, out int validation )
	{
		var world = new SceneWorld();
		var drawsGpuDriven = BorealisGpuRenderBackend.GameDrawsGpuDriven;
		var errors = backend.ValidationErrors;
		try
		{
			_ = new SceneDirectionalLight( world, Rotation.From( 45, 30, 0 ), Color.White );
			_ = new SceneModel( world, model, new Transform( new Vector3( 0, 0, -step * 1.5f ), Rotation.Identity, new Vector3( 1, 8, 0.2f ) ) );
			var custom = new SceneCustomObject( world ) { Transform = Transform.Zero, Bounds = BBox.FromPositionAndSize( 0, step * 4 ) };
			custom.Flags.CastShadows = true;
			custom.RenderOverride = render;

			using var camera = new SceneCamera( "game draws" ) { World = world, Position = new Vector3( -step * 4, 0, step ), Rotation = Rotation.From( 15, 0, 0 ), FieldOfView = 60, BackgroundColor = Color.Black };
			using var bitmap = new Bitmap( Size, Size );

			BorealisGpuRenderBackend.GameDrawsGpuDriven = false;
			var classic = Frame( camera, bitmap, null );
			BorealisGpuRenderBackend.GameDrawsGpuDriven = true;
			var gpuDriven = Frame( camera, bitmap, () =>
			{
				backend.GameDrawsQueued = backend.GameDrawsLeft = backend.GameDrawFlushes = 0;
				backend.GameDrawsClassic.Clear();
				lastFrame?.Invoke();
			} );

			validation = backend.ValidationErrors - errors;
			return (classic, gpuDriven);
		}
		finally
		{
			BorealisGpuRenderBackend.GameDrawsGpuDriven = drawsGpuDriven;
			world.Delete();
		}
	}

	/// <summary>A frame of <paramref name="camera"/>'s once its textures and pipelines are in, <paramref name="beforeLast"/> run before its last.</summary>
	static Color[] Frame( SceneCamera camera, Bitmap bitmap, Action beforeLast )
	{
		for ( int frame = 0; frame < 10; frame++ )
		{
			System.Threading.Thread.Sleep( 20 );
			if ( frame == 9 ) beforeLast?.Invoke();
			camera.RenderToBitmap( bitmap );
		}

		return bitmap.GetPixels();
	}

	static void Compare( Color[] a, Color[] b, string what )
	{
		var different = 0;
		for ( int i = 0; i < a.Length; i++ )
		{
			var d = System.Math.Abs( a[i].r - b[i].r ) + System.Math.Abs( a[i].g - b[i].g ) + System.Math.Abs( a[i].b - b[i].b );
			if ( d > 2.0f / 255 ) different++;
		}

		Assert.AreEqual( 0, different, what );
	}

	// The red and green summed over the middle fifth of the frame (the middle box)
	static (float Red, float Green) MiddleColour( Color[] pixels )
	{
		float red = 0, green = 0;
		for ( int y = Size * 2 / 5; y < Size * 3 / 5; y++ )
		{
			for ( int x = Size * 2 / 5; x < Size * 3 / 5; x++ )
			{
				red += pixels[y * Size + x].r;
				green += pixels[y * Size + x].g;
			}
		}

		return (red, green);
	}

	// Red and green summed over the left and right thirds (the boxes at +step and -step: the camera looks down +x, +y to its left)
	static (float LeftRed, float LeftGreen, float RightRed, float RightGreen) Halves( Color[] pixels )
	{
		float lr = 0, lg = 0, rr = 0, rg = 0;
		for ( int y = 0; y < Size; y++ )
		{
			for ( int x = 0; x < Size / 3; x++ )
			{
				lr += pixels[y * Size + x].r;
				lg += pixels[y * Size + x].g;
				rr += pixels[y * Size + Size - 1 - x].r;
				rg += pixels[y * Size + Size - 1 - x].g;
			}
		}

		return (lr, lg, rr, rg);
	}

	static string Reasons( BorealisGpuRenderBackend backend ) => string.Join( ", ", backend.GameDrawsClassic.Select( x => $"{x.Value} {x.Key}" ) );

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
}
