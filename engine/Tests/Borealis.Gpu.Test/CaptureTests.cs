using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Sandbox;

namespace BorealisGpuTests;

/// <summary>
/// A view rendered for another frame's draws to sample (a water body's refraction on Borealis.Gpu): its target is moved to
/// where shaders read it before the frame that samples it is submitted (<see cref="BackendDevice.MakeReadable"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class CaptureTests : RenderGpuTest
{
	const int Width = 64, Height = 64;

	/// <summary>
	/// A frame leaves its colour where it drew it; made readable, it's in <see cref="ImageLayout.ShaderRead"/> with what was
	/// drawn, under synchronisation validation, and making it readable again records nothing.
	/// </summary>
	[TestMethod]
	public void RenderedViewEndsReadable()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false, DrawSky = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Capture test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Capture box", Color.Red ) ), new Transform( new Vector3( 200, 0, 0 ) ) ) );
			var view = new RenderView { Name = "Capture test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ), ClearColor = Color.Black };
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, null );
			Assert.AreNotEqual( ImageLayout.ShaderRead, BackendDevice.Unwrap( target.Resolved ).Layout, "a frame leaves its colour where it drew it" );

			backend.MakeReadable( target.Resolved );
			backend.MakeReadable( target.Resolved );
			backend.Gpu.Flush();
			Device.WaitIdle();

			var (handle, layout) = BackendDevice.Unwrap( target.Resolved );
			Assert.AreEqual( ImageLayout.ShaderRead, layout );
			var texels = ReadBack( handle, layout );
			BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

			// RGBA16F: the box is red in the middle, the clear black in a corner
			float Channel( int x, int y, int c ) => (float)BitConverter.ToHalf( texels, ((y * Width + x) * 4 + c) * 2 );
			Assert.IsTrue( Channel( Width / 2, Height / 2, 0 ) > Channel( Width / 2, Height / 2, 1 ), "the box is drawn" );
			Assert.AreEqual( 0f, Channel( 0, 0, 0 ), "the clear where nothing drew" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A mirrored view (a planar reflection: <see cref="RenderView.FlipX"/>, <see cref="RenderView.Reflection"/>, recorded on
	/// workers) is drawn, then copied flipped into its target by a full-screen draw: the side the box is on swaps.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FlippedViewIsCopiedMirrored( bool useStagesOverload )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = true, DrawSky = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Flip test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Flip box", Color.Red ) ), new Transform( new Vector3( 200, 40, 0 ) ) ) );

			(float Left, float Right) Render( bool flip )
			{
				var view = new RenderView { Name = "Flip test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ), ClearColor = Color.Black, FlipX = flip, Reflection = flip };
				view.Rotation = Rotation.LookAt( Vector3.Forward );

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				if ( useStagesOverload ) system.Render( world, view, target, null );
				else system.Render( world, view, target );
				backend.MakeReadable( target.Resolved );
				backend.Gpu.Flush();
				Device.WaitIdle();

				var (handle, layout) = BackendDevice.Unwrap( target.Resolved );
				var texels = ReadBack( handle, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

				float Red( int x, int y ) => (float)BitConverter.ToHalf( texels, ((y * Width + x) * 4) * 2 );
				float left = 0, right = 0;
				for ( int y = 0; y < Height; y++ )
				{
					for ( int x = 0; x < Width / 2; x++ ) left += Red( x, y );
					for ( int x = Width / 2; x < Width; x++ ) right += Red( x, y );
				}

				return (left, right);
			}

			var straight = Render( false );
			var flipped = Render( true );
			var boxOnLeft = straight.Left > straight.Right;
			Assert.IsTrue( Math.Max( straight.Left, straight.Right ) > Math.Min( straight.Left, straight.Right ) * 4, $"the box is to one side ({straight})" );
			Assert.AreEqual( boxOnLeft, flipped.Right > flipped.Left, $"the flipped copy has the box on the other side ({straight} then {flipped})" );
			Assert.IsTrue( Math.Max( flipped.Left, flipped.Right ) > Math.Max( straight.Left, straight.Right ) * 0.5f, $"the flipped copy has the box ({straight} then {flipped})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A 4x multisampled frame into a texture over part of it (a texture camera's viewport), with a screen overlay drawn over
	/// the output: the frame and the overlay land in the viewport, mirrored into the mirrored rectangle for a flipped view,
	/// and every texel outside it keeps what the texture held. The scratch the final steps draw into is seeded by a draw and
	/// resolved over the viewport alone: a blit into it (multisampled) is invalid, and a whole resolve wrote over the rest.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MultisampledTextureOutputKeepsTheRestOfTheTexture( bool flipX )
	{
		const int size = 64;
		var viewport = new RectInt( 8, 16, 32, 32 );
		var sentinel = new Color( 0.25f, 0.5f, 0.75f, 1 );

		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			backend.Passes.Error = e => errors.Add( e );
			backend.Shaders.Unloaded = e => errors.Add( e );
			using var system = new RenderSystem { ParallelRecording = false, DrawSky = false };
			using var output = backend.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "Multisampled output test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;

			// The camera looks along +x, its left +y: the scene's red box on the right, the overlay's green one on the left
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Scene box", Color.Red ) ), new Transform( new Vector3( 300, -70, 0 ) ) ) );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Overlay box", Color.Green ) ), new Transform( new Vector3( 300, 70, 0 ) ) ) { LayerMatch = LayerMatch.OverlayWithoutDepth } );

			var view = new RenderView
			{
				Name = "Multisampled output test",
				FieldOfView = 60,
				ZNear = 4,
				ZFar = 4000,
				ClearColor = Color.Black,
				FlipX = flipX,
				Reflection = flipX,
				Viewport = new Rect( viewport.Left, viewport.Top, viewport.Width, viewport.Height ),
			};
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			byte[] texels = null;
			for ( int frame = 0; frame < 2; frame++ )
			{
				backend.Clear( output, sentinel );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, output, 4, null );
				backend.MakeReadable( output );
				backend.Gpu.Flush();
				Device.WaitIdle();

				var (handle, layout) = BackendDevice.Unwrap( output );
				texels = ReadBack( handle, layout );
				BackendDevice.SetLayout( output, ImageLayout.CopySource );
			}

			Assert.AreEqual( 0, errors.Count, string.Join( "; ", errors ) );
			float Channel( int x, int y, int c ) => (float)BitConverter.ToHalf( texels, ((y * size + x) * 4 + c) * 2 );

			// Every texel outside where the frame lands is the texture's own
			var landed = flipX ? new RectInt( size - viewport.Left - viewport.Width, viewport.Top, viewport.Width, viewport.Height ) : viewport;
			var kept = 0;
			for ( int y = 0; y < size; y++ )
			{
				for ( int x = 0; x < size; x++ )
				{
					if ( x >= landed.Left && x < landed.Left + landed.Width && y >= landed.Top && y < landed.Top + landed.Height ) continue;
					var texel = (Channel( x, y, 0 ), Channel( x, y, 1 ), Channel( x, y, 2 ));
					Assert.AreEqual( (sentinel.r, sentinel.g, sentinel.b), texel, $"the texture's texel at {x}, {y}, outside the viewport" );
					kept++;
				}
			}

			Assert.AreEqual( size * size - viewport.Width * viewport.Height, kept );

			// Inside, the frame: the scene's red box on one side, the overlay's green on the other (swapped when mirrored)
			float Sum( int c, bool left )
			{
				float sum = 0;
				for ( int y = landed.Top; y < landed.Top + landed.Height; y++ )
				{
					for ( int x = 0; x < landed.Width / 2; x++ ) sum += Channel( landed.Left + (left ? x : landed.Width / 2 + x), y, c );
				}

				return sum;
			}

			var (redLeft, redRight, greenLeft, greenRight) = (Sum( 0, true ), Sum( 0, false ), Sum( 1, true ), Sum( 1, false ));
			TestContext.WriteLine( $"red {redLeft} | {redRight}, green {greenLeft} | {greenRight}" );
			var (sceneSide, overlaySide) = flipX ? (redLeft, greenRight) : (redRight, greenLeft);
			var (sceneOther, overlayOther) = flipX ? (redRight, greenLeft) : (redLeft, greenRight);
			Assert.IsTrue( sceneSide > 1 && sceneSide > sceneOther * 4, $"the scene's box where the frame puts it ({redLeft} | {redRight})" );
			Assert.IsTrue( overlaySide > 1 && overlaySide > overlayOther * 4, $"the overlay over the output where the frame puts it ({greenLeft} | {greenRight})" );
			Assert.AreEqual( 0f, Channel( landed.Left + landed.Width / 2, landed.Top, 2 ), "the frame's clear, not the texture's, in the viewport" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
